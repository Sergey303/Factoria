using Factograph.Data.Adapters;
using System.Xml.Linq;

if (args.Length == 1 && args[0] == "audit-crash-recovery")
{
    OperationAuditCrashTests.RunAll();
    return;
}

if (args.Length == 3 && args[0] == "audit-child")
{
    OperationAuditCrashTests.RunChild(args[1], args[2]);
    return;
}

if (args.Length == 1 && args[0] == "fog-recovery-all")
{
    FogRecoveryCrashTests.RunAll();
    return;
}

if (args.Length == 3 && args[0] == "fog-recovery-child")
{
    FogRecoveryCrashTests.RunChild(args[1], args[2]);
    return;
}

if (args.Length == 2 && args[0] == "adapter-stress-all")
{
    AdapterStressRunner.RunAll(int.Parse(args[1]));
    return;
}

if (args.Length > 0 && args[0].StartsWith("adapter-stress-", StringComparison.Ordinal))
{
    AdapterStressScenarios.Run(args);
    return;
}

const string ontology = "http://fogid.net/o/";
const string rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

bool crossVersion = args.Length == 2 && (args[0] == "seed-legacy" || args[0] == "verify-legacy");
if (args.Length != 0 && !crossVersion) throw new ArgumentException("Expected seed-legacy/verify-legacy and a temp database path");
string db = crossVersion ? Path.GetFullPath(args[1]) :
    Path.Combine(Path.GetTempPath(), "factoria-rradapter-integration", Guid.NewGuid().ToString("N"));
string safeRoot = Path.Combine(Path.GetTempPath(), "factoria-rradapter-integration") + Path.DirectorySeparatorChar;
if (!db.StartsWith(safeRoot, StringComparison.Ordinal)) throw new ArgumentException("Test storage must be under its dedicated temporary directory");
Directory.CreateDirectory(db);
string connection = "rr:" + db + Path.DirectorySeparatorChar;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

XElement Item(string id, string name, string description, string? target = null) =>
    new(XName.Get("person", ontology),
        new XAttribute(XName.Get("about", rdf), id),
        new XElement(XName.Get("name", ontology), name),
        new XElement(XName.Get("description", ontology), description),
        target is null ? null : new XElement(XName.Get("knows", ontology), new XAttribute(XName.Get("resource", rdf), target)));

bool HasResult(IEnumerable<XElement> records, string id) =>
    records.Any(r => (string?)r.Attribute("id") == id);

RRAdapter Open() { var adapter = new RRAdapter(null); adapter.Init(connection); return adapter; }

try
{
    Console.WriteLine("TEST DATA ROOT=" + db);
    if (args.Length == 2 && args[0] == "verify-legacy")
    {
        var legacy = Open();
        Check(legacy.GetRecord("alice") is not null, "legacy 2.1.0 primary key reopen");
        Check(HasResult(legacy.SearchByName("Ali"), "alice"), "legacy 2.1.0 name index reopen");
        Check(HasResult(legacy.SearchByWords("ORCHARD"), "alice"), "legacy 2.1.0 word index reopen");
        Check(legacy.GetInverseRecords("bob").Any(), "legacy 2.1.0 inverse index reopen");
        legacy.PutItem(Item("alice", "Alicia North", "Blueberry project", "bob"));
        Check(HasResult(legacy.SearchByName("Alic"), "alice"), "legacy 2.1.0 update with 3.1.1");
        legacy.Close();
        legacy = Open();
        Check(HasResult(legacy.SearchByName("Alic"), "alice"), "legacy 2.1.0 updated name survives reopen");
        Check(HasResult(legacy.SearchByWords("BLUEBERRY"), "alice"), "legacy 2.1.0 updated words survive reopen");
        Check(!HasResult(legacy.SearchByWords("ORCHARD"), "alice"), "legacy 2.1.0 old words excluded");
        Check(legacy.GetInverseRecords("bob").Any(), "legacy 2.1.0 inverse links survive update");
        legacy.Close();
        Console.WriteLine("LEGACY 2.1.0 COMPATIBILITY PASSED");
        return;
    }
    var adapter = Open();
    adapter.StartFillDb(_ => { });
    adapter.LoadXFlow(new[] {
        Item("alice", "Alice North", "Orchard project", "bob"),
        Item("bob", "Bob West", "Museum collection")
    }, new Dictionary<string, string>());
    adapter.FinishFillDb(_ => { });
    if (args.Length == 2 && args[0] == "seed-legacy")
    {
        adapter.Close();
        Console.WriteLine("LEGACY 2.1.0 DATABASE SEEDED");
        return;
    }
    Check(adapter.GetRecord("alice") is not null, "load by primary key");
    Check(HasResult(adapter.SearchByName("Ali"), "alice"), "name prefix search");
    Check(HasResult(adapter.SearchByWords("ORCHARD"), "alice"), "word search");
    Check(adapter.GetInverseRecords("bob").Any(), "inverse links");
    Check(adapter.GetItemByIdBasic("bob", true)?.Elements("inverse").Any() == true, "inverse XML");
    XElement view = new XElement("record",
        new XElement("field", new XAttribute("prop", ontology + "name")),
        new XElement("direct", new XAttribute("prop", ontology + "knows"),
            new XElement("record",
                new XElement("field", new XAttribute("prop", ontology + "name")))));
    XElement? aliceView = adapter.GetItemById("alice", view);
    Check(aliceView?.Elements("field").Any(x => x.Value == "Alice North") == true,
        "formatted lookup projects requested fields");
    Check(aliceView?.Elements("direct").Elements("record")
        .Elements("field").Any(x => x.Value == "Bob West") == true,
        "formatted lookup projects linked records");
    XElement inverseView = new XElement("record",
        new XElement("inverse", new XAttribute("prop", ontology + "knows"),
            new XElement("record",
                new XElement("field", new XAttribute("prop", ontology + "name")))));
    Check(adapter.GetItemById("bob", inverseView)?
        .Elements("inverse").Elements("record").Elements("field")
        .Any(x => x.Value == "Alice North") == true,
        "formatted lookup projects inverse records");
    Check(adapter.GetItemById("nonexistent", view) is null,
        "formatted lookup returns null for missing records");
    adapter.Close();

    adapter = Open();
    Check(adapter.GetRecord("alice") is not null, "reopen primary key");
    Check(HasResult(adapter.SearchByName("Ali"), "alice"), "reopen name prefix");
    Check(HasResult(adapter.SearchByWords("ORCHARD"), "alice"), "reopen word index");
    Check(adapter.GetInverseRecords("bob").Any(), "reopen inverse index");
    var oldAlice = adapter.GetItemByIdBasic("alice", false)?.ToString();
    bool substituteRejected = false;
    try
    {
        adapter.PutItem(new XElement(XName.Get("substitute", "http://fogid.net/o/"),
            new XAttribute("old-id", "alice"),
            new XAttribute("new-id", "bob")));
    }
    catch (NotSupportedException)
    {
        substituteRejected = true;
    }
    Check(substituteRejected, "substitute explicitly rejected instead of silently ignored");
    bool canonicalSubstituteRejected = false;
    try
    {
        adapter.PutItem(new XElement(XName.Get("substitute", "http://fogid.net/u/"),
            new XAttribute(XName.Get("about", rdf), "alice"),
            new XElement(XName.Get("newid", "http://fogid.net/u/"),
                new XAttribute(XName.Get("resource", rdf), "bob"))));
    }
    catch (NotSupportedException)
    {
        canonicalSubstituteRejected = true;
    }
    Check(canonicalSubstituteRejected, "canonical substitute explicitly rejected");
    Check(adapter.GetItemByIdBasic("alice", false)?.ToString() == oldAlice,
        "rejected substitute does not change existing resource");
    Check(HasResult(adapter.SearchByName("Ali"), "alice"),
        "rejected substitute preserves name index");
    Check(adapter.GetInverseRecords("bob").Any(),
        "rejected substitute preserves inverse index");
    adapter.PutItem(Item("alice", "Alicia North", "Blueberry project", "bob"));
    Check(HasResult(adapter.SearchByName("Alic"), "alice"), "updated name search");
    Check(!HasResult(adapter.SearchByName("Alice"), "alice"), "old name removed from search");
    Check(HasResult(adapter.SearchByWords("BLUEBERRY"), "alice"), "updated word search");
    Check(!HasResult(adapter.SearchByWords("ORCHARD"), "alice"), "old word removed from search");
    adapter.Close();

    adapter = Open();
    Check(HasResult(adapter.SearchByName("Alic"), "alice"), "second reopen updated name");
    Check(HasResult(adapter.SearchByWords("BLUEBERRY"), "alice"), "second reopen updated word");
    adapter.PutItem(new XElement("delete", new XAttribute(XName.Get("about", rdf), "alice")));
    Check(adapter.GetItemByIdBasic("alice", false) is null, "tombstone hides deleted record");
    Check(!HasResult(adapter.SearchByName("Alic"), "alice"), "tombstone hides from name index");
    Check(!adapter.GetInverseRecords("bob").Any(), "tombstone removes inverse index");
    adapter.Close();

    adapter = Open();
    Check(adapter.GetItemByIdBasic("alice", false) is null, "reopen deleted record");
    Check(!HasResult(adapter.SearchByWords("BLUEBERRY"), "alice"), "reopen deleted word index");
    Check(adapter.Delete("alice") is null, "delete missing id is idempotent");
    adapter.PutItem(Item("deletable", "Temporary", "Deletion check", "bob"));
    XElement? removed = adapter.Delete("deletable");
    Check((string?)removed?.Attribute("id") == "deletable",
        "Delete returns previous record");
    Check(adapter.GetItemByIdBasic("deletable", false) is null,
        "Delete hides primary key immediately");
    Check(!HasResult(adapter.SearchByName("Temporary"), "deletable"),
        "Delete hides secondary name index");
    adapter.Close();
    adapter = Open();
    Check(adapter.GetItemByIdBasic("deletable", false) is null,
        "Delete survives reopen");
    adapter.Close();

    // Full Fog rebuild supplies resolved substitution mappings. RRAdapter must
    // rewrite incoming rdf:resource links before constructing inverse indexes.
    adapter = Open();
    adapter.StartFillDb(_ => { });
    adapter.LoadXFlow(new[] {
        Item("alice", "Alice", "Linked to old identity", "old-bob"),
        Item("bob", "Bob", "Current target")
    }, new Dictionary<string, string> {
        ["old-bob"] = "bob",
        ["deleted-id"] = null!
    });
    adapter.FinishFillDb(_ => { });
    Check(adapter.GetInverseRecords("bob").Any(),
        "substitute rebuild redirects inverse links to replacement");
    Check(!adapter.GetInverseRecords("old-bob").Any(),
        "substitute rebuild removes obsolete inverse links");
    adapter.Close();
    adapter = Open();
    Check(adapter.GetInverseRecords("bob").Any(),
        "substitute redirect survives reopen");
    Check(!adapter.GetInverseRecords("old-bob").Any(),
        "obsolete inverse link stays absent after reopen");
    adapter.Close();
    // Real Fog pipeline: transitive substitution must resolve to the final
    // identity, and cycles must fail before LoadXFlow clears any live data.
    string fogPath = Path.Combine(db, "p0-substitute.fog");
    var rootName = XName.Get("RDF", rdf);
    XElement Redirect(string oldId, string newId) =>
        new(XName.Get("substitute", "http://fogid.net/o/"),
            new XAttribute("old-id", oldId),
            new XAttribute("new-id", newId));
    XElement CanonicalRedirect(string oldId, string newId) =>
        new(XName.Get("substitute", "http://fogid.net/o/"),
            new XAttribute(XName.Get("about", rdf), oldId),
            new XElement(XName.Get("newid", "http://fogid.net/u/"),
                new XAttribute(XName.Get("resource", rdf), newId)));
    new XElement(rootName,
        Item("alice", "Alice", "Follows replacement", "old-bob"),
        Item("bob", "Bob", "Target"),
        Redirect("old-bob", "middle-bob"),
        CanonicalRedirect("middle-bob", "bob")).Save(fogPath);
    adapter = Open();
    adapter.FillDb(new[] { new FogInfo { pth = fogPath } }, _ => { });
    adapter.FinishFillDb(_ => { });
    Check(adapter.GetInverseRecords("bob").Any(),
        "transitive Fog substitution redirects to final target");
    Check(!adapter.GetInverseRecords("old-bob").Any(),
        "transitive Fog substitution removes old inverse key");
    adapter.Close();
    new XElement(rootName,
        Item("alice", "Alice", "Original", "bob"),
        Item("bob", "Bob", "Target"),
        Redirect("cycle-a", "cycle-b"),
        CanonicalRedirect("cycle-b", "cycle-a")).Save(fogPath);
    adapter = Open();
    bool cycleRejected = false;
    try
    {
        adapter.FillDb(new[] { new FogInfo { pth = fogPath } }, _ => { });
    }
    catch (InvalidDataException)
    {
        cycleRejected = true;
    }
    Check(cycleRejected, "cyclic Fog substitution rejected without recursion");
    Check(adapter.GetRecord("alice") is not null,
        "cycle failure preserves the previous database");
    adapter.Close();

    // Malformed directives must not start a destructive rebuild either.
    new XElement(rootName,
        new XElement(XName.Get("substitute", "http://fogid.net/o/"),
            new XAttribute(XName.Get("about", rdf), "bob"))).Save(fogPath);
    adapter = Open();
    bool malformedRejected = false;
    try
    {
        adapter.FillDb(new[] { new FogInfo { pth = fogPath } }, _ => { });
    }
    catch (InvalidDataException)
    {
        malformedRejected = true;
    }
    Check(malformedRejected, "incomplete canonical substitute rejected");
    Check(adapter.GetRecord("alice") is not null,
        "malformed directive does not clear existing database");
    adapter.Close();
    // Prepare a replacement generation without clearing or updating the active
    // USequence. A later publisher can point CURRENT to this directory.
    new XElement(rootName,
        Item("next-alice", "Next Alice", "ISOLATEDBUILD", "next-bob"),
        Item("next-bob", "Next Bob", "Fresh target")).Save(fogPath);
    string preparedRoot = Path.Combine(db, "prepared-generation");
    adapter = Open();
    string? unchanged = adapter.GetItemByIdBasic("alice", false)?.ToString();
    adapter.PrepareIsolatedGeneration(preparedRoot,
        new[] { new FogInfo { pth = fogPath } });
    Check(adapter.GetItemByIdBasic("alice", false)?.ToString() == unchanged,
        "isolated preparation leaves active database unchanged");
    Check(adapter.GetRecord("next-alice") is null,
        "staged records are not visible in active database");
    adapter.Close();
    var prepared = new RRAdapter(null);
    prepared.Init("rr:" + preparedRoot + Path.DirectorySeparatorChar);
    Check(HasResult(prepared.SearchByWords("ISOLATEDBUILD"), "next-alice"),
        "prepared generation has searchable word index");
    Check(prepared.GetInverseRecords("next-bob").Any(),
        "prepared generation has inverse index");
    prepared.Close();
    // A generation switch reuses the adapter object: physical stream file
    // numbering must restart at zero instead of creating new empty files.
    prepared.Init("rr:" + preparedRoot + Path.DirectorySeparatorChar);
    Check(HasResult(prepared.SearchByWords("ISOLATEDBUILD"), "next-alice"),
        "same adapter instance can reopen prepared generation");
    Check(prepared.GetInverseRecords("next-bob").Any(),
        "reopened adapter retains prepared inverse index");
    prepared.Close();
    Console.WriteLine("ALL INTEGRATION CHECKS PASSED");
}
finally
{
    // This test creates its own unique temporary directory and never touches configured production cassettes.
    if (!crossVersion) Directory.Delete(db, recursive: true);
}
