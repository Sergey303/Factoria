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
    private sealed class FakeService : IFDataService
    {
        // A test-specific service has no real storage and never points to
        // application files. Most members delegate to a small in-memory model.
        private readonly Dictionary<string, XElement> _items = new();
        internal bool FailBusy { get; set; }
        internal bool FailStale { get; set; }

        public FakeService()
        {
            _items["alice"] = new XElement("record", new XAttribute("id", "alice"),
                new XElement("field", new XAttribute("prop", "name"), "Alice"));
        }

        private void Check()
        {
            if (FailBusy) throw new IOException("Writer is active");
            if (FailStale) throw new InvalidOperationException(
                "Factoria Fog state changed in another service instance.");
        }

        public IEnumerable<XElement> SearchByName(string value)
        {
            Check();
            return _items.Where(x => x.Key.Contains(value, StringComparison.OrdinalIgnoreCase))
                .Select(x => new XElement(x.Value)).ToArray();
        }
        public XElement? GetItemByIdBasic(string id, bool inverse)
        {
            Check();
            return _items.TryGetValue(id, out var rec) ? new XElement(rec) : null;
        }

        // Remaining IFDataService members are supplied in a separate wrapper
        // based on the actual public interface.
    }
}
