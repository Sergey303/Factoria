using System.Net;
using System.Xml.Linq;
using Factograph.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FactographWebApi.Tests;

public sealed class ApiContractTests
{
    private sealed class TestApi : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(),
            "factoria-api-tests-" + Guid.NewGuid().ToString("N"));
        private FDataService? _data;
        internal string WriterLockPath => Path.Combine(_root, ".fog-writer.lock");
        internal string GenerationPath => Path.Combine(_root, ".fog-commit-generation");

        internal TestApi()
        {
            Directory.CreateDirectory(_root);
            string db = Path.Combine(_root, "db");
            Directory.CreateDirectory(db);
            XNamespace o = "http://fogid.net/o/";
            XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
            string fog = Path.Combine(_root, "data.fog");
            new XElement(rdf + "RDF",
                new XAttribute(XNamespace.Xmlns + "rdf", rdf.NamespaceName),
                new XAttribute("owner", "test-owner"),
                new XAttribute("prefix", "api-"),
                new XAttribute("counter", "1"),
                new XElement(o + "person",
                    new XAttribute(rdf + "about", "alice"),
                    new XElement(o + "name", "Alice"),
                    new XElement(o + "description", "APISMOKETOKEN")))
                .Save(fog);
            new XElement("config",
                new XElement("database", new XAttribute("connectionstring",
                    "rr:" + db + Path.DirectorySeparatorChar)),
                new XElement("LoadFog", new XAttribute("write", "yes"), fog))
                .Save(Path.Combine(_root, "config.xml"));
            new XElement("Ontology").Save(Path.Combine(_root, "ontology.xml"));
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IFDataService>();
                _data = new FDataService(
                    _root + Path.DirectorySeparatorChar,
                    Path.Combine(_root, "ontology.xml"), null);
                services.AddSingleton<IFDataService>(_data);
            });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                base.Dispose(disposing: true);
                _data?.Close();
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            else base.Dispose(disposing: false);
        }
    }

    [Fact]
    public async Task Search_and_portrait_return_xml_on_a_real_isolated_service()
    {
        using var app = new TestApi();
        using var client = app.CreateClient();
        var found = await client.GetAsync("/xml/search/Ali");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Contains("alice", await found.Content.ReadAsStringAsync());

        var portrait = await client.GetAsync("/xml/portrait/alice");
        Assert.Equal(HttpStatusCode.OK, portrait.StatusCode);
        Assert.Contains("alice", await portrait.Content.ReadAsStringAsync());
        Assert.Equal("text/xml", portrait.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Busy_writer_results_in_503_without_leaking_a_server_exception()
    {
        using var app = new TestApi();
        using var client = app.CreateClient();
        using var writer = new FileStream(app.WriterLockPath,
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var result = await client.GetAsync("/xml/search/Ali");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Equal("1", result.Headers.RetryAfter?.Delta?.TotalSeconds.ToString()
            ?? result.Headers.GetValues("Retry-After").Single());
    }

    [Fact]
    public async Task Stale_service_results_in_503_instead_of_stale_data()
    {
        using var app = new TestApi();
        using var client = app.CreateClient();
        await File.WriteAllTextAsync(app.GenerationPath, Guid.NewGuid().ToString("N"));
        var result = await client.GetAsync("/xml/portrait/alice");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Contains("stale", await result.Content.ReadAsStringAsync());
    }
}
