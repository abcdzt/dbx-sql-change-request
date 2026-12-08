using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SqlChangeRequest.TraceTools;

/// <summary>
/// 本地源码索引：把 内部服务实现标识（如 IoDpPrcAcctDrawSvcApsImpl）定位到源码 path:line，
/// 并解析 flowtrans.xml 的流程节点。索引结果缓存在插件数据目录，避免每次都扫盘。
/// </summary>
public sealed class SourceIndex
{
    public sealed class Entry
    {
        public string Name = "";
        public string Kind = "";
        public string Path = "";
        public int Line;
    }

    public sealed class FlowFile
    {
        public string Path = "";
        public string Code = "";
        public string LongName = "";
        public List<string> Services = new();
        public long Size;
        public long Mtime;
    }

    static readonly string[] SkipDirs = { "target", "build", "node_modules", ".git", "dist", "out", ".idea", ".gradle", "classes", "obj", "bin" };
    static readonly Regex TypeRe = new(@"^\s*(?:@\w+\s*)?(?:public|protected|private|abstract|final|static|\s)*\b(class|interface|enum|record|@interface)\s+([A-Za-z_$][\w$]*)", RegexOptions.Compiled);
    const int JavaCap = 400_000;

    readonly string _cacheDir;
    readonly Action<string> _log;

    Dictionary<string, List<Entry>> _byName = new(StringComparer.Ordinal);
    Dictionary<string, List<Entry>> _byNameCi = new(StringComparer.OrdinalIgnoreCase);
    List<FlowFile> _flows = new();
    readonly Dictionary<string, string[]> _fileLines = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Roots { get; private set; } = new();
    public int JavaFiles { get; private set; }
    public int FlowFiles2 => _flows.Count;
    public IReadOnlyList<FlowFile> Flows => _flows;
    public DateTime BuiltAt { get; private set; }
    public string Note { get; private set; } = "";

    public SourceIndex(string cacheDir, Action<string> log)
    {
        _cacheDir = cacheDir;
        _log = log;
    }

    string CachePath => Path.Combine(_cacheDir, "source-index.json");

    public sealed class CacheFile
    {
        public DateTime BuiltAt;
        public List<string> Roots = new();
        public List<Entry> Types = new();
        public List<FlowFile> Flows = new();
    }

    /// <summary>保证索引可用；缓存 12 小时内且根目录没变就直接用。</summary>
    public void Ensure(List<string> roots, bool force = false)
    {
        roots = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.TrimEnd('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!force && Roots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase) && _byName.Count > 0) return;

        if (!force && File.Exists(CachePath))
        {
            try
            {
                var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath));
                if (c != null && (DateTime.UtcNow - c.BuiltAt).TotalHours < 12 && c.Roots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase))
                {
                    Apply(c);
                    Note = $"索引（缓存）：{_byName.Count} 个类 / {_flows.Count} 个 flowtrans，建于 {c.BuiltAt.ToLocalTime():MM-dd HH:mm}";
                    _log("source index loaded from cache: " + Note);
                    return;
                }
            }
            catch (Exception ex) { _log("source index cache read failed: " + ex.Message); }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var types = new List<Entry>();
        var flows = new List<FlowFile>();
        int java = 0;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) { _log("source root missing: " + root); continue; }
            foreach (var f in Walk(root))
            {
                if (f.EndsWith(".java", StringComparison.OrdinalIgnoreCase))
                {
                    if (java >= JavaCap) continue;
                    java++;
                    try
                    {
                        int line = 0;
                        foreach (var ln in File.ReadLines(f))
                        {
                            line++;
                            if (ln.Length == 0 || ln[0] == '*' || ln[0] == '/') continue;
                            var m = TypeRe.Match(ln);
                            if (m.Success)
                                types.Add(new Entry { Name = m.Groups[2].Value, Kind = m.Groups[1].Value, Path = f, Line = line });
                            if (line > 20000) break;
                        }
                    }
                    catch { /* 读不了就跳过，不影响其它文件 */ }
                }
                else if (f.EndsWith(".flowtrans.xml", StringComparison.OrdinalIgnoreCase) && f.Replace('\\', '/').IndexOf("/target/", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    var fi = new FileInfo(f);
                    flows.Add(new FlowFile
                    {
                        Path = f, Code = p_code(f), Size = fi.Exists ? fi.Length : 0,
                        Mtime = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
                    });
                }
            }
        }
        Apply(new CacheFile { BuiltAt = DateTime.UtcNow, Roots = roots, Types = types, Flows = flows });
        sw.Stop();
        Note = $"索引（新建）：{_byName.Count} 个类 / {_flows.Count} 个 flowtrans，{sw.ElapsedMilliseconds} ms";
        _log("source index built: " + Note);
        try
        {
            Directory.CreateDirectory(_cacheDir);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(new CacheFile
            {
                BuiltAt = BuiltAt, Roots = roots,
                Types = types.Take(60000).ToList(), Flows = flows,
            }), new UTF8Encoding(false));
        }
        catch (Exception ex) { _log("source index cache write failed: " + ex.Message); }
    }

    static string p_code(string path)
    {
        string name = Path.GetFileName(path);
        int i = name.IndexOf(".flowtrans.xml", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? name.Substring(0, i) : name;
    }

    void Apply(CacheFile c)
    {
        Roots = c.Roots;
        BuiltAt = c.BuiltAt;
        JavaFiles = c.Types.Count;
        _byName = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
        _byNameCi = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in c.Types)
        {
            if (!_byName.TryGetValue(t.Name, out var l1)) _byName[t.Name] = l1 = new List<Entry>();
            if (l1.Count < 6) l1.Add(t);
            if (!_byNameCi.TryGetValue(t.Name, out var l2)) _byNameCi[t.Name] = l2 = new List<Entry>();
            if (l2.Count < 6) l2.Add(t);
        }
        _flows = c.Flows;
    }

    static IEnumerable<string> Walk(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var d in subs)
            {
                var nm = Path.GetFileName(d);
                if (SkipDirs.Contains(nm, StringComparer.OrdinalIgnoreCase)) continue;
                stack.Push(d);
            }
            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var f in files) yield return f;
        }
    }

    public List<Entry> Lookup(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new List<Entry>();
        if (_byName.TryGetValue(name, out var hit)) return hit;
        return _byNameCi.TryGetValue(name, out var hit2) ? hit2 : new List<Entry>();
    }

    /// <summary>在某个源文件里找方法定义行（服务方法名 → 行号），这就是“代码流程”的落点。</summary>
    public int MethodLine(string path, string method)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(method)) return 0;
        var lines = Lines(path);
        var re = new Regex(@"\b" + Regex.Escape(method) + @"\s*\(", RegexOptions.Compiled);
        for (int i = 0; i < lines.Length; i++)
        {
            var ln = lines[i];
            if (ln.Contains("class ") || ln.TrimStart().StartsWith("//") || ln.TrimStart().StartsWith("*")) continue;
            if (re.IsMatch(ln)) return i + 1;
        }
        return 0;
    }

    static readonly Regex SigRe = new(
        @"^\s*(?:@\w+(?:\([^)]*\))?\s*)*(?:public|protected)\s+(?:static\s+|final\s+|synchronized\s+)*[\w<>,\[\]\.\s\?]+?\b(\w+)\s*\([^;]*\)\s*(?:\{|throws)",
        RegexOptions.Compiled);

    /// <summary>
    /// 服务码方法名（IoDpPrcAcctDrawAps）与实现方法名（prcAcctDraw）常不一样。
    /// 按驼峰拆词比对，挑名字重合最多的高亮；一段都对不上就不硬指（宁可不给，也别指错行）。
    /// </summary>
    public (int line, string method, int score, int total) BestOverrideMethod(string path, string serviceMethod)
    {
        var ms = OverrideMethods(path);
        if (ms.Count == 0) return (0, "", 0, 0);
        var svc = Tokens(serviceMethod);
        int best = -1, bestScore = 0;
        for (int i = 0; i < ms.Count; i++)
        {
            int sc = 0;
            foreach (var t in Tokens(ms[i].name)) if (svc.Contains(t)) sc++;
            if (sc > bestScore) { bestScore = sc; best = i; }
        }
        if (best < 0) return (0, "", 0, ms.Count);
        return (ms[best].line, ms[best].name, bestScore, ms.Count);
    }

    static HashSet<string> Tokens(string name)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(name)) return set;
        var sb = new System.Text.StringBuilder();
        var parts = new List<string>();
        foreach (var ch in name)
        {
            if (char.IsUpper(ch) && sb.Length > 0) { parts.Add(sb.ToString()); sb.Clear(); }
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        foreach (var p in parts) if (p.Length >= 3) set.Add(p);
        return set;
    }

    List<(int line, string name)> OverrideMethods(string path)
    {
        var res = new List<(int, string)>();
        if (string.IsNullOrWhiteSpace(path)) return res;
        var lines = Lines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            var ln = lines[i];
            if (ln.TrimStart().StartsWith("//") || ln.TrimStart().StartsWith("*")) continue;
            var m = SigRe.Match(ln);
            if (!m.Success) continue;
            string nm = m.Groups[1].Value;
            if (nm == "if" || nm == "for" || nm == "while" || nm == "switch" || nm == "catch" || nm == "new") continue;
            if ((i > 0 && lines[i - 1].Contains("@Override")) || (i > 1 && lines[i - 2].Contains("@Override")))
                res.Add((i + 1, nm));
        }
        return res;
    }

    string[] Lines(string path)
    {
        if (_fileLines.TryGetValue(path, out var lines)) return lines;
        try { lines = File.ReadAllLines(path); } catch { lines = Array.Empty<string>(); }
        if (_fileLines.Count > 60) _fileLines.Clear();
        _fileLines[path] = lines;
        return lines;
    }

    public List<FlowFile> FlowCandidates(string code) => _flows
        .Where(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(f => f.Path.Replace('\\', '/').Contains("/src/main/resources/", StringComparison.OrdinalIgnoreCase))
        .ToList();

    public List<FlowFile> FlowByService(string serviceCode)
    {
        var res = new List<FlowFile>();
        foreach (var f in _flows)
        {
            var svcs = Services(f);
            if (svcs.Contains(serviceCode)) res.Add(f);
        }
        return res;
    }

    readonly Dictionary<string, string[]> _svcCache = new(StringComparer.OrdinalIgnoreCase);

    public string[] Services(FlowFile f)
    {
        if (_svcCache.TryGetValue(f.Path, out var hit)) return hit;
        var list = new List<string>();
        try
        {
            var doc = XDocument.Load(f.Path);
            foreach (var el in doc.Descendants())
            {
                if (el.Name.LocalName == "service")
                    list.Add((string?)el.Attribute("serviceName") ?? "");
            }
        }
        catch (Exception ex) { _log("flow parse failed " + f.Path + ": " + ex.Message); }
        var arr = list.Where(s => s.Length > 0).Distinct().ToArray();
        if (_svcCache.Count > 400) _svcCache.Clear();
        _svcCache[f.Path] = arr;
        return arr;
    }

    /// <summary>解析一个 flowtrans.xml 的流程节点（method / service / case / when），并回填 id、条件。</summary>
    public FlowView ParseFlow(string path, string code, string how, List<string> candidates)
    {
        var view = new FlowView { Code = code, File = path, How = how, Candidates = candidates };
        try
        {
            var doc = XDocument.Load(path);
            var root = doc.Root;
            if (root == null) { view.Note = "flowtrans.xml 内容为空"; return view; }
            view.Code = (string?)root.Attribute("id") ?? code;
            var flow = root.Elements().FirstOrDefault(e => e.Name.LocalName == "flow");
            if (flow == null) { view.Note = "该 flowtrans 里没有 <flow> 段"; return view; }
            int seq = 0;
            WalkFlow(flow, view.Nodes, ref seq, 0);
            view.Matched = true;
            view.Note = $"节点 {view.Nodes.Count} 个（method/case 节点不产生 run_log 记录，属正常）";
        }
        catch (Exception ex)
        {
            view.Note = "解析失败：" + ex.Message;
        }
        return view;
    }

    static void WalkFlow(XElement el, List<FlowNode> nodes, ref int seq, int depth)
    {
        foreach (var child in el.Elements())
        {
            string kind = child.Name.LocalName;
            if (kind == "method" || kind == "service" || kind == "case" || kind == "when")
            {
                seq++;
                nodes.Add(new FlowNode
                {
                    Seq = seq,
                    Kind = kind,
                    Id = (string?)child.Attribute("id") ?? "",
                    Name = (string?)child.Attribute("longname") ?? (string?)child.Attribute("desc") ?? "",
                    ServiceName = (string?)child.Attribute("serviceName") ?? "",
                    Method = (string?)child.Attribute("method") ?? "",
                    Condition = (string?)child.Attribute("test") ?? "",
                    Status = kind == "service" ? "not-executed" : "not-tracked",
                });
            }
            WalkFlow(child, nodes, ref seq, depth + 1);
        }
    }
}
