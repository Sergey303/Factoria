using System.Xml.Linq;
using Factograph.Data;
using Xunit;

namespace Factograph.Data.Tests;

/// <summary>Concurrent public-service contracts and multi-source Fog behavior.</summary>
public sealed class Stage5Stage6ContractTests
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
