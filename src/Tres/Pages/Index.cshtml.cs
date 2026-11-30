using Factograph.Data;
using Factograph.Data.r;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.Text;
using System.Xml.Linq;

namespace Tres.Pages;

public class IndexModel : PageModel
{
    private readonly ILogger<IndexModel> _logger;
    
    // Это база данных
    private readonly Factograph.Data.IFDataService db;
    public readonly string[] tips = ["http://fogid.net/o/person", "http://fogid.net/o/org-sys", "http://fogid.net/o/collection",
        "http://fogid.net/o/document"];
    private Dictionary<string, Rec>? shablons = null;
    
    
    // Параметры запроса Request
    public string? id { get; set; }
    public string? ss {  get; set; }
    public string? tp { get; set; }
    public string? idd { get; set; }


    public bool bywords = false;
    

    public IndexModel(ILogger<IndexModel> logger, Factograph.Data.IFDataService db )
    {
        _logger = logger;
        this.db = db;
        shablons = tips.Select(t => Rec.GetUniShablon(t, 2, null, db.ontology))
            .ToDictionary(rec => rec.Tp);
    }

    public XElement? selectsbor = null;
    public string? portrait = null;

    public void OnGet()
    {
        id = this.Request.Query["id"].FirstOrDefault();
        ss = this.Request.Query["ss"].FirstOrDefault();
        tp = this.Request.Query["tp"].FirstOrDefault();
        string? sbw = this.Request.Query["bw"].FirstOrDefault(); // признак bywords "словами"
        bywords = sbw != null ? true : false;
        idd = this.Request.Query["idd"].FirstOrDefault();

        // Далее, мы вычисляем части результирующей страницы или как XElement или как текст, каждая часть имеет свой идентификатор,
        // в конце будут вставлены в макет. Части:
        selectsbor = BuildSelectResults(db, ss, tp, bywords); // раздел выдачи результатов поиска
        portrait = BuildPortrait(db, id, shablons); // раздел портрета
    }

    private XElement BuildSelectResults(IFDataService db, string? ss, string? tp, bool bywords)
    {
        return !string.IsNullOrEmpty(ss) ? new XElement("div",
            db.SearchRRecords(ss, bywords).Select(rec =>
            {
                string typ = rec.Tp;
                if (!string.IsNullOrEmpty(tp) && tp != typ) { return null; }
                var date = rec.GetField("http://fogid.net/o/from-date");
                return new XElement("div",
                    new XElement("span", db.ontology.LabelOfOnto(tp)),
                    " ",
                    new XElement("a", new XAttribute("href", Url.Content("?id=" + rec.Id)), rec.GetName()),
                    (date != null && date.Length > 3 ? new XElement("span", " " + date.Substring(0, 4)) : null),
                    null);
            }),
            new XElement("div", "== поиск завершен ==")) : new XElement("div");
            //.ToString() : "";
    }
    private Dictionary<string, string> Doctipnames()
    {
        return new Tuple<string, string>[]
        {
        new Tuple<string, string>("http://fogid.net/o/photo-doc", "фото"),
        new Tuple<string, string>("http://fogid.net/o/video-doc", "видео"),
        new Tuple<string, string>("http://fogid.net/o/audio-doc", "аудио"),
        new Tuple<string, string>("http://fogid.net/o/document", "док."),
        new Tuple<string, string>("http://fogid.net/o/cassette", "касс."),
        new Tuple<string, string>("http://fogid.net/o/collection", "колл."),
        new Tuple<string, string>("http://fogid.net/o/person", "перс."),
        new Tuple<string, string>("http://fogid.net/o/org-sys", "орг."),
        new Tuple<string, string>("http://fogid.net/o/city", "гор."),
        }.ToDictionary(pa => pa.Item1, pa => pa.Item2);
    }
    private string BuildPortrait(Factograph.Data.IFDataService db, string id, Dictionary<string, Rec>? shablons)
    {
        // Формировани портрета
        StringBuilder portrait = new StringBuilder();
        if (id != null)
        {
            var rrec = db.GetRRecord(id, true);
            while (rrec != null) // Цикл вместо условия для выхода по break
            {
                string? subtype = shablons.Keys.FirstOrDefault(k => db.ontology.DescendantsAndSelf(k).Any(tt => tt == rrec.Tp));

                if (subtype == null) break;

                Factograph.Data.r.Rec? tree = Factograph.Data.r.Rec.Build(rrec, shablons[subtype], db.ontology,
                    idd => db.GetRRecord(idd, false));
                string tip = tree.Tp;

                // ======== источники: либо внешний источник (параметр idd), либо внешние коллекции 
                // Элемент коллекций
                var member_in_collections = tree.GetInverse("http://fogid.net/o/collection-item")
                    .Select(me =>
                    {
                        var coll = me.GetDirect("http://fogid.net/o/in-collection");
                        if (coll == null) return null;
                        string? name = coll.GetText("http://fogid.net/o/name");
                        string[] idna = new string[] { coll.Id ?? "", name ?? "noname" };
                        return idna;
                    })
                    .Where(x => x != null)
                    .Select(idna =>
                    {
                        string url = Url.Content($"?id={idna[0]}");
                        return $"<a href='{url}'>{idna[1]}</a>";
                    })
                    .Aggregate("", (sum, s) => sum + " " + s);
                string mics = ""; 
                if (!string.IsNullOrEmpty(member_in_collections)) mics = "............. источники: " + member_in_collections;

                // Выдадим поля: тип и идентификатор, главное поле - name, потом даты, описание
                portrait.Append($@"<div style='display:flex;justify-content:space-between;'>
<span style='background-color:lime;'>{db.ontology.LabelOfOnto(tree.Tp)} {tree.Id}</span>
<span>{mics}</span>
</div>");
                
                portrait.Append($@"<div style='margin:10px 0px 10px 0px;'><span style='font-size:large; font-weight:bold; '>{tree.GetText("http://fogid.net/o/name")}</span> {tree.GetDates()} {tree.GetText("http://fogid.net/o/description")}
</div>");

                // Теперь будут отличия для разных типов
                if (tip == "http://fogid.net/o/person")
                {
                    // Участия
                    var particip = tree.GetInverse("http://fogid.net/o/participant")
                        .Select(p =>
                        {
                            var dir = p.GetDirect("http://fogid.net/o/in-org");
                            if (dir == null) return "";
                            string? r = p.GetText("http://fogid.net/o/role");
                            string role = r == null ? "участник" : r;
                            string? orgname = dir.GetText("http://fogid.net/o/name");
                            string? orgcat = dir.GetText("http://fogid.net/o/org-category");
                            string? oc = dir.GetStr("http://fogid.net/o/org-classification");
                            string? oo = oc == null ? null : db.ontology.EnumValue("http://fogid.net/o/org-classificator", oc, "ru");
                            string orgvid = orgcat != null ? orgcat : (oo == null && oc != null ? oc : "орг.");
                            string? dtpart = p.GetDates();
                            string? dates = dtpart != null ? dtpart : dir.GetDates();
                            string url = Url.Content("?id=" + dir.Id);
                            return $"<div>{role} <span style='background-color:lime;'>{orgvid}</span> <a href='{url}'> {orgname} </a>  <span style='font-size:smaller;'>{dates ?? ""}</span></div>";
                        }).Aggregate("", (sum, s) => sum + " " + s);
                    portrait.Append($@"<div>{particip}</div>");
                    // Теперь отражения
                    var reflect = tree.GetInverse("http://fogid.net/o/reflected")
                        .Select(p =>
                        {
                            var dir = p.GetDirect("http://fogid.net/o/in-doc");
                            if (dir == null) return new string[] { "", "", "", "" };
                            string doctyp = dir.Tp;
                            string? docname = dir.GetText("http://fogid.net/o/name");
                            string? uri = dir.GetStr("http://fogid.net/o/uri");
                            string? dates = dir.GetDates();
                            return new string[] { doctyp, docname ?? "", uri ?? "", dates ?? "", dir.Id ?? "" };
                        })
                        .OrderBy(dud => dud[3])
                        .Select(dud =>
                        {
                            if (db.ontology.DescendantsAndSelf("http://fogid.net/o/document").Contains(dud[0]))
                            {
                                //string ttip = (Doctipnames())[dud[0]];
                                string name = dud[1];
                                if (string.IsNullOrEmpty(name)) name = "noname";
                                if (name.Length > 24) name = name.Substring(0, 24);
                                return Kvad(dud[0], dud[4], name, dud[2], dud[3]);
                            }
                            else return "";
                        })
                        .Aggregate("", (sum, s) => sum + " " + s);
                    portrait.Append($@"<div class='container'>{reflect}</div>");
                }
                else if (tip == "http://fogid.net/o/org-sys")
                {
                    // Есть обратные: члены и отражения
                    var particip = tree.GetInverse("http://fogid.net/o/in-org")
                        .Select(p =>
                        {
                            var dir = p.GetDirect("http://fogid.net/o/participant");
                            if (dir == null) return "";
                            string? r = p.GetText("http://fogid.net/o/role");
                            string role = r == null ? "участник" : r;
                            string? pname = dir.GetText("http://fogid.net/o/name");
                            string? dtpart = p.GetDates();
                            string? dates = dtpart != null ? dtpart : dir.GetDates();
                            string url = Url.Content("?id=" + dir.Id);
                            return $"<div><a href='{url}'> {pname} </a>  <span style='font-size:smaller;'>{dates ?? ""}</span></div>";
                        }).Aggregate("", (sum, s) => sum + " " + s);
                    portrait.Append($@"<div>{particip}</div>");
                    // Теперь отражения
                    var reflect = tree.GetInverse("http://fogid.net/o/reflected")
                        .Select(p =>
                        {
                            var dir = p.GetDirect("http://fogid.net/o/in-doc");
                            if (dir == null) return new string[] { "", "", "", "" };
                            string doctyp = dir.Tp;
                            string? docname = dir.GetText("http://fogid.net/o/name");
                            string? uri = dir.GetStr("http://fogid.net/o/uri");
                            string? dates = dir.GetDates();
                            return new string[] { doctyp, docname ?? "", uri ?? "", dates ?? "", dir.Id ?? "" };
                        })
                        .OrderBy(dud => dud[3])
                        .Select(dud =>
                        {
                            if (db.ontology.DescendantsAndSelf("http://fogid.net/o/document").Contains(dud[0]))
                            {
                                //string ttip = (Doctipnames())[dud[0]];
                                string name = dud[1];
                                if (string.IsNullOrEmpty(name)) name = "noname";
                                if (name.Length > 24) name = name.Substring(0, 24);
                                return Kvad(dud[0], dud[4], name, dud[2], dud[3]);
                            }
                            else return "";
                        })
                        .Aggregate("", (sum, s) => sum + " " + s);
                    portrait.Append($@"<div class='container'>{reflect}</div>");
                }
                else if (tip == "http://fogid.net/o/collection" || tip == "http://fogid.net/o/cassette")
                {
                    // Элементы этой коллекции
                    var elements_of_collection = tree.GetInverse("http://fogid.net/o/in-collection")
                        .Select(me =>
                        {
                            var ci = me.GetDirect("http://fogid.net/o/collection-item");
                            if (ci == null) return null;
                            string? name = ci.GetText("http://fogid.net/o/name");
                            string? uri = ci.GetStr("http://fogid.net/o/uri");
                            string? dates = ci.GetDates();
                            string url = "";
                            string fill = "auto";

                            string[] idtna = new string[] { ci.Id ?? "", ci.Tp, name ?? "noname", uri, dates ?? "" };
                            return idtna;
                        })
                        .Where(x => x != null)
                        .Select(idtna =>
                        {

                            return idtna == null ? "" :
                            Kvad(idtna[1], idtna[0], idtna[2], idtna[3], idtna[4]);
                        })
                        .Aggregate("", (sum, s) => sum + " " + s);
                    portrait.Append($"<div class='container'>{elements_of_collection}</div>");
                }
                else if (db.ontology.DescendantsAndSelf("http://fogid.net/o/document").Contains(tip))
                {
                    // Здесь будут учитываться поля и следующие обратные отношения: reflection, collection-member

                    //string tip = tree.Tp; // уже было
                    string? name = tree.GetText("http://fogid.net/o/name");
                    string? date = tree.GetStr("http://fogid.net/o/from-date");
                    string? uri = tree.GetStr("http://fogid.net/o/uri");
                    string url = (tip == "http://fogid.net/o/photo-doc" ?
                        @Url.Content($"~/docs/GetImage?uri={uri}&size=medium") :
                        (tip == "http://fogid.net/o/video-doc" ?
                            @Url.Content($"~/docs/GetVideo?uri={uri}") :
                            (tip == "http://fogid.net/o/audio-doc" ?
                                @Url.Content($"~/docs/GetAudio?uri={uri}") :
                                (tip == "http://fogid.net/o/document" ?
                                    @Url.Content($"~/docs/GetAudio?uri={uri}") :
                        $"Здесь должен быть контент документа {tree.Id} типа {tip}"))));
                    string docview = "<div>" + (tip == "http://fogid.net/o/photo-doc" ?
                        $"<img src='{url}'/>" :
                        (tip == "http://fogid.net/o/video-doc" ?
                            $"<video src='{url}' controls/>" :
                            (tip == "http://fogid.net/o/audio-doc" ?
                                $"<audio src='{url}' controls/>" :
                                (tip == "http://fogid.net/o/document" ?
                                    $"<a href='{url}'>читать документ</a>" :
                        $"Здесь должен быть контент документа {tree.Id} типа {tip}"))));
                    portrait.Append(docview);
                    portrait.Append($"<div><span style='font-size:small;'>{name}</span> {date}</div>");


                    // Отражения
                    var reflections = tree.GetInverse("http://fogid.net/o/in-doc")
                        .Select(x =>
                        {
                            var pers = x.GetDirect("http://fogid.net/o/reflected");
                            if (pers == null) return null;
                            string[] nada = new string[] { pers.Id, pers.GetText("http://fogid.net/o/name") ?? "noname" };
                            return nada;
                        })
                        .Where(na => na != null)
                        //.OrderBy(na => na[1] ?? "")
                        .Select(na =>
                        {
                            string url = Url.Content("?id=" + na[0]);
                            return $"<div><a href='{url}'>{na[1]}</a></div>";
                        })
                        .Aggregate("", (sum, te) => sum + te);

                    portrait.Append($"<div>{reflections}</div>");
                }
                break;
            }
        }
        return portrait.ToString();
    }
    private string Kvad(string ttip, string iid, string name, string uri, string dates)
    {
        string url = "";
        if (ttip == "http://fogid.net/o/collection" || ttip == "http://fogid.net/o/cassette") url = Url.Content("/img/collection_m.jpg");
        else if (ttip == "http://fogid.net/o/photo-doc") url = Url.Content($"~/docs/GetImage?uri={uri}");
        else if (ttip == "http://fogid.net/o/video-doc") url = Url.Content("/img/video_m.jpg");
        else if (ttip == "http://fogid.net/o/audio-doc") url = Url.Content("/img/audio_m.jpg");
        else if (ttip == "http://fogid.net/o/document") url = Url.Content("/img/document_m.jpg");
        var dic = Doctipnames();
        string tword = dic.ContainsKey(ttip) ? dic[ttip] : ttip;
        string urllink = Url.Content("?id=" + iid);
        return
    @$"<div style='background-color:#CCFFCC; width:200px;height:200px;margin:10px 10px 10px 10px;'>
<div class='square' style='background: url({url}) center no-repeat; background-size:{(ttip == "http://fogid.net/o/photo-doc" ? "contain" : "auto")};margin:15px 20px 0px 10px;'>
    <div style='background-color:white;width:50px;align-self:end;'>{tword}</div>
    <div style='height:84%;'></div>
    <div style='background-color:white;'>
      <a href='{urllink}'>{name}</a>  {dates}
    </div>
</div></div>";
    }


}
