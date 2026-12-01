using Factograph.Data.Adapters;
using Factograph.Data;
//using RDFEngine;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Factograph.Data
{
    public class FDataService : IFDataService
    {
        public FDataService() : this("wwwroot/", "wwwroot/ontology.xml", "wwwroot/dictionary.zip") { }

        /// <summary>
        /// Главный класс всего пакета. Описывает источник данных, загрузку данных, доступ к данным и некоторые манипуляции с данными.
        /// Кроме того, он содержит ссылку на онтологию загружаемую в XML-формате, а также некоторые методы получения информации из онтологии
        /// Конструктур задает path директории, в которой находятся: конфигуратор config.xml, и лог-файл редактирования данных logfile_put.txt
        /// Там же будут разворачиваться некоторые другие (временные) файлы.  Параметры конструктуора также задают файл онтологии и файл словаря (может не быть)
        /// </summary>
        public FDataService(string path, string ontology_filepath, string? dictionary)
        {
            this.path = path;
            this.dictionary = dictionary;
            Console.WriteLine("mag: FDataService Constructing " + DateTime.Now);
            //path = "wwwroot/";
            Init(path);
            string ontology_path = ontology_filepath; //path + "Ontology_iis-v14.xml";
            ontology = new RXOntology(ontology_path);
            if (adapter is UpiAdapter)
            {
                _tbuilder = new TRecordBuilder((UpiAdapter)this.adapter, ontology);
            }
        }

        public CassInfo[] Cassettes { get { return cassettes; } }
        private CassInfo[] cassettes = new CassInfo[0];
        private FogInfo[] fogs = new FogInfo[0];
        private DAdapter? adapter = null;

        private string path;
        private string? dictionary;
        private XElement? _xconfig = null;
        private XElement? XConfig { get { return _xconfig; } }

        public IOntology ontology { get; set; }

        CassInfo[] IFDataService.Cassettes => Cassettes;

        private TRecordBuilder? _tbuilder = null;
        public TRecordBuilder? TBuilder { get { return _tbuilder; } }

        private object? p_structure = null; 
        public object? precalculated { get { return p_structure; } set { p_structure = value; } }

        private bool directreload = false;
        //private bool initiated = false;
        private bool nodatabase = false;
        public string look = "";
        public void Init(string pth)
        {
            System.Diagnostics.Stopwatch sw = new System.Diagnostics.Stopwatch();
            sw.Restart();
            path = pth;
            Init();
            //initiated = true;
            sw.Stop();
            look = "Init duration=" + sw.ElapsedMilliseconds;
        }
        private string configfilename = "config.xml";
        private Dictionary<string, string> toNormalForm = new Dictionary<string, string>();
        private bool bigdictionary = false; // Чтобы оптимизировать словарь, когда он становится большим 
        private HashSet<string> usedwords = new HashSet<string>(); // использованные слова
        public void Init()
        {
            recoveredPendingFog = false;
            uncleanAudit = false;
            operationJournal = new OperationAuditJournal(path);
            observedFogGeneration = ReadFogGeneration();
            // Создание словаря если есть файл zaliznyak_shortform.zip
            //if (File.Exists(path + "zaliznyak_shortform.zip"))
            if (dictionary != null && File.Exists(dictionary))
            {
                string shortname = dictionary.Split('/', '\\').Last();
                bool zipped = dictionary.EndsWith(".zip") ? true : false;
                if (zipped)
                {
                    if (File.Exists(path + "zaliznyak_shortform.txt")) { File.Delete(path + "zaliznyak_shortform.txt"); }

                    System.IO.Compression.ZipFile.ExtractToDirectory(dictionary, path);
                    shortname = shortname.Substring(0, shortname.Length - 4) + ".txt";
                }
                var reader = new StreamReader(path + shortname);
                toNormalForm = new Dictionary<string, string>();
                string? line = null;
                string? normal = null;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.ToUpper();
                    string[] parts = line.Split(' ');
                    normal = parts[0];
                    foreach (string ww in parts)
                    {
                        if (!toNormalForm.ContainsKey(ww)) toNormalForm.Add(ww, normal);
                    }
                }
                reader.Close();
                File.Delete(path + "zaliznyak_shortform.txt");
            }

            XElement xconfig = XElement.Load(path + configfilename);
            _xconfig = xconfig;
            // Кассеты перечислены через элементы LoadCassette. Имена кассет в файловой системе должны сравниваться по lower case
            cassettes = xconfig.Elements("LoadCassette")
                .Select(lc =>
                {
                    string cassPath = lc.Value;
                    XAttribute? write_att = lc.Attribute("write");
                    string name = cassPath.Split('/', '\\').Last();
                    return new CassInfo()
                    {
                        name = name,
                        path = cassPath,
                        writable = (write_att != null && (write_att.Value == "yes" || write_att.Value == "true"))
                    };
                })
                .ToArray();

            // PrepareFogs(xconfig); -- перенесен в Load

            // Подключение к базе данных, если задано
            string? connectionstring = xconfig.Element("database")?.Attribute("connectionstring")?.Value;
            if (connectionstring != null)
            {
                string pre = connectionstring.Substring(0, connectionstring.IndexOf(':'));
                Func<string, string>? NormalizeWord = null;
                if (toNormalForm != null)
                {
                    NormalizeWord = (w) =>
                    {
                        string wrd = w;
                        if (toNormalForm.TryGetValue(w, out wrd)) return wrd;
                        return w;
                    };
                }
                if (pre == "xml")
                {
                    adapter = new XmlDbAdapter(NormalizeWord);
                }
                else if (pre == "om")
                {
                    //adapter = new OmAdapter();
                }
                else if (pre == "upi")
                {
                    adapter = new UpiAdapter(NormalizeWord);
                }
                else if (pre == "rr")
                {
                    adapter = new RRAdapter(NormalizeWord);//new RRecordAdapter(NormalizeWord);
                }
                else if (pre == "rmem")
                {
                    adapter = new RMemAdapter(NormalizeWord);//new RRecordAdapter(NormalizeWord);
                }

                if (adapter == null) return;

                adapter.Init(connectionstring);
                if (XConfig != null) PrepareFogs(XConfig);

                // Reconcile all durable audit prepares under the same writer
                // lease used by normal mutations. An orphaned prepare can exist
                // even if the process died before creating the pending marker.
                using (var recoveryLease = AcquireFogWriteLease())
                {
                    bool pending = File.Exists(PendingFogCommitPath);
                    var reconciled = OperationJournal.Reconcile();
                    if (pending || reconciled.Changed)
                    {
                        // Fog is authoritative; only the public adapter contract
                        // is used to rebuild derived indexes.
                        Load();
                        PublishFogGeneration();
                        if (pending) File.Delete(PendingFogCommitPath);
                        observedFogGeneration = ReadFogGeneration();
                        directreload = false;
                        nodatabase = false;
                        recoveredPendingFog = true;
                    }
                }

                if (adapter.nodatabase) nodatabase = true;
                else nodatabase = false;

                if (recoveredPendingFog)
                {
                    // The adapter was already rebuilt from Fog above.
                }
                else if (pre == "trs" && (directreload || nodatabase)) Load();
                else if (pre == "xml") Load();
                else if (pre == "om" && (directreload || nodatabase)) Load();
                else if (pre == "uni") Load(); // Всегда загружать!
                else if (pre == "upi")
                {
                    if (true || directreload || nodatabase) //Load
                    {
                        Load();
                        // Надо сохранить точку записи, это делается в конце загрузки.
                        // Метод adapter.FinishFillDb(null);
                    }
                    else // Connect and restore
                    {
                        ((UpiAdapter)adapter).RestoreDynamic();
                    }
                }
                else if (pre == "rr")
                {
                    if (directreload || nodatabase) //Load
                    {
                        Load();
                        // Надо сохранить точку записи, это делается в конце загрузки.
                        // Метод adapter.FinishFillDb(null);
                    }
                    else // Connect and restore
                    {
                        ((RRAdapter)adapter).RestoreDynamic(); //((RRecordAdapter)adapter).RestoreDynamic();
                    }
                }
                else if (pre == "rmem") Load(); // Всегда загружать!

                // Логфайл элементов Put()
                //putlogfilename = connectionstring.Substring(connectionstring.IndexOf(':') + 1) + "logfile_put.txt";
                putlogfilename = path + "logfile_put.txt";
            }

            //var look = adapter.GetRecord("famwf1233_1021", true);
        }

        private void PrepareFogs(XElement xconfig)
        {
            // Формирую список фог-документов
            List<FogInfo> fogs_list = new List<FogInfo>();
            // Прямое попадание в список фогов из строчек конфигуратора
            foreach (var lf in xconfig.Elements("LoadFog"))
            {
                string fogname = lf.Value;
                int lastpoint = fogname.LastIndexOf('.');
                if (lastpoint == -1) throw new Exception("Err in fog file name construction");
                string ext = fogname.Substring(lastpoint).ToLower();
                bool writable = (lf.Attribute("writable")?.Value == "true" || lf.Attribute("write")?.Value == "yes") ?
                    true : false;
                var atts = ReadFogAttributes(fogname);
                fogs_list.Add(new FogInfo()
                {
                    vid = ext,
                    pth = fogname,
                    writable = writable && atts.prefix != null && atts.counter != null,
                    owner = atts.owner,
                    prefix = atts.prefix ?? "",
                    counter = atts.counter == null ? -1 : Int32.Parse(atts.counter)
                });

            }
            // Сбор фогов из кассет
            for (int i = 0; i < cassettes.Length; i++)
            {
                // В каждой кассете есть фог-элемент meta/имякассеты_current.fog, в нем есть владелец и может быть запрет на запись в виде
                // отсутствия атрибутов prefix или counter. Также там есть uri кассеты, надо проверить.
                CassInfo cass = cassettes[i];
                string pth = cass.path + "/meta/" + cass.name + "_current.fog";
                var atts = ReadFogAttributes(pth);
                // запишем владельца, уточним признак записи
                cass.owner = atts.owner;
                if (atts.prefix == null || atts.counter == null) cass.writable = false;
                fogs_list.Add(new FogInfo()
                {
                    //cassette = cass,
                    pth = pth,
                    fogx = null,
                    owner = atts.owner,
                    writable = cass.writable // true //cass.writable, -- надо опереться на кассету (???)
                    //prefix = atts.prefix,
                    //counter = atts.counter
                });
                // А еще в кассете могут быть другие фог-документы. Они размещаются в originals
                IEnumerable<FileInfo> fgs = (new DirectoryInfo(cass.path + "/originals"))
                    .GetDirectories("????").SelectMany(di => di.GetFiles("*.fog"));
                // Быстро проглядим документы и поместим информацию в список фогов
                foreach (FileInfo fi in fgs)
                {
                    var attts = ReadFogAttributes(fi.FullName);

                    // запишем владельца, уточним признак записи
                    //cass.owner = attts.owner;
                    fogs_list.Add(new FogInfo()
                    {
                        //cassette = cass,
                        pth = fi.FullName,
                        fogx = null,
                        owner = attts.owner,
                        //writable = cass.writable,
                        //prefix = attts.prefix,
                        //counter = attts.counter
                        writable = cass.writable && attts.prefix != null && attts.counter != null
                    }); ;
                }

            }
            // На выходе я определил, что будет массив
            fogs = fogs_list.ToArray();
            fogs_list = null;
        }

        public void Load()
        {
            adapter.StartFillDb(null);
            adapter.FillDb(fogs, null);
            adapter.FinishFillDb(null);
        }
        public void Reload()
        {
            Close();
            Init();
            Load();
        }
        private string putlogfilename = null;
        private bool recoveredPendingFog;
        private bool uncleanAudit;
        private OperationAuditJournal? operationJournal;
        private OperationAuditJournal OperationJournal =>
            operationJournal ??= new OperationAuditJournal(path);
        // Only callable by the test harness. Production runs with no checkpoint.
        internal Action<string>? CommitCheckpointForTests { get; set; }
        private void CommitCheckpoint(string stage) =>
            CommitCheckpointForTests?.Invoke(stage);
        private string PendingFogCommitPath => Path.Combine(path, ".fog-index-pending");
        private string FogWriterLockPath => Path.Combine(path, ".fog-writer.lock");
        private string FogGenerationPath => Path.Combine(path, ".fog-commit-generation");
        private string observedFogGeneration = "";

        private string ReadFogGeneration() =>
            File.Exists(FogGenerationPath) ? File.ReadAllText(FogGenerationPath) : "";

        private void PublishFogGeneration()
        {
            string temporary = FogGenerationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, 1024, leaveOpen: true))
                {
                    writer.Write(Guid.NewGuid().ToString("N"));
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                if (File.Exists(FogGenerationPath))
                    File.Replace(temporary, FogGenerationPath, null);
                else
                    File.Move(temporary, FogGenerationPath);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private void CheckWriterGeneration()
        {
            if (ReadFogGeneration() != observedFogGeneration)
                throw new InvalidOperationException(
                    "Factoria Fog state changed in another service instance. " +
                    "Close and reopen this service before writing.");
        }

        private FileStream AcquireFogWriteLease() =>
            new FileStream(FogWriterLockPath,
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        // Shared readers exclude an active Factoria writer. Enumerables must
        // be materialized before releasing this lease.
        private FileStream AcquireFogReadLease() =>
            new FileStream(FogWriterLockPath,
                FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);

        private void EnsurePendingFogRecovered()
        {
            if (!File.Exists(PendingFogCommitPath) && !uncleanAudit) return;

            // The caller holds the exclusive writer lease. Resolve the audit
            // first so a published Fog operation cannot disappear from history.
            OperationJournal.Reconcile();
            Load();
            PublishFogGeneration();
            if (File.Exists(PendingFogCommitPath)) File.Delete(PendingFogCommitPath);
            observedFogGeneration = ReadFogGeneration();
            uncleanAudit = false;
            // A previous adapter update may have failed after Fog publication.
            foreach (FogInfo source in fogs)
                source.fogx = null;
        }

        private void BeginFogCommit(string operationId)
        {
            using var file = new FileStream(PendingFogCommitPath,
                FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] content = System.Text.Encoding.UTF8.GetBytes("factoria-audit-v1:" + operationId);
            file.Write(content);
            file.Flush(flushToDisk: true);
        }
        public void Close()
        {
            adapter.Close();
        }
        public void Dispose()
        {
            Close();
            Console.WriteLine("mag: FactofraphDataService Diposed " + DateTime.Now);
        }

        // ================= Заливка данными ==================
        /// <summary>
        ///  Новая версия заполнения базы данных. Сканируются XML-элементы потока, порожденного из потока фогов. 
        ///  При первом сканировании собирается словарь substitutes, задающие для некоторых идентификаторов то, 
        ///  во что они переводятся. Перевод в null обозначает уничтожение delete. Потом словарь замыкается, т.е. 
        ///  доводится до последних переопределений. В этом же проходе вычисляется множество идентификаторов -
        ///  кандидатов  на множественные определения. Это делается с использованием вспомогательного битового 
        ///  массива и псеводслучайного отображения иденификаторов на эту шкалу битов. Единичка будет означать, что
        ///  идентификаторы, попадающие в эту позицию, могут иметь множественное определение. 
        /// </summary>
        /// <param name="fogflow">Поток fog-файлов</param>
        /// <param name="turlog">лог для сообщений</param>
        public void FillDb(IEnumerable<FogInfo> fogflow, Action<string> turlog)
        {
            // Коррекция идентификаторов
            Func<string, string> ConvertId0 = (string id) => { if (id.Contains('|')) return id.Replace("|", ""); else return id; };

            // Коррекция элемента до канонического состояния (старый вариант)
            Func<XElement, XElement> ConvertXElement0 = xel =>
            {
                if (xel.Name == "delete" || xel.Name == ONames.fogi + "delete") return new XElement(ONames.fogi + "delete",
                    xel.Attribute("id") != null ?
                        new XAttribute(ONames.rdfabout, ConvertId0(xel.Attribute("id").Value)) :
                        new XAttribute(xel.Attribute(ONames.rdfabout)),
                    xel.Attribute("mT") == null ? null : new XAttribute(xel.Attribute("mT")));
                else if (xel.Name == "substitute" || xel.Name == ONames.fogi + "substitute") return new XElement(ONames.fogi + "substitute",
                    new XAttribute("old-id", ConvertId0(xel.Attribute("old-id").Value)),
                    new XAttribute("new-id", ConvertId0(xel.Attribute("new-id").Value)));
                else
                {
                    string id = ConvertId0(xel.Attribute(ONames.rdfabout).Value);
                    XAttribute mt_att = xel.Attribute("mT");
                    XElement iisstore = xel.Element("iisstore");
                    if (iisstore != null)
                    {
                        var att_uri = iisstore.Attribute("uri");
                        var att_contenttype = iisstore.Attribute("contenttype");
                        string docmetainfo = iisstore.Attributes()
                            .Where(at => at.Name != "uri" && at.Name != "contenttype")
                            .Select(at => at.Name + ":" + at.Value.Replace(';', '|') + ";")
                            .Aggregate((sum, s) => sum + s);
                        iisstore.Remove();
                        if (att_uri != null) xel.Add(new XElement("uri", att_uri.Value));
                        if (att_contenttype != null) xel.Add(new XElement("contenttype", att_contenttype.Value));
                        if (docmetainfo != "") xel.Add(new XElement("docmetainfo", docmetainfo));
                    }
                    XElement xel1 = new XElement(XName.Get(xel.Name.LocalName, ONames.fog),
                        new XAttribute(ONames.rdfabout, ConvertId0(xel.Attribute(ONames.rdfabout).Value)),
                        mt_att == null ? null : new XAttribute("mT", mt_att.Value),
                        xel.Elements()
                        .Where(sub => sub.Name.LocalName != "iisstore")
                        .Select(sub => new XElement(XName.Get(sub.Name.LocalName, ONames.fog),
                            sub.Value,
                            sub.Attributes()
                            .Select(att => att.Name == ONames.rdfresource ?
                                new XAttribute(ONames.rdfresource, ConvertId0(att.Value)) :
                                new XAttribute(att)))));
                    return xel1;
                }
                //return null;
            };

            string noid = "no ident";

            // Коррекция идентификаторов (новый вариант)
            Func<string?, string> ConvertId = (string? id) => 
            {
                if (id == null) return noid;
                if (id.Contains('|')) return id.Replace("|", ""); else return id; 
            };

            // Коррекция элемента до канонического состояния (новый вариант)
            Func<XElement, XElement> ConvertXElement = xel =>
            {
                string id = ConvertId(xel.Attribute(ONames.rdfabout)?.Value);
                var mtatt = xel.Attribute("mT");
                if (xel.Name == "delete" || xel.Name == ONames.fogi + "delete")
                {
                    if (id == noid) id = ConvertId(xel.Attribute("id")?.Value);
                    return new XElement(ONames.fogi + "delete",
                        new XAttribute(ONames.rdfabout, id),
                        mtatt == null ? null : new XAttribute(mtatt));
                }
                else if (xel.Name == "substitute" || xel.Name == ONames.fogi + "substitute")
                {
                    return new XElement(ONames.fogi + "substitute",
                        new XAttribute("old-id", ConvertId(xel.Attribute("old-id")?.Value)),
                        new XAttribute("new-id", ConvertId(xel.Attribute("new-id")?.Value)),
                        mtatt == null ? null : new XAttribute(mtatt));
                }
                else
                {
                    // Формируем результирующий элемент
                    XElement xel1 = new XElement(XName.Get(xel.Name.LocalName, ONames.fog),
                        new XAttribute(ONames.rdfabout, id),
                        mtatt == null ? null : new XAttribute("mT", mtatt.Value),
                        xel.Elements().Select(sub =>
                        {
                            XName pred = sub.Name;
                            // Есть два варианта, которые обрабатываются по-разному: iisstore, обычный
                            if (pred == "iisstore")
                            {
                                // Вернем только uri
                                var att_uri = sub.Attribute("uri");
                                return att_uri == null ? null : new XElement(XName.Get("uri", ONames.fog), att_uri.Value);
                            }
                            else
                            {
                                // Есть два варианта: поле и ссылка
                                var resource_att = sub.Attribute(ONames.rdfresource);
                                var lang_att = sub.Attribute(ONames.xmllang);
                                // Специфически копируем
                                return new XElement(XName.Get(pred.LocalName, ONames.fog),
                                    resource_att == null ? 
                                        new XElement(XName.Get(pred.LocalName, ONames.fog), 
                                            lang_att == null ? null : new XAttribute(ONames.xmllang, lang_att),
                                            new XText(sub.Value))
                                                        :
                                        new XElement(XName.Get(pred.LocalName, ONames.fog),
                                            new XAttribute(ONames.rdfresource, ConvertId(resource_att.Value))
                                        ));
                            }


                        }));
                    return xel1;
                }
                //return null;
            };

            // Опеределим поток элементов при сканировании фог-файлов
            var fogelementsflow = fogflow
                    .Where(fi => fi.vid == ".fog")
                    .SelectMany(fi =>
                    {
                        XElement xfog = XElement.Load(fi.pth);
                        return xfog.Elements().Select(x => ConvertXElement(x)); ;
                    });


            Dictionary<string, string> substitutes = new Dictionary<string, string>();

            // Готовим битовый массив для отметки того, что хеш id уже "попадал" в этот бит
            int rang = 24; // пока предполагается, что число записей (много) меньше 16 млн.
            int mask = ~((-1) << rang);
            int ba_volume = mask + 1;
            System.Collections.BitArray bitArr = new System.Collections.BitArray(ba_volume);
            // Хеш-функция будет ограничена rang разрядами, массив и функция нужны только временно
            Func<string, int> Hash = s => s.GetHashCode() & mask;

            // Множество кандидатов на многократное определение
            HashSet<string> candidates = new HashSet<string>();

            // Первый проход сканирования. Строим таблицу substitutes строка-строка с соответствием идентификатору
            // идентификатора оригинала или null. Строим 
            foreach (XElement record in fogelementsflow)
            {
                // Обработаем delete и replace
                if (record.Name == ONames.fogi + "delete")
                {
                    string idd = record.Attribute(ONames.rdfabout)?.Value;
                    if (idd == null) idd = record.Attribute("id").Value;
                    if (substitutes.ContainsKey(idd))
                    {
                        substitutes.Remove(idd);
                    }
                    substitutes.Add(idd, null);
                    continue;
                }
                else if (record.Name == ONames.fogi + "substitute")
                {
                    string idold = record.Attribute("old-id").Value;
                    string idnew = record.Attribute("new-id").Value;
                    // может old-id уже уничтожен, огда ничего не менять
                    if (substitutes.TryGetValue(idold, out string value))
                    {
                        if (value == null) continue;
                        substitutes.Remove(idold);
                    }
                    // иначе заменить в любом случае
                    substitutes.Add(idold, idnew);
                    continue;
                }
                else
                {
                    string id = record.Attribute(ONames.rdfabout)?.Value;
                    if (id == null) throw new Exception("29283");
                    int code = Hash(id);
                    if (bitArr[code])
                    {
                        // Это означает, что кандидат id выявлен
                        candidates.Add(id);
                    }
                    else
                    {
                        bitArr.Set(code, true);
                    }
                }
            }

            // Функция, добирающаяся до последнего определения или это и есть последнее
            Func<string, string> original = null;
            original = id =>
            {
                if (substitutes.TryGetValue(id, out string idd))
                {
                    if (idd == null) return id;
                    return original(idd);
                }
                return id;
            };

            // Обработаем словарь, формируя новый 
            Dictionary<string, string> orig_ids = new Dictionary<string, string>();
            foreach (var pair in substitutes)
            {
                string key = pair.Key;
                string value = pair.Value;
                if (value != null) value = original(value);
                orig_ids.Add(key, value);
            }

            // Словарь, фиксирующий максимальную дату для заданного идентификатора, первая запись не учитывается
            Dictionary<string, DateTime> lastDefs = new Dictionary<string, DateTime>();
            foreach (XElement record in fogelementsflow)
            {

                // Обработаем delete и replace
                if (record.Name == ONames.fogi + "delete")
                {
                }
                else if (record.Name == ONames.fogi + "substitute")
                {
                }
                else
                {
                    string id = record.Attribute(ONames.rdfabout).Value;
                    if (candidates.Contains(id))
                    {
                        XAttribute mt_att = record.Attribute("mT");
                        DateTime mt = mt_att == null ? DateTime.MinValue : DateTime.Parse(mt_att.Value);
                        if (lastDefs.TryGetValue(id, out DateTime dt))
                        {
                            if (mt > dt)
                            {
                                lastDefs.Remove(id);
                                lastDefs.Add(id, mt);
                            }
                        }
                        else
                        {
                            lastDefs.Add(id, mt);
                        }
                    }
                }
            }

            // Будем формировать единый поток x-ЗАПИСЕЙ
            IEnumerable<XElement> xflow = Enumerable.Repeat<XElement>(new XElement("{http://fogid.net/o/}collection",
                new XAttribute(ONames.rdfabout, "cassetterootcollection"), new XElement("{http://fogid.net/o/}name", "кассеты")), 1)
                .Concat(
                    fogelementsflow
                    .Where(rec => rec.Name != ONames.fogi + "delete" && rec.Name != ONames.fogi + "substitute")
                    .Where(rec =>
                    {
                        // Пропустить надо а) записи, идентификаторы которых являются ключами в
                        // orig_ids; б) записи, не являющиеся кандидатами на дублирование
                        // в) Записи, являюшиеся кандидатами, но не попавшие в lastDefs
                        // г) попавшие в lastDefs такие, что отметка времени mt >= dt
                        // (наверное достаточно ==). В этом последнем случае надо изменить вход
                        // с id
                        string id = rec.Attribute(ONames.rdfabout).Value;
                        if (orig_ids.ContainsKey(id)) return false;
                        if (candidates.Contains(id))
                        {
                            XAttribute mt_att = rec.Attribute("mT");
                            DateTime mt = mt_att == null ? DateTime.MinValue : DateTime.Parse(mt_att.Value);
                            if (lastDefs.TryGetValue(id, out DateTime dt))
                            {
                                if (mt >= dt)
                                {
                                    lastDefs.Remove(id);
                                    lastDefs.Add(id, DateTime.MaxValue);
                                    return true;
                                }
                                else return false;
                            }
                            else return true;
                        }
                        else return true;
                    })
                );


            XElement[] els = xflow.ToArray();
            adapter.LoadXFlow(els, orig_ids);
            Console.WriteLine("LoadXFlow: " + els.Count());
            //LoadXFlow(xflow, orig_ids);

        }



        // ============= Доступ к документным файлам по uri и параметрам ===============
        public string? CassDirPath(string uri)
        {
            if (!uri.StartsWith("iiss://")) throw new Exception("Err: 22233");
            int pos = uri.IndexOf('@', 7);
            if (pos < 8) throw new Exception("Err: 22234");
            var s1 = uri.Substring(7, pos - 7).ToLower();
            var sear = cassettes.FirstOrDefault(c => c.name?.ToLower() == s1);
            return sear?.path;
        }
        public string GetFilePath(string u, string s)
        {
            if (u == null) return null;
            u = System.Web.HttpUtility.UrlDecode(u);
            var cass_dir = CassDirPath(u);
            if (cass_dir == null) return null;
            string last10 = u.Substring(u.Length - 10);
            string subpath;
            string method = s;
            if (method == null) subpath = "/originals";
            else if (method == "small") subpath = "/documents/small";
            else if (method == "medium") subpath = "/documents/medium";
            else subpath = "/documents/normal"; // (method == "n")
            string path = cass_dir + subpath + last10;
            return path;
        }
        public string? GetOriginalPath(string u)
        {
            if (u == null) return null;
            u = System.Web.HttpUtility.UrlDecode(u);
            var cass_dir = CassDirPath(u);
            if (cass_dir == null) return null;
            string last10 = u.Substring(u.Length - 10);
            string dnom = last10.Substring(0, 6);
            string fnom = last10.Substring(6);
            string subpath = "/originals" + dnom;
            string path = cass_dir + subpath;

            var dinfo = new System.IO.DirectoryInfo(cass_dir + subpath);
            var qu = dinfo.GetFiles(fnom + ".*");
            if (qu.Length == 0) return null;

            return qu[0].FullName;
        }
        public string GetFileExt(string uri)
        {
            string? filepath = GetOriginalPath(uri);
            if (filepath == null) return "";
            int pos = filepath.LastIndexOf('.');
            if (pos < filepath.Length - 9) return ""; // extention меньше 8 символов
            return filepath.Substring(pos).ToLower();
        }


        // Доступ ка базе данных
        public IEnumerable<XElement> SearchByName(string ss)
        {
            using var lease = AcquireFogReadLease();
            CheckWriterGeneration();
            return adapter.SearchByName(ss).ToArray();
        }
        public IEnumerable<XElement> SearchByWords(string ss)
        {
            using var lease = AcquireFogReadLease();
            CheckWriterGeneration();
            return adapter.SearchByWords(ss).ToArray();
        }
        
        public int gibibCount = 0;
        public int gibibCommon = 0;
        public string GetLook() { return gibibCount.ToString() + " " + gibibCommon; }

        public XElement GetItemByIdBasic(string id, bool addinverse)
        {
            using var lease = AcquireFogReadLease();
            CheckWriterGeneration();
            var val = adapter.GetItemByIdBasic(id, addinverse);
            gibibCount++;
            if (val != null) gibibCommon += val.Elements().Count();
            return val;
        }

        /// <summary>
        /// Делает портрет айтема, годный для простого преобразования в html-страницу или ее часть.
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public XElement GetBasicPortrait(string id)
        {
            XElement tree = GetItemByIdBasic(id, true);
            return new XElement("record", new XAttribute(tree.Attribute("id")), new XAttribute(tree.Attribute("type")),
                tree.Elements().Where(el => el.Name == "field" || el.Name == "direct")
                .Select(el =>
                {
                    if (el.Name == "field") return new XElement(el);
                    string prop = el.Attribute("prop").Value;
                    string target = el.Element("record").Attribute("id").Value;
                    XElement tr = GetItemByIdBasic(target, false);
                    return new XElement("direct", new XAttribute("prop", prop),
                        new XElement("record",
                            new XAttribute(tr.Attribute("id")),
                            new XAttribute(tr.Attribute("type")),
                            tr.Elements()));
                }),
                null);
        }

        public XElement GetItemById(string id, XElement format)
        {
            using var lease = AcquireFogReadLease();
            CheckWriterGeneration();
            return adapter.GetItemById(id, format);
        }
        public IEnumerable<XElement> GetAll()
        {
            using var lease = AcquireFogReadLease();
            CheckWriterGeneration();
            return adapter.GetAll().ToArray();
        }
        public XElement UpdateItem(XElement item)
        {
            ArgumentNullException.ThrowIfNull(item);
            // Hold one exclusive lease from the initial read through publication.
            // Otherwise two updates could merge against the same stale record.
            using var writerLease = AcquireFogWriteLease();
            CheckWriterGeneration();
            EnsurePendingFogRecovered();
            var (key, requestHash) = GetIdempotency(item);
            if (key != null)
            {
                XElement? replay = OperationJournal.FindCommitted(key, requestHash!);
                if (replay != null) return replay;
            }
            return UpdateItemCore(item, key, requestHash);
        }

        private XElement UpdateItemCore(XElement item, string? key, string? requestHash)
        {
            string id = item.Attribute(ONames.rdfabout)?.Value;
            if (id == null)
            {  // точно не апдэйт
                return PutItemCore(item, key, requestHash);
            }
            else
            { // возможно update
                XElement old = adapter.GetItemByIdBasic(id, false);
                if (old == null) return PutItemCore(item, key, requestHash);
                // добавляем старые, которых нет. Особенность в том, что старые - в запросном формате, новые - в базовом. 
                IEnumerable<XElement> adding = old.Elements()
                    .Select(oe =>
                    {
                        string prop_value = oe.Attribute("prop").Value;
                        string lang = oe.Attribute("{http://www.w3.org/XML/1998/namespace}lang")?.Value;
                        bool similar = item.Elements().Where(el => el.Name.NamespaceName + el.Name.LocalName == prop_value).Any(el =>
                        {
                            string olang = el.Attribute("{http://www.w3.org/XML/1998/namespace}lang")?.Value;
                            return (lang == null && olang == null ? true : lang == olang);
                        });
                        if (similar) return (XElement)null; // Если найден похожий, то не нужен старый
                        else
                        {
                            int pos = prop_value.LastIndexOf('/');
                            XName xn = XName.Get(prop_value.Substring(pos + 1), prop_value.Substring(0, pos + 1));
                            if (oe.Name == "direct")
                            {
                                string? targetId = oe.Element("record")?.Attribute("id")?.Value;
                                return targetId == null ? null : new XElement(xn,
                                    new XAttribute(ONames.rdfresource, targetId));
                            }
                            if (oe.Name != "field") return null;
                            return new XElement(xn,
                                lang == null ? null : new XAttribute("{http://www.w3.org/XML/1998/namespace}lang", lang),
                                oe.Value); // Preserve existing literal field.
                        }
                    });
                XElement nitem = new XElement(item.Name, item.Attributes(), item.Elements(), adding);
                //// новые свойства. TODO: Языковые варианты опущены!
                //XElement nitem = new XElement(item);
                //string[] props = nitem.Elements().Select(el => el.Name.LocalName).ToArray();
                //nitem.Add(old.Elements()
                //.Select(el =>
                //{
                //    string prop = el.Attribute("prop").Value;
                //    int pos = prop.LastIndexOf('/');
                //    XName subel_name = XName.Get(prop.Substring(pos + 1), prop.Substring(0, pos + 1));
                //    if (props.Contains(prop.Substring(pos + 1))) return null;
                //    XElement subel = new XElement(subel_name);
                //    if (el.Name == "field") subel.Add(el.Value);
                //    else if (el.Name == "direct") subel.Add(new XAttribute(ONames.rdfresource, el.Element("record").Attribute("id").Value));
                //    return subel;
                //}));
                return PutItemCore(nitem, key, requestHash);
            }
        }
        public bool HasWritabeFogForUser(string? user)
        {
            if (user == null) return false;
            return fogs.Any(f => f.owner == user && f.writable);
        }
        /// <summary>
        /// Optional {urn:factoria:audit:v1}idempotencyKey attribute is a GUID
        /// (N format). Repeating exactly the same request returns the original
        /// committed result without writing a second Fog/audit operation.
        /// </summary>
        public XElement PutItem(XElement item)
        {
            ArgumentNullException.ThrowIfNull(item);
            using var writerLease = AcquireFogWriteLease();
            CheckWriterGeneration();
            EnsurePendingFogRecovered();
            var (key, requestHash) = GetIdempotency(item);
            if (key != null)
            {
                XElement? replay = OperationJournal.FindCommitted(key, requestHash!);
                if (replay != null) return replay;
            }
            return PutItemCore(item, key, requestHash);
        }

        private static (string? key, string? requestHash) GetIdempotency(XElement item)
        {
            string? key = item.Attribute(OperationAuditJournal.IdempotencyAttribute)?.Value;
            if (key is null) return (null, null);
            if (!Guid.TryParseExact(key, "N", out _))
                throw new ArgumentException("Factoria idempotencyKey must be a GUID in N format.");
            return (key, OperationAuditJournal.HashRequest(item));
        }

        private XElement PutItemCore(XElement item, string? key, string? requestHash)
        {
            // The key is a transport-level request identifier, not an RDF
            // field. Store it only in the durable operation journal.
            item.Attribute(OperationAuditJournal.IdempotencyAttribute)?.Remove();
            // RRAdapter cannot yet apply a multi-record substitute atomically.
            // Reject before modifying the in-memory Fog tree, writing the source
            // file or appending a log entry; otherwise source and index diverge.
            if (item.Name.LocalName == "substitute" && adapter is RRAdapter)
                return new XElement("error",
                    "RRAdapter cannot apply substitute incrementally. " +
                    "Commit the directive through a supported Fog writer and rebuild the index.");
            //XElement result = null;
            string? owner = item.Attribute("owner")?.Value;

            // Запись возможна только если есть код владельца
            if (owner == null) return new XElement("error", "no owner attribute");

            // Проверим и изменим отметку времени
            string mT = DateTime.Now.ToUniversalTime().ToString("u");
            XAttribute? mT_att = item.Attribute("mT");
            if (mT_att == null) item.Add(new XAttribute("mT", mT));
            else mT_att.Value = mT;


            // Ищем подходящий фог-документ
            FogInfo? fi = fogs.FirstOrDefault(f => f.owner == owner && f.writable);

            // Если нет подходящего - запись не производится
            if (fi == null) return new XElement("error", "no writable fog for request");

            // Repair any interrupted prior commit before copying cached Fog.
            EnsurePendingFogRecovered();

            // Если фог не загружен, то загрузить его
            if (fi.fogx == null) fi.fogx = XElement.Load(fi.pth);

            // Work on a detached copy. A failed disk write must never mutate
            // the cached Fog document or advance its in-memory ID counter.
            XElement pendingFog = new XElement(fi.fogx);

            // Изымаем из пришедшего элемента владельца и фиксируем его в фоге
            XAttribute? owner_att = item.Attribute("owner");
            if (owner_att != null) owner_att.Remove();

            // Формируемый элемент (new item)
            XElement nitem;

            // substitute обрабатываем отдельно
            if (item.Name.LocalName == "substitute")
            {
                nitem = item;
            }
            else
            {
                // читаем или формируем идентификатор
                string? id = item.Attribute("{http://www.w3.org/1999/02/22-rdf-syntax-ns#}about")?.Value;
                XElement? element = null; // запись с пришедшим идентификатором
                if (id == null)
                {
                    XAttribute? counter_att = pendingFog.Attribute("counter");
                    XAttribute? prefix_att = pendingFog.Attribute("prefix");
                    if (counter_att != null && prefix_att != null)
                    {
                        int counter = Int32.Parse(counter_att.Value);
                        id = prefix_att.Value + counter;
                        counter_att.Value = "" + (counter + 1);
                    }
                    else
                    {
                        Random rnd = new Random();
                        var r = rnd.Next();
                        byte[] bytes = new byte[4];
                        uint mask = 255;
                        for (int i = 0; i < 4; i++)
                        {
                            bytes[i] = (byte)(r & mask);
                            r >>= 8;
                        }
                        id = Convert.ToBase64String(bytes);
                    }
                    // внедряем
                    item.Add(new XAttribute("{http://www.w3.org/1999/02/22-rdf-syntax-ns#}about", id));
                }
                else
                {
                    element = pendingFog.Elements().FirstOrDefault(el =>
                        el.Attribute("{http://www.w3.org/1999/02/22-rdf-syntax-ns#}about")?.Value == id);
                }

                if (element != null)
                {
                    element.Remove();
                }

                // Очищаем запись от пустых полей
                nitem = new XElement(item.Name, item.Attribute(ONames.rdfabout), item.Attribute("mT"),
                    item.Elements().Select(xprop =>
                    {
                        XAttribute? aresource = xprop.Attribute(ONames.rdfresource);
                        if (aresource == null)
                        {   // DatatypeProperty
                            if (string.IsNullOrEmpty(xprop.Value)) return null; // Глевное убирание!!!
                            return new XElement(xprop);
                        }
                        else
                        {   // ObjectProperty
                            return new XElement(xprop); //TODO: Возможно, надо убрать ссылки типа ""
                        }
                    }),
                    null);

            }
            // Добавление nitem в фог-документ
            // Коррекция delete в старую сторону (rdf:about -> id) //TODO Надо будет убрать!!! 
            if (nitem.Name.LocalName == "delete")
            {
                XAttribute? att_id = nitem.Attribute("{http://www.w3.org/1999/02/22-rdf-syntax-ns#}about");
                if (att_id != null)
                {
                    XElement nitem1 = new XElement(nitem);
                    var attributes = nitem1.Attributes().ToArray();
                    nitem1.RemoveAttributes();
                    nitem1.Add(new XAttribute("id", att_id.Value));
                    nitem1.Add(attributes.Where(a => a.Name.LocalName != "about"));

                    pendingFog.Add(nitem1);
                }
                else pendingFog.Add(nitem);
            }
            else pendingFog.Add(nitem);

            // Legacy logfile_put.txt remains diagnostic only. Keep its open
            // preflight (existing callers rely on it) but never treat it as the
            // complete, authoritative history of published Fog operations.
            using Stream log = File.Open(putlogfilename, FileMode.Append, FileAccess.Write);
            string transactionId = Guid.NewGuid().ToString("N");
            // An audit marker in the Fog root disambiguates identical updates:
            // even a no-op write has a unique, checkable published identity.
            pendingFog.SetAttributeValue(
                XName.Get("lastOperation", OperationAuditJournal.LastOperationNamespace),
                transactionId);

            // Stage and sync the prospective Fog *before* writing the durable
            // prepare entry; only a prepared, checksummed operation may publish.
            string temporary = StageFog(pendingFog, fi.pth);
            try
            {
                var journal = OperationJournal;
                string beforeHash = OperationAuditJournal.Sha256OfFile(fi.pth);
                string afterHash = OperationAuditJournal.Sha256OfFile(temporary);
                uncleanAudit = true;
                var prepared = journal.Prepare(fi.pth, temporary, owner, beforeHash, afterHash,
                    nitem.ToString(SaveOptions.DisableFormatting), transactionId,
                    key, requestHash);
                CommitCheckpoint("after-audit-prepare");
                BeginFogCommit(transactionId);
                CommitCheckpoint("after-pending-marker");
                PublishStagedFog(temporary, fi.pth);
                CommitCheckpoint("after-fog");

                adapter.PutItem(nitem);
                fi.fogx = pendingFog;
                CommitCheckpoint("after-index");

                // This sync is the durable audit commit boundary. If it fails,
                // the pending marker remains and reopen reconciles from Fog.
                journal.Commit(prepared);
                CommitCheckpoint("after-audit-commit");

                // Only a compatibility/diagnostic log: failure to append must
                // not turn an already committed audit operation into a failure.
                try
                {
                    using var tw = new StreamWriter(log, System.Text.Encoding.UTF8,
                        bufferSize: 1024, leaveOpen: true);
                    tw.WriteLine(nitem.ToString());
                    tw.Flush();
                    log.Flush();
                    if (log is FileStream f) f.Flush(flushToDisk: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("Factoria diagnostic logfile_put.txt append failed: " + e.Message);
                }
                CommitCheckpoint("after-journal");

                PublishFogGeneration();
                CommitCheckpoint("after-generation");
                File.Delete(PendingFogCommitPath);
                observedFogGeneration = ReadFogGeneration();
                uncleanAudit = false;
                return new XElement(nitem);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private static string StageFog(XElement document, string destination)
        {
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    document.Save(stream);
                    stream.Flush(flushToDisk: true);
                }
                return temporary;
            }
            catch
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                throw;
            }
        }

        private static void PublishStagedFog(string temporary, string destination)
        {
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
        }

        private static (string owner, string prefix, string counter) ReadFogAttributes(string pth)
        {
            // Нужно для чтиния в кодировке windows-1251. Нужен также Nuget System.Text.Encoding.CodePages
            var v = System.Text.CodePagesEncodingProvider.Instance;
            System.Text.Encoding.RegisterProvider(v);

            string owner = null;
            string prefix = null;
            string counter = null;
            XmlReaderSettings settings = new XmlReaderSettings();
            using (XmlReader reader = XmlReader.Create(pth, settings))
            {
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element)
                    {
                        if (reader.Name != "rdf:RDF") throw new Exception($"Err: Name={reader.Name}");
                        owner = reader.GetAttribute("owner");
                        prefix = reader.GetAttribute("prefix");
                        counter = reader.GetAttribute("counter");
                        break;
                    }
                }
            }
            //Console.WriteLine($"ReadFogAttributes({pth}) : {owner} {prefix} {counter} ");
            return (owner, prefix, counter);
        }

        public DAdapter GetAdapter()
        {
            return adapter;
        }

        public IEnumerable<Tuple<string, int, object>> SearchWordsWCR(string line)
        {
            using var lease = AcquireFogReadLease();
            CheckWriterGeneration();
            return adapter.SearchWordsWCR(line).ToArray();
        }
    }
}
