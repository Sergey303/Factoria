using Factograph.Data.r;
using Factograph.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using System.Xml.Linq;
using System.Runtime.CompilerServices;

var builder = WebApplication.CreateBuilder(args);
// Resolve data files relative to the application's web root, not to the
// process working directory. Preserve the on-disk Ontology.xml case on Linux.
builder.Services.AddSingleton<Factograph.Data.IFDataService>(_ =>
{
    string webRoot = builder.Environment.WebRootPath
        ?? Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
    return new Factograph.Data.FDataService(
        webRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
        Path.Combine(webRoot, "Ontology.xml"),
        Path.Combine(webRoot, "dictionary.zip"));
});

var app = builder.Build();

// A concurrent Factoria writer or an obsolete service instance must never
// be reported as HTTP 200 (or exposed as an unhandled 500).
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (IOException) when (context.Request.Path.StartsWithSegments("/xml"))
    {
        if (context.Response.HasStarted) throw;
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";
        await context.Response.WriteAsync("Factoria data temporarily unavailable; retry.");
    }
    catch (InvalidOperationException ex) when (
        context.Request.Path.StartsWithSegments("/xml") &&
        ex.Message.StartsWith("Factoria Fog state changed", StringComparison.Ordinal))
    {
        if (context.Response.HasStarted) throw;
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";
        await context.Response.WriteAsync("Factoria data instance is stale; restart the service.");
    }
});


//app.MapGet("/", () => "Hello World!");
app.MapGet("/", () => Results.Content(
    $@"<html><head><meta charset='utf-8'></head><body>
<div><a href='/xml/search/кассеты'>кассеты</a></div>
<div><a href='/xml/portrait/cassetterootcollection'>Коллекция кассет</a></div>
<div><a href='/photo/uri/uri'>Фото uri</a></div>
</body></html>
", "text/html"));
app.MapGet("/xml/search/{ss}", (Factograph.Data.IFDataService db, HttpRequest request, string ss) =>
{
    var sbor = new XElement("items", db.SearchByName(ss));
    return Results.Content($"{sbor}", "text/xml");
});
app.MapGet("/xml/portrait/{id}", (Factograph.Data.IFDataService db, HttpRequest request, string id) =>
{
    var portrait = db.GetItemByIdBasic(id, true);
    return Results.Content($"{portrait}", "text/xml");
});
app.MapGet("/xml/tree/{id}", (Factograph.Data.IFDataService db, HttpRequest request, string id) =>
{
    var rrec = db.GetRRecord(id, true);
    XElement tree = new XElement("empty");
    if (rrec != null)
    {
        var shablon = Rec.GetUniShablon(rrec.Tp, 2, null, db.ontology);
        var rec = Rec.Build(rrec, shablon, db.ontology, idd => db.GetRRecord(idd, false));
        tree = Util.RecToXml(rec);
    }
    return Results.Content($"{tree.ToString()}", "text/xml");
});
//app.MapGet("/xml/tree2/{id}", (Factograph.Data.IFDataService db, HttpRequest request, string id) =>
//{
//    var rrec = db.GetRRecord(id, true);
//    XElement tree = new XElement("empty");
//    if (rrec != null)
//    {
//        var shablon = Rec.GetUniShablon(rrec.Tp, 2, null, db.ontology);
//        var rec = Rec.Build(rrec, shablon, db.ontology, idd => db.GetRRecord(idd, false));
//        tree = Util.RecToXml2(rec);
//    }
//    return Results.Content($"{tree.ToString()}", "text/xml");
//});
app.MapGet("/photo", (Factograph.Data.IFDataService db, HttpRequest request) =>
{
    string? uri = request.Query["uri"];
    string? s = request.Query["s"];
    string sz = s ?? "small";
    string ct = "image/jpeg";
    if (uri != null)
    {
        string fn = db.GetFilePath(uri, sz) + ".jpg";
        Console.WriteLine($"{uri} fn={fn}");
        return new MimeResult(fn, ct);
    }
    else return new MimeResult("filenotfound.jpg", ct);
});
app.MapGet("/video", (Factograph.Data.IFDataService db, HttpRequest request) =>
{
    string? uri = request.Query["uri"];
    string ct = "video/mp4";
    if (uri != null)
    {
        string fn = db.GetFilePath(uri, "medium") + ".mp4";
        Console.WriteLine($"Video == {uri} fn={fn}");
        return new MimeResult(fn, ct);
    }
    else return new MimeResult("filenotfound.jpg", ct);
});

app.Run();

class Util
{
    public static XElement RecToXml(Rec rec)
    {
        int lastslash = rec.Tp.LastIndexOf('/');
        return new XElement("record", new XAttribute("tp", rec.Tp.Substring(lastslash + 1)), new XAttribute("id", rec.Id), rec.Props
            .Select(p =>
            {
                string pred = p.Pred; int last = pred.LastIndexOf('/'); string pr = pred.Substring(last + 1);
                if (p is Str)
                {
                    Str s = (Str) p;
                    if (!string.IsNullOrEmpty(s.Value)) return new XElement("string", new XAttribute("prop", pr), s.Value);
                }
                else if (p is Tex)
                {
                    Tex t = (Tex) p;
                    if (t.Values.Length > 0) return new XElement("text", new XAttribute("prop", pr), t.Values
                        .Select(v => new XElement("v", new XAttribute("lang", v.Lang), v.Text)));                        
                }
                else if (p is Dir)
                {
                    Dir d = (Dir) p;
                    if (d.Resources.Length > 0) return new XElement("direct", new XAttribute("prop", pr), d.Resources
                        .Select(r => { if (r == null) return null; return RecToXml(r); }));
                }
                else if (p is Inv)
                {
                    Inv inv = (Inv) p;
                    if (inv.Sources.Length > 0) return new XElement("inverse", new XAttribute("prop", pr), inv.Sources
                        .Select(s => { if (s == null) return null; return RecToXml(s); }));
                }
                return null;
            }));
    }
}
public class MimeResult : IResult
{
    //private readonly string _fn, _ct;
    private string _fn, _ct;

    public MimeResult(string fn, string ct)
    {
        _fn = fn;
        _ct = ct;
    }

    public Task ExecuteAsync(HttpContext httpContext)
    {
        //string filename = "wwwroot/soldat.jpg";
        httpContext.Response.ContentType = _ct;

        //byte[] bytes = File.ReadAllBytes(filename);
        //httpContext.Response.ContentLength = bytes.LongLength;
        Console.WriteLine("file " + _fn);
        if (File.Exists(_fn))
        {
            return httpContext.Response.SendFileAsync(_fn);
        }
        else
        {
            return httpContext.Response.SendFileAsync("wwwroot/error.jpg");
        }
    }
}
// Exposes the minimal API entry point to integration tests.
public partial class Program { }
