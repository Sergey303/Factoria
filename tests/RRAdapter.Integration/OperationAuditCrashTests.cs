using System.Diagnostics;
using System.Reflection;
using System.Xml.Linq;
using Factograph.Data;

/// <summary>
/// Killed-process verification of Factoria's write-ahead operation history.
/// Verifies audit/fog/service invariants, never physical Polar.DB files.
/// </summary>
internal static class OperationAuditCrashTests
{
    private const string Owner = "audit-crash-owner";
    private const string RecordId = "audit-crashed-record";
    private const string ClientKey = "9d4cb1c192de43868e051a3e8d01c4a0";
    private const string Word = "AUDITCRASHWORD";
    private static readonly XNamespace O = "http://fogid.net/o/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly string[] Boundaries =
    {
        "after-audit-prepare", "after-pending-marker", "after-fog",
        "after-index", "after-audit-commit", "after-journal", "after-generation"
    };
    private static readonly string Dll = Assembly.GetExecutingAssembly().Location;
    private static string Root => Path.Combine(Path.GetTempPath(), "factoria-audit-crash") + Path.DirectorySeparatorChar;

    private static string SafePath(string candidate)
    {
        string full = Path.GetFullPath(candidate);
        if (!full.StartsWith(Root, StringComparison.Ordinal) ||
            full == Root.TrimEnd(Path.DirectorySeparatorChar))
            throw new ArgumentException("Audit tests require isolated temporary directories.");
        return full;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("AUDIT_CRASH_FAIL " + message);
        Console.WriteLine("PASS " + message);
    }

    private static string Fog(string dir) => Path.Combine(dir, "source.fog");
    private static string Marker(string dir) => Path.Combine(dir, ".fog-index-pending");

    private static void Setup(string dir)
    {
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "db"));
        new XElement(Rdf + "RDF",
            new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
            new XAttribute("owner", Owner),
            new XAttribute("prefix", "audit-"),
            new XAttribute("counter", "10"),
            new XElement(O + "person", new XAttribute(Rdf + "about", "target"),
                new XElement(O + "name", "Target")))
            .Save(Fog(dir));
        new XElement("config",
            new XElement("database", new XAttribute("connectionstring",
                "rr:" + Path.Combine(dir, "db") + Path.DirectorySeparatorChar)),
            new XElement("LoadFog", new XAttribute("write", "yes"), Fog(dir)))
            .Save(Path.Combine(dir, "config.xml"));
        new XElement("Ontology").Save(Path.Combine(dir, "ontology.xml"));
    }

    private static FDataService Open(string dir) =>
        new(dir + Path.DirectorySeparatorChar, Path.Combine(dir, "ontology.xml"), null);

    internal static void RunChild(string untrustedPath, string boundary)
    {
        string dir = SafePath(untrustedPath);
        if (!Boundaries.Contains(boundary)) throw new ArgumentException("Unknown audit boundary");
        FDataService service = Open(dir);
        service.CommitCheckpointForTests = actual =>
        {
            if (actual != boundary) return;
            Console.WriteLine("AUDIT_READY " + boundary);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        };
        service.PutItem(Request());
        throw new Exception("Crash test failed to reach checkpoint.");
    }

    private static XElement Request() => new(O + "person",
        new XAttribute("owner", Owner),
        new XAttribute(OperationAuditJournal.IdempotencyAttribute, ClientKey),
        new XAttribute(Rdf + "about", RecordId),
        new XElement(O + "name", "Audit crash record"),
        new XElement(O + "description", Word),
        new XElement(O + "knows", new XAttribute(Rdf + "resource", "target")));

    private static void CrashAt(string dir, string boundary)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add(Dll);
        info.ArgumentList.Add("audit-child");
        info.ArgumentList.Add(dir);
        info.ArgumentList.Add(boundary);
        using Process child = Process.Start(info) ?? throw new Exception("Cannot start crash child");
        try
        {
            bool reached = false;
            for (int i = 0; i < 60; i++)
            {
                var lineTask = child.StandardOutput.ReadLineAsync();
                if (!lineTask.Wait(TimeSpan.FromSeconds(12)))
                    throw new TimeoutException("Audit boundary not reached: " + boundary);
                string? line = lineTask.Result;
                if (line is null) break;
                if (line == "AUDIT_READY " + boundary) { reached = true; break; }
            }
            if (!reached)
                throw new Exception("Child failed to reach " + boundary +
                    "; stderr: " + child.StandardError.ReadToEnd());
            child.Kill(entireProcessTree: true);
            Check(child.WaitForExit(10000), boundary + " child terminated");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit();
            }
        }
    }

    private static void Verify(string dir, string boundary)
    {
        bool shouldCommit = boundary is not "after-audit-prepare" and not "after-pending-marker";
        bool shouldHaveMarker = boundary != "after-audit-prepare";
        Check(File.Exists(Marker(dir)) == shouldHaveMarker, boundary + " marker expectation");
        bool fogCommitted = XElement.Load(Fog(dir)).Elements().Any(x =>
            (string?)x.Attribute(Rdf + "about") == RecordId);
        Check(fogCommitted == shouldCommit, boundary + " source publication expectation");
        var journal = new OperationAuditJournal(dir);
        var before = journal.ReadEntries();
        Check(before.Count(x => x.Event == "prepare") == 1, boundary + " one durable prepare");
        bool resolvedBeforeCrash = boundary is "after-audit-commit" or "after-journal" or "after-generation";
        Check(before.Count(x => x.Event == "commit") == (resolvedBeforeCrash ? 1 : 0),
            boundary + " commitment state before recovery");

        // Simulate a torn COMMIT frame: the valid PREPARE was durable, but
        // append did not reach the trailing newline before the process died.
        if (boundary == "after-index")
            File.AppendAllText(Path.Combine(dir, OperationAuditJournal.FileName),
                "partial-commit-without-newline");

        var service = Open(dir);
        Check((service.GetItemByIdBasic(RecordId, false) != null) == shouldCommit,
            boundary + " service reflects published Fog after recovery");
        Check(service.SearchByWords(Word).Any(x => (string?)x.Attribute("id") == RecordId)
            == shouldCommit, boundary + " search agrees with published operation");
        service.Close();
        Check(!File.Exists(Marker(dir)), boundary + " recovery marker removed");
        Check(!Directory.EnumerateFiles(dir, "source.fog.*.tmp").Any(),
            boundary + " orphaned staging file removed");

        var recovered = journal.ReadEntries();
        Check(recovered.Count(x => x.Event == "prepare") == 1,
            boundary + " original operation is not duplicated");
        Check(recovered.Count(x => x.Event == "commit") == (shouldCommit ? 1 : 0),
            boundary + " committed operation exactly once");
        Check(recovered.Count(x => x.Event == "abort") == (shouldCommit ? 0 : 1),
            boundary + " aborted operation accurately recorded");
        Check(recovered.Count == 2, boundary + " one prepare, one final status");
        service = Open(dir);
        service.Close();
        Check(journal.ReadEntries().Count == 2, boundary + " second reopen idempotent");

        // The same request key must replay the one committed operation after
        // a crash, or safely retry an uncommitted/aborted attempt.
        service = Open(dir);
        service.PutItem(Request());
        service.Close();
        Check(journal.ReadEntries().Count == (shouldCommit ? 2 : 4),
            boundary + " client retry avoids duplicate confirmed operation");
        Check(journal.ReadEntries().Count(x => x.Event == "commit") == 1,
            boundary + " exactly one successful client request after retry");
    }

    internal static void RunAll()
    {
        Directory.CreateDirectory(Root);
        foreach (string boundary in Boundaries)
        {
            string dir = SafePath(Path.Combine(Root, Guid.NewGuid().ToString("N")));
            try
            {
                Setup(dir);
                CrashAt(dir, boundary);
                Verify(dir, boundary);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
        }
        Console.WriteLine("AUDIT_CRASH_RECOVERY_PASSED");
    }
}
