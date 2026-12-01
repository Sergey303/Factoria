using System.Xml.Linq;
using Factograph.Data;
using Xunit;

namespace Factograph.Data.Tests;

/// <summary>Concurrent public-service contracts and multi-source Fog behavior.</summary>
public sealed class ServiceConsistencyContractTests
{
    [Theory]
    [InlineData("after-fog")]
    [InlineData("after-index")]
    public async Task Reads_are_fenced_while_an_operation_is_in_flight(string checkpoint)
    {
        using var workspace = new ServiceWorkspace();
        var service = (FDataService)workspace.Open();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.CommitCheckpointForTests = stage =>
        {
            if (stage != checkpoint) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Test did not release writer");
        };

        Task writer = Task.Run(() => service.PutItem(
            ServiceWorkspace.OwnedItem("in-flight", "Flight", "INFLIGHTWORD", "bob")));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)),
                $"Writer never reached {checkpoint}");
            Assert.Throws<IOException>(() =>
                service.GetItemByIdBasic("in-flight", false));
            Assert.Throws<IOException>(() =>
                service.SearchByWords("INFLIGHTWORD").ToArray());
            Assert.Throws<IOException>(() => service.GetAll().ToArray());
        }
        finally
        {
            release.Set();
        }

        await writer.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(service.GetItemByIdBasic("in-flight", false));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("INFLIGHTWORD"), "in-flight"));
        service.Close();
    }

    [Fact]
    public async Task UpdateItem_is_one_exclusive_read_modify_write_operation()
    {
        using var workspace = new ServiceWorkspace();
        var service = (FDataService)workspace.Open();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.CommitCheckpointForTests = stage =>
        {
            if (stage != "after-fog") return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Test did not release update");
        };

        var nameChange = new XElement(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(ServiceWorkspace.Rdf + "about", "alice"),
            new XElement(ServiceWorkspace.O + "name", "Alice Changed"));
        Task first = Task.Run(() => service.UpdateItem(nameChange));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var descriptionChange = new XElement(ServiceWorkspace.O + "person",
                new XAttribute("owner", "test-owner"),
                new XAttribute(ServiceWorkspace.Rdf + "about", "alice"),
                new XElement(ServiceWorkspace.O + "description", "LATESTDESCRIPTION"));
            Assert.Throws<IOException>(() => service.UpdateItem(descriptionChange));
        }
        finally
        {
            release.Set();
        }
        await first.WaitAsync(TimeSpan.FromSeconds(15));
        service.CommitCheckpointForTests = null;

        service.UpdateItem(new XElement(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(ServiceWorkspace.Rdf + "about", "alice"),
            new XElement(ServiceWorkspace.O + "description", "LATESTDESCRIPTION")));

        XElement fogAlice = XElement.Load(workspace.FogPath).Elements()
            .Single(x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "alice");
        Assert.Equal("Alice Changed", fogAlice.Element(ServiceWorkspace.O + "name")?.Value);
        Assert.Equal("LATESTDESCRIPTION",
            fogAlice.Element(ServiceWorkspace.O + "description")?.Value);
        service.Close();

        service = (FDataService)workspace.Open();
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("LATESTDESCRIPTION"), "alice"));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByName("Alice Changed"), "alice"));
        service.Close();
    }

    [Fact]
    public void Partial_update_preserves_preexisting_direct_reference()
    {
        using var workspace = new ServiceWorkspace();
        IFDataService service = workspace.Open();
        Assert.Contains(service.GetItemByIdBasic("bob", true)
            .Descendants("record"),
            x => (string?)x.Attribute("id") == "alice");

        service.UpdateItem(new XElement(ServiceWorkspace.O + "person",
            new XAttribute("owner", "test-owner"),
            new XAttribute(ServiceWorkspace.Rdf + "about", "alice"),
            new XElement(ServiceWorkspace.O + "name", "AliceOnlyNameChanged")));

        XElement alice = XElement.Load(workspace.FogPath).Elements()
            .Single(x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "alice");
        Assert.Equal("bob", (string?)alice.Element(ServiceWorkspace.O + "knows")
            ?.Attribute(ServiceWorkspace.Rdf + "resource"));
        Assert.Contains(service.GetItemByIdBasic("bob", true)
            .Descendants("record"),
            x => (string?)x.Attribute("id") == "alice");
        service.Close();

        service = workspace.Open();
        Assert.Contains(service.GetItemByIdBasic("bob", true)
            .Descendants("record"),
            x => (string?)x.Attribute("id") == "alice");
        service.Close();
    }

    [Fact]
    public void Cassette_current_and_originals_are_loaded_and_writes_preserve_other_sources()
    {
        using var workspace = new ServiceWorkspace(withCassette: true);
        IFDataService service = workspace.Open();
        Assert.Single(service.Cassettes);
        Assert.True(service.HasWritabeFogForUser("cassette-owner"));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("CASSETTEBASE"), "cassette-root"));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("ORIGINALWORD"), "cassette-original"));

        var addition = ServiceWorkspace.OwnedItem(
            "cassette-new", "CassetteNew", "CASSETTENEWWORD", "bob");
        addition.SetAttributeValue("owner", "cassette-owner");
        service.PutItem(addition);
        Assert.Contains(XElement.Load(workspace.CassetteFogPath).Elements(),
            x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "cassette-new");
        Assert.DoesNotContain(XElement.Load(workspace.FogPath).Elements(),
            x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "cassette-new");

        service.Close();
        service = workspace.Open();
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("CASSETTENEWWORD"), "cassette-new"));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("ORIGINALWORD"), "cassette-original"));
        service.Close();
    }

    [Fact]
    public void Multi_Fog_deletion_removes_cross_source_inverse_link_after_reopen()
    {
        using var workspace = new ServiceWorkspace(multipleFogs: true);
        IFDataService service = workspace.Open();
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("CROSSWORD"), "cross"));
        service.PutItem(new XElement("delete",
            new XAttribute("owner", "second-owner"),
            new XAttribute(ServiceWorkspace.Rdf + "about", "cross")));
        Assert.Null(service.GetItemByIdBasic("cross", false));
        Assert.DoesNotContain(service.GetItemByIdBasic("bob", true)
            .Descendants("record"),
            x => (string?)x.Attribute("id") == "cross");
        service.Close();

        service = workspace.Open();
        Assert.Null(service.GetItemByIdBasic("cross", false));
        Assert.False(ServiceWorkspace.ContainsId(
            service.SearchByWords("CROSSWORD"), "cross"));
        Assert.DoesNotContain(service.GetItemByIdBasic("bob", true)
            .Descendants("record"),
            x => (string?)x.Attribute("id") == "cross");
        service.Close();
    }

    [Fact]
    public void Seeded_stateful_create_update_delete_sequences_match_Fog_and_public_queries()
    {
        using var workspace = new ServiceWorkspace();
        IFDataService service = workspace.Open();
        var random = new Random(23071);
        var expected = new Dictionary<string, (string Name, string Word)>();
        for (int step = 0; step < 75; step++)
        {
            int slot = random.Next(12);
            string id = "model-" + slot;
            bool delete = random.Next(5) == 0;
            if (delete)
            {
                service.PutItem(new XElement("delete",
                    new XAttribute("owner", "test-owner"),
                    new XAttribute(ServiceWorkspace.Rdf + "about", id)));
                expected.Remove(id);
            }
            else
            {
                string name = "Person" + step;
                string word = "UNIQUEWORD" + step;
                service.PutItem(ServiceWorkspace.OwnedItem(id, name, word, "bob"));
                expected[id] = (name, word);
            }

            if (step % 15 != 14) continue;
            foreach (var pair in expected)
            {
                Assert.NotNull(service.GetItemByIdBasic(pair.Key, false));
                Assert.True(ServiceWorkspace.ContainsId(
                    service.SearchByName(pair.Value.Name), pair.Key));
                Assert.True(ServiceWorkspace.ContainsId(
                    service.SearchByWords(pair.Value.Word), pair.Key));
            }
            service.Close();
            service = workspace.Open();
            foreach (var pair in expected)
                Assert.True(ServiceWorkspace.ContainsId(
                    service.SearchByWords(pair.Value.Word), pair.Key));
        }

        XElement persisted = XElement.Load(workspace.FogPath);
        foreach (var pair in expected)
        {
            Assert.Contains(persisted.Elements(),
                x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == pair.Key
                     && x.Element(ServiceWorkspace.O + "name")?.Value == pair.Value.Name);
        }
        for (int slot = 0; slot < 12; slot++)
        {
            string id = "model-" + slot;
            if (!expected.ContainsKey(id))
                Assert.Null(service.GetItemByIdBasic(id, false));
        }
        service.Close();
    }

    [Fact]
    public void Two_Fog_sources_have_independent_owners_and_consistent_cross_references()
    {
        using var workspace = new ServiceWorkspace(multipleFogs: true);
        IFDataService service = workspace.Open();

        Assert.True(service.HasWritabeFogForUser("test-owner"));
        Assert.True(service.HasWritabeFogForUser("second-owner"));
        Assert.True(ServiceWorkspace.ContainsId(service.SearchByWords("CROSSWORD"), "cross"));
        Assert.Contains(service.GetItemByIdBasic("bob", true).Elements("inverse"),
            x => (string?)x.Attribute("prop") == ServiceWorkspace.O.NamespaceName + "knows");

        XElement other = ServiceWorkspace.OwnedItem(
            "remote", "Remote", "SECONDOWNERWORD", "alice");
        other.SetAttributeValue("owner", "second-owner");
        service.PutItem(other);
        Assert.Contains(XElement.Load(workspace.SecondFogPath).Elements(),
            x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "remote");
        Assert.DoesNotContain(XElement.Load(workspace.FogPath).Elements(),
            x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "remote");

        service.PutItem(ServiceWorkspace.OwnedItem(
            "local", "Local", "FIRSTOWNERWORD", "remote"));
        Assert.Contains(XElement.Load(workspace.FogPath).Elements(),
            x => (string?)x.Attribute(ServiceWorkspace.Rdf + "about") == "local");
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("FIRSTOWNERWORD"), "local"));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("SECONDOWNERWORD"), "remote"));
        service.Close();

        service = workspace.Open();
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("FIRSTOWNERWORD"), "local"));
        Assert.True(ServiceWorkspace.ContainsId(
            service.SearchByWords("SECONDOWNERWORD"), "remote"));
        Assert.Contains(service.GetItemByIdBasic("remote", true).Elements("inverse"),
            x => (string?)x.Attribute("prop") == ServiceWorkspace.O.NamespaceName + "knows");
        service.Close();
    }
}
