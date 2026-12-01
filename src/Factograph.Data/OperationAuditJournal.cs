using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Factograph.Data;

/// <summary>
/// Factoria-owned write-ahead history. Each checksum-protected, newline-delimited
/// frame is synced before publishing its corresponding authoritative Fog file.
/// The derived database and logfile_put.txt are not sources of audit truth.
/// All methods that can mutate the journal require FDataService's writer lease.
/// </summary>
internal sealed class OperationAuditJournal
{
    internal const string FileName = "operations.audit";
    internal const string LastOperationNamespace = "urn:factoria:audit:v1";
    internal static readonly XName IdempotencyAttribute =
        XName.Get("idempotencyKey", LastOperationNamespace);

    private const int Version = 1;
    private readonly string filename;
    private bool initialized;
    private bool hasUnfinished;
    private long lastSequence;
    private readonly Dictionary<string, (string Hash, Entry? Committed)> idempotency =
        new(StringComparer.Ordinal);

    internal sealed record Entry
    {
        public int Version { get; init; } = 1;
        public string Event { get; init; } = "";
        public long Sequence { get; init; }
        public string TransactionId { get; init; } = "";
        public string? FogPath { get; init; }
        public string? StagedPath { get; init; }
        public string? Owner { get; init; }
        public string? BeforeSha256 { get; init; }
        public string? AfterSha256 { get; init; }
        public string? Xml { get; init; }
        public string? IdempotencyKey { get; init; }
        public string? RequestSha256 { get; init; }
        public string UtcTime { get; init; } = "";
    }

    internal readonly record struct RecoveryResult(bool Changed, bool PublishedRecovered);

    internal OperationAuditJournal(string root) =>
        filename = Path.Combine(root, FileName);

    internal static string Sha256OfFile(string filename)
    {
        using var source = File.OpenRead(filename);
        return Convert.ToHexString(SHA256.HashData(source));
    }

    internal static string HashRequest(XElement item) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            item.ToString(SaveOptions.DisableFormatting))));

    /// <summary>
    /// Optional idempotent client retry. Caller supplies the same GUID and
    /// the same original request XML; committed writes return their old result.
    /// Aborted attempts may be retried with a new internal transaction ID.
    /// </summary>
    internal XElement? FindCommitted(string key, string requestHash)
    {
        if (!initialized) _ = ReadEntries();
        if (!idempotency.TryGetValue(key, out var existing)) return null;
        if (existing.Hash != requestHash)
            throw new InvalidOperationException(
                "Factoria idempotency key was previously used for a different request.");
        return existing.Committed?.Xml is string xml ? XElement.Parse(xml) : null;
    }

    internal Entry Prepare(string fogPath, string stagedPath, string owner,
        string beforeHash, string afterHash, string xml, string transactionId,
        string? idempotencyKey, string? requestHash)
    {
        // Startup already validated the complete journal. Do not parse the
        // entire growing history on every subsequent user write.
        if (!initialized) _ = ReadEntries();
        if (hasUnfinished)
            throw new InvalidDataException("An unfinished Factoria audit operation must be recovered before another write.");
        if (idempotencyKey != null)
        {
            if (requestHash is null) throw new ArgumentNullException(nameof(requestHash));
            if (idempotency.TryGetValue(idempotencyKey, out var old))
            {
                if (old.Hash != requestHash)
                    throw new InvalidOperationException("Idempotency key has a different request payload.");
                if (old.Committed is not null)
                    throw new InvalidOperationException("Committed idempotency key must be replayed, not written again.");
            }
        }
        long sequence = checked(lastSequence + 1);
        var entry = new Entry
        {
            Event = "prepare", Sequence = sequence, TransactionId = transactionId,
            FogPath = Path.GetFullPath(fogPath),
            StagedPath = Path.GetFullPath(stagedPath), Owner = owner,
            BeforeSha256 = beforeHash, AfterSha256 = afterHash, Xml = xml,
            IdempotencyKey = idempotencyKey, RequestSha256 = requestHash,
            UtcTime = DateTimeOffset.UtcNow.ToString("O")
        };
        try
        {
            Append(entry);
            lastSequence = sequence;
            hasUnfinished = true;
            if (idempotencyKey != null) idempotency[idempotencyKey] = (requestHash!, null);
        }
        catch
        {
            initialized = false;
            throw;
        }
        return entry;
    }

    internal void Commit(Entry prepare)
    {
        try
        {
            AppendStatus("commit", prepare);
            hasUnfinished = false;
            if (prepare.IdempotencyKey != null)
                idempotency[prepare.IdempotencyKey] = (prepare.RequestSha256!, prepare);
        }
        catch
        {
            initialized = false;
            throw;
        }
    }

    private void AppendStatus(string status, Entry prepare) => Append(new Entry
    {
        Event = status, Sequence = prepare.Sequence,
        TransactionId = prepare.TransactionId,
        UtcTime = DateTimeOffset.UtcNow.ToString("O")
    });

    internal RecoveryResult Reconcile()
    {
        var entries = ReadEntries();
        var active = OpenOperations(entries);
        bool changed = false, published = false;
        foreach (var prepare in active.OrderBy(x => x.Sequence))
        {
            if (prepare.FogPath is null || prepare.BeforeSha256 is null ||
                prepare.AfterSha256 is null)
                throw new InvalidDataException("Incomplete Factoria audit prepare record.");
            string actual = Sha256OfFile(prepare.FogPath);
            if (actual == prepare.AfterSha256)
            {
                AppendStatus("commit", prepare);
                if (prepare.IdempotencyKey != null)
                    idempotency[prepare.IdempotencyKey] = (prepare.RequestSha256!, prepare);
                published = true;
            }
            else if (actual == prepare.BeforeSha256)
            {
                AppendStatus("abort", prepare);
            }
            else
            {
                // Unexpected external modification or damage: never fabricate an audit outcome.
                throw new InvalidDataException(
                    "Factoria audit cannot determine transaction " + prepare.TransactionId +
                    ": authoritative Fog does not match before/after checksums.");
            }
            // The staged temp is no longer needed after resolution.
            // Only the exact Factoria-generated sibling name may be removed.
            if (prepare.StagedPath != null)
            {
                string prefix = prepare.FogPath + ".";
                if (!prepare.StagedPath.StartsWith(prefix, StringComparison.Ordinal) ||
                    !prepare.StagedPath.EndsWith(".tmp", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(
                        prepare.StagedPath[prefix.Length..^4], "N", out _))
                    throw new InvalidDataException("Unexpected staged Fog filename in audit.");
                if (File.Exists(prepare.StagedPath)) File.Delete(prepare.StagedPath);
            }
            changed = true;
        }
        hasUnfinished = false;
        return new RecoveryResult(changed, published);
    }

    private static List<Entry> OpenOperations(IReadOnlyList<Entry> entries)
    {
        var prepared = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        long previousSequence = 0;
        foreach (Entry item in entries)
        {
            if (item.Version != Version || item.Sequence <= 0 ||
                !Guid.TryParseExact(item.TransactionId, "N", out _))
                throw new InvalidDataException("Unsupported or malformed Factoria audit record.");
            if (item.Event == "prepare")
            {
                if (item.Sequence <= previousSequence ||
                    prepared.ContainsKey(item.TransactionId) ||
                    string.IsNullOrEmpty(item.FogPath) ||
                    string.IsNullOrEmpty(item.Owner) ||
                    string.IsNullOrEmpty(item.Xml) ||
                    item.BeforeSha256?.Length != 64 || item.AfterSha256?.Length != 64)
                    throw new InvalidDataException("Invalid Factoria audit prepare sequence or payload.");
                prepared.Add(item.TransactionId, item);
                previousSequence = item.Sequence;
            }
            else if (item.Event is "commit" or "abort")
            {
                if (!prepared.TryGetValue(item.TransactionId, out var prepare) ||
                    item.Sequence != prepare.Sequence ||
                    !resolved.Add(item.TransactionId))
                    throw new InvalidDataException("Duplicate or unmatched Factoria audit resolution.");
            }
            else
                throw new InvalidDataException("Unknown Factoria audit event.");
        }
        return prepared.Values.Where(x => !resolved.Contains(x.TransactionId)).ToList();
    }

    internal IReadOnlyList<Entry> ReadEntries()
    {
        if (!File.Exists(filename)) return Array.Empty<Entry>();
        byte[] data = File.ReadAllBytes(filename);
        int lastNewline = Array.LastIndexOf(data, (byte)'\n');
        int completeLength = lastNewline + 1;
        // Only an *unterminated final frame* may be dropped: every complete
        // frame, including its checksum, must validate or startup fails closed.
        if (completeLength != data.Length)
        {
            using var stream = new FileStream(filename, FileMode.Open, FileAccess.Write, FileShare.Read);
            stream.SetLength(completeLength);
            stream.Flush(flushToDisk: true);
        }
        var entries = new List<Entry>();
        int start = 0;
        for (int i = 0; i < completeLength; i++)
        {
            if (data[i] != (byte)'\n') continue;
            ReadOnlySpan<byte> line = data.AsSpan(start, i - start);
            int tab = line.IndexOf((byte)'\t');
            if (tab != 64 || line.Length <= 65)
                throw new InvalidDataException("Invalid Factoria audit frame length.");
            string expected = Encoding.ASCII.GetString(line[..tab]);
            byte[] payload;
            try { payload = Convert.FromBase64String(Encoding.ASCII.GetString(line[(tab + 1)..])); }
            catch (FormatException e) { throw new InvalidDataException("Invalid Factoria audit frame encoding.", e); }
            if (!string.Equals(expected, Convert.ToHexString(SHA256.HashData(payload)), StringComparison.Ordinal))
                throw new InvalidDataException("Factoria audit checksum mismatch.");
            Entry? entry;
            try { entry = JsonSerializer.Deserialize<Entry>(payload); }
            catch (JsonException e) { throw new InvalidDataException("Invalid Factoria audit JSON payload.", e); }
            if (entry is null) throw new InvalidDataException("Null Factoria audit record.");
            entries.Add(entry);
            start = i + 1;
        }
        // Check the whole history, including older resolved transactions.
        hasUnfinished = OpenOperations(entries).Count != 0;
        lastSequence = entries.Count == 0 ? 0 : entries.Max(x => x.Sequence);
        idempotency.Clear();
        var committed = entries.Where(x => x.Event == "commit")
            .Select(x => x.TransactionId).ToHashSet(StringComparer.Ordinal);
        foreach (var prepare in entries.Where(x => x.Event == "prepare" && x.IdempotencyKey != null))
        {
            string key = prepare.IdempotencyKey!;
            if (!Guid.TryParseExact(key, "N", out _) || prepare.RequestSha256?.Length != 64)
                throw new InvalidDataException("Invalid Factoria idempotency metadata.");
            bool isCommitted = committed.Contains(prepare.TransactionId);
            if (idempotency.TryGetValue(key, out var old))
            {
                if (old.Hash != prepare.RequestSha256 || (isCommitted && old.Committed != null))
                    throw new InvalidDataException("Conflicting or duplicate committed idempotency key.");
                if (isCommitted) idempotency[key] = (prepare.RequestSha256!, prepare);
            }
            else idempotency[key] = (prepare.RequestSha256!, isCommitted ? prepare : null);
        }
        initialized = true;
        return entries;
    }

    private void Append(Entry entry)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(entry);
        string frame = Convert.ToHexString(SHA256.HashData(payload)) + "\t" +
            Convert.ToBase64String(payload) + "\n";
        byte[] bytes = Encoding.ASCII.GetBytes(frame);
        using var stream = new FileStream(filename, FileMode.Append,
            FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }
}
