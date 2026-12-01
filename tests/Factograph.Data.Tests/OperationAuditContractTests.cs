using System.Xml.Linq;
using Factograph.Data;
using Xunit;

namespace Factograph.Data.Tests;

/// <summary>Factoria-owned audit semantics, not storage-engine file tests.</summary>
public sealed class OperationAuditContractTests
{
    private static IReadOnlyList<OperationAuditJournal.Entry> Entries(ServiceWorkspace w) =>
        new OperationAuditJournal(Path.GetDirectoryName(w.AuditPath)!).ReadEntries();

    [Fact]
    public void Create_update_delete_are_recorded_once_in_commit_order()
    {
        using var w = new ServiceWorkspace();
        var service = w.Open();
        service.PutItem(ServiceWorkspace.OwnedItem("audit-id", "Created", "AUDITCREATE", "bob"));
        service.UpdateItem(new XElement(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(ServiceWorkspace.Rdf + "about", "audit-id"),
            new XElement(ServiceWorkspace.O + "name", "Updated")));
        service.PutItem(new XElement("delete",
            new XAttribute("owner", "test-owner"),
            new XAttribute(ServiceWorkspace.Rdf + "about", "audit-id")));
        service.Close();

        var records = Entries(w);
        Assert.Equal(6, records.Count);
        Assert.Equal(new[] { "prepare", "commit", "prepare", "commit", "prepare", "commit" },
            records.Select(x => x.Event));
        for (int i = 0; i < 3; i++)
        {
            var prepare = records[i * 2];
            var commit = records[i * 2 + 1];
            Assert.Equal(i + 1, prepare.Sequence);
            Assert.Equal(prepare.Sequence, commit.Sequence);
            Assert.Equal(prepare.TransactionId, commit.TransactionId);
            Assert.Equal("test-owner", prepare.Owner);
            Assert.Contains("audit-id", prepare.Xml);
            Assert.Equal(64, prepare.BeforeSha256?.Length);
            Assert.Equal(64, prepare.AfterSha256?.Length);
        }
        Assert.Contains("Updated", records[2].Xml);
        Assert.Contains("delete", records[4].Xml);

        service = w.Open();
        Assert.Null(service.GetItemByIdBasic("audit-id", false));
        service.Close();
        Assert.Equal(6, Entries(w).Count);
    }

    [Fact]
    public void Client_retry_with_same_idempotency_key_returns_original_created_record()
    {
        using var w = new ServiceWorkspace();
        string key = Guid.NewGuid().ToString("N");
        var request = new XElement(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(OperationAuditJournal.IdempotencyAttribute, key),
            new XElement(ServiceWorkspace.O + "name", "OnceFromClient"));
        var service = w.Open();
        var first = service.PutItem(new XElement(request));
        var second = service.PutItem(new XElement(request));
        Assert.Equal((string?)first.Attribute(ServiceWorkspace.Rdf + "about"),
            (string?)second.Attribute(ServiceWorkspace.Rdf + "about"));
        Assert.Equal(2, Entries(w).Count);
        service.Close();

        service = w.Open();
        var afterReopen = service.PutItem(new XElement(request));
        Assert.Equal((string?)first.Attribute(ServiceWorkspace.Rdf + "about"),
            (string?)afterReopen.Attribute(ServiceWorkspace.Rdf + "about"));
        Assert.Equal(2, Entries(w).Count);
        Assert.Equal(1, XElement.Load(w.FogPath).Elements().Count(x =>
            (string?)x.Attribute(ServiceWorkspace.Rdf + "about") ==
            (string?)first.Attribute(ServiceWorkspace.Rdf + "about")));
        service.Close();
    }

    [Fact]
    public void Repeated_partial_update_is_idempotent_and_preserves_other_fields()
    {
        using var w = new ServiceWorkspace();
        string key = Guid.NewGuid().ToString("N");
        var update = new XElement(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(OperationAuditJournal.IdempotencyAttribute, key),
            new XAttribute(ServiceWorkspace.Rdf + "about", "alice"),
            new XElement(ServiceWorkspace.O + "name", "NewAlice"));
        var service = w.Open();
        service.UpdateItem(new XElement(update));
        service.UpdateItem(new XElement(update));
        Assert.Equal(2, Entries(w).Count);
        service.Close();
        service = w.Open();
        service.UpdateItem(new XElement(update));
        Assert.Equal(2, Entries(w).Count);
        XElement alice = XElement.Load(w.FogPath).Elements()
            .Single(x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "alice");
        Assert.Equal("NewAlice", alice.Element(ServiceWorkspace.O + "name")?.Value);
        Assert.Equal("bob", (string?)alice.Element(ServiceWorkspace.O + "knows")
            ?.Attribute(ServiceWorkspace.Rdf + "resource"));
        service.Close();
    }

    [Fact]
    public void Reusing_client_key_for_different_request_is_rejected()
    {
        using var w = new ServiceWorkspace();
        string key = Guid.NewGuid().ToString("N");
        var service = w.Open();
        XElement Make(string name) => new(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(OperationAuditJournal.IdempotencyAttribute, key),
            new XElement(ServiceWorkspace.O + "name", name));
        service.PutItem(Make("Original"));
        Assert.Throws<InvalidOperationException>(() => service.PutItem(Make("Different")));
        Assert.Equal(2, Entries(w).Count);
        Assert.DoesNotContain(XElement.Load(w.FogPath).Elements(),
            x => x.Element(ServiceWorkspace.O + "name")?.Value == "Different");
        service.Close();
    }

    [Fact]
    public void Repeated_same_payload_produces_distinct_committed_operations()
    {
        using var w = new ServiceWorkspace();
        var service = w.Open();
        service.PutItem(ServiceWorkspace.OwnedItem("same", "Same", "SAMEPAYLOAD"));
        service.PutItem(ServiceWorkspace.OwnedItem("same", "Same", "SAMEPAYLOAD"));
        service.Close();
        var entries = Entries(w);
        Assert.Equal(4, entries.Count);
        Assert.NotEqual(entries[0].TransactionId, entries[2].TransactionId);
        Assert.NotEqual(entries[0].AfterSha256, entries[2].AfterSha256);
        Assert.Equal(2, entries.Count(x => x.Event == "commit"));
    }

    [Fact]
    public void Different_Fog_owners_share_one_ordered_audit()
    {
        using var w = new ServiceWorkspace(multipleFogs: true);
        var service = w.Open();
        service.PutItem(ServiceWorkspace.OwnedItem("local-audit", "Local", "LOCALWORD"));
        XElement other = ServiceWorkspace.OwnedItem("remote-audit", "Remote", "REMOTEWORD");
        other.SetAttributeValue("owner", "second-owner");
        service.PutItem(other);
        service.Close();
        var prepared = Entries(w).Where(x => x.Event == "prepare").ToArray();
        Assert.Equal(2, prepared.Length);
        Assert.Equal(new long[] { 1, 2 }, prepared.Select(x => x.Sequence));
        Assert.Equal(new[] { "test-owner", "second-owner" }, prepared.Select(x => x.Owner));
        Assert.Equal(Path.GetFullPath(w.FogPath), prepared[0].FogPath);
        Assert.Equal(Path.GetFullPath(w.SecondFogPath), prepared[1].FogPath);
    }

    [Fact]
    public void Unavailable_authoritative_audit_rejects_write_before_Fog_publication()
    {
        using var w = new ServiceWorkspace();
        var service = w.Open();
        string before = File.ReadAllText(w.FogPath);
        Directory.CreateDirectory(w.AuditPath);
        try
        {
            Exception? failure = Record.Exception(() => service.PutItem(
                ServiceWorkspace.OwnedItem("unlogged", "Unlogged", "NOAUDIT")));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.Equal(before, File.ReadAllText(w.FogPath));
            Assert.False(File.Exists(w.PendingPath));
        }
        finally { Directory.Delete(w.AuditPath); }
        service.Close();
    }

    [Fact]
    public void Unterminated_trailing_frame_is_discarded_without_losing_confirmed_history()
    {
        using var w = new ServiceWorkspace();
        var service = w.Open();
        service.PutItem(ServiceWorkspace.OwnedItem("durable", "Durable", "DURABLEWORD"));
        service.Close();
        File.AppendAllText(w.AuditPath, "incomplete without newline");
        service = w.Open();
        Assert.NotNull(service.GetItemByIdBasic("durable", false));
        service.Close();
        Assert.Equal(2, Entries(w).Count);
        Assert.EndsWith("\n", File.ReadAllText(w.AuditPath));
    }

    [Fact]
    public void Unmatched_Fog_after_unfinished_prepare_fails_closed()
    {
        using var w = new ServiceWorkspace();
        var service = (FDataService)w.Open();
        service.CommitCheckpointForTests = checkpoint =>
        {
            if (checkpoint == "after-audit-prepare")
                throw new IOException("Simulated termination before source publication");
        };
        Assert.Throws<IOException>(() => service.PutItem(
            ServiceWorkspace.OwnedItem("not-published", "Unpublished", "UNPUBLISHEDWORD")));
        service.Close();
        var source = XElement.Load(w.FogPath);
        source.SetAttributeValue("untracked-external-mutation", "yes");
        source.Save(w.FogPath);
        Assert.Throws<InvalidDataException>(() => w.Open());
    }

    [Fact]
    public void Corrupted_complete_frame_fails_closed_instead_of_silently_repairing_history()
    {
        using var w = new ServiceWorkspace();
        var service = w.Open();
        service.PutItem(ServiceWorkspace.OwnedItem("durable", "Durable", "DURABLEWORD"));
        service.Close();
        string content = File.ReadAllText(w.AuditPath);
        File.WriteAllText(w.AuditPath, (content[0] == 'A' ? "B" : "A") + content[1..]);
        Assert.Throws<InvalidDataException>(() => w.Open());
    }
}
