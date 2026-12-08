using System.Text;
using System.Text.Json;

namespace SqlChangeRequest.TraceTools;

/// <summary>
/// 一次交易 trace 的目标：sqlcr 环境里「地址 + 端口 + 账号」相同的一组库（通常是同一实例的
/// 几个分片，或一个环境里的 dept 库集合）。由 Service.TraceQuery 用 ResolveTarget 解析好后传进来。
/// </summary>
public sealed class TraceTarget
{
    public string Host = "";
    public int Port;
    public string User = "";
    public string Password = "";
    public string How = "";
    public string Label = "";
    public List<string> Dbs = new();
}

/// <summary>
/// 交易 trace 的编排层（原插件 Program.cs 里 analyze/run 的「环境模式」+ report/* + source/* 原样搬过来）：
/// 库名归一 → 交给 Analyzer 按流水号还原一笔交易 → 生成 HTML 报告 / 重建源码索引。
/// 输出形状与原插件 analyze/run 的 analysis 完全一致（前端直接复用渲染代码）。
/// </summary>
public static class TraceRunner
{
    // 引擎会扫 information_schema 并缓存表位置；侧车是单用户工具，串行没有代价，
    // 反而避免多线程同时扫元数据。
    static readonly object Gate = new();

    static SourceIndex? _src;
    static string _srcKey = "";

    static void Log(string msg) => Console.Error.WriteLine("[trace] " + msg);

    /* ---------------- 库名归一（配置里可能写 deptrd1db，真实 schema 是 apsbattest_deptrd1db） ---------------- */

    static readonly Dictionary<string, (List<string> dbs, DateTime at)> _schemaCache = new();

    static List<string> AllSchemas(string host, int port, string user, string pw)
    {
        string key = $"{host}:{(port <= 0 ? 3306 : port)}|{user}";
        lock (_schemaCache)
            if (_schemaCache.TryGetValue(key, out var c) && (DateTime.UtcNow - c.at).TotalMinutes < 10) return c.dbs;
        var ci = DbxStore.Target(host, port, user);
        var list = DbxStore.Databases(ci, pw);
        lock (_schemaCache) _schemaCache[key] = (list, DateTime.UtcNow);
        return list;
    }

    /// <summary>把环境里配的库名对到实例上真实存在的 schema（对不上就原样返回，让报错更直观）。</summary>
    public static List<string> NormDbs(TraceTarget t)
    {
        var want = (t.Dbs ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (want.Count == 0) return want;
        List<string> all;
        try { all = AllSchemas(t.Host, t.Port, t.User, t.Password ?? ""); }
        catch (Exception ex)
        {
            Log($"schema list failed ({t.Host}:{t.Port}): {ex.Message.Split('\n')[0]}");
            return want;
        }
        var outList = new List<string>();
        foreach (var w in want)
        {
            var hit = all.FirstOrDefault(s => s.Equals(w, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(s => s.EndsWith("_" + w, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(s => s.EndsWith(w, StringComparison.OrdinalIgnoreCase));
            outList.Add(hit ?? w);
        }
        return outList.Distinct().ToList();
    }

    /* ---------------- 源码索引（一进程一份，源码根目录变了就重建对象） ---------------- */

    static SourceIndex IndexOf(string pluginDir, Settings cfg)
    {
        string key = pluginDir + "|" + string.Join(";", cfg.SourceRoots);
        if (_src == null || _srcKey != key)
        {
            _src = new SourceIndex(Path.Combine(pluginDir, "src-index"), Log);
            _srcKey = key;
        }
        return _src;
    }

    /// <summary>当前索引的说明（界面「配置」区显示：索引了多少 java / 流程文件）。</summary>
    public static string IndexNote(string pluginDir)
    {
        try
        {
            var cfg = TraceConfig.Load(pluginDir);
            return IndexOf(pluginDir, cfg).Note;
        }
        catch (Exception ex) { return "索引不可用：" + ex.Message.Split('\n')[0]; }
    }

    /// <summary>重建源码索引（界面「重建索引」按钮）。</summary>
    public static object Reindex(string pluginDir, List<string> roots)
    {
        var cfg = TraceConfig.Load(pluginDir);
        var use = (roots != null && roots.Count > 0) ? roots : cfg.SourceRoots;
        lock (Gate)
        {
            var src = IndexOf(pluginDir, cfg);
            src.Ensure(use, true);
            return new { ok = true, note = src.Note, javaFiles = src.JavaFiles, flowFiles = src.FlowFiles2 };
        }
    }

    /* ---------------- 一次完整的 trace ---------------- */

    /// <summary>
    /// 在**一个**目标上按流水号还原一笔交易。多个目标（多套地址/账号）由 Service 逐个调用、
    /// 找到即停（一笔交易通常只落在一个分片里）——与原插件的环境模式行为一致。
    /// </summary>
    public static Analysis Once(string pluginDir, TraceTarget t, string input, bool traceCode, int maxSteps,
                                List<string>? sourceRoots = null)
    {
        lock (Gate)
        {
            var cfg = TraceConfig.Load(pluginDir);
            // 界面只保留一个「源码根目录」：本次传了就用它（临时覆盖，不改落盘配置）。
            // 索引按 pluginDir|roots 区分，根目录一变就自动换一份索引。
            var roots = (sourceRoots ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).ToList();
            if (roots.Count > 0)
                cfg = new Settings
                {
                    Databases = cfg.Databases, ScanAllDatabases = cfg.ScanAllDatabases, Tables = cfg.Tables,
                    SourceRoots = roots, ExportDir = cfg.ExportDir, MaxSteps = cfg.MaxSteps, TraceCode = cfg.TraceCode,
                };
            if (maxSteps <= 0) maxSteps = cfg.MaxSteps;
            var src = IndexOf(pluginDir, cfg);
            if (traceCode)
            {
                try { src.Ensure(cfg.SourceRoots, false); }
                catch (Exception ex) { Log("source index failed: " + ex.Message.Split('\n')[0]); }
            }
            var dbs = NormDbs(t);
            var ci = DbxStore.Target(t.Host, t.Port, t.User, null, t.Label);
            var an = new Analyzer(new DbxStore(), cfg, src, Log);
            var res = an.Run(ci, t.Password ?? "", input, dbs, traceCode, maxSteps, false);
            // 数据源信息放进 Stats（报告页脚会打印）；SourceNote 是源码索引的说明，别覆盖
            res.Stats["数据源"] = string.IsNullOrWhiteSpace(t.Label) ? $"{t.Host}:{t.Port}" : t.Label;
            res.Stats["目标"] = $"{t.Host}:{(t.Port <= 0 ? 3306 : t.Port)}/{t.User}" + (t.How.Length > 0 ? $"（{t.How}）" : "");
            return res;
        }
    }

    /* ---------------- 报告 ---------------- */

    /// <summary>把一次分析渲染成可单独打开/转发/打印的 HTML（等于原插件 report/html 的 Report.Build）。</summary>
    public static string ReportHtml(Analysis a) => Report.Build(a);

    /// <summary>报告落盘：给了绝对路径就写那里，否则写 &lt;插件数据目录&gt;/trace-reports/。返回完整路径。</summary>
    public static string SaveReport(string pluginDir, Analysis a, string path)
    {
        if (a == null) throw new InvalidOperationException("缺少 analysis 参数");
        var cfg = TraceConfig.Load(pluginDir);
        string dir = cfg.ExportDir.Length > 0 ? cfg.ExportDir : Path.Combine(pluginDir, "trace-reports");
        if (string.IsNullOrWhiteSpace(path))
            path = Path.Combine(dir, FileNameOf(a));
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("导出路径必须是绝对路径: " + path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext != ".html" && ext != ".htm") throw new InvalidOperationException("只允许导出 .html 报告: " + path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Report.Build(a), new UTF8Encoding(false));
        return path;
    }

    static string FileNameOf(Analysis a)
    {
        string ttn = string.IsNullOrWhiteSpace(a.Txn?.TransTrackNo) ? a.TransTrackNo : a.Txn!.TransTrackNo;
        foreach (var c in new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) ttn = ttn.Replace(c, '_');
        return $"txn-{ttn}-{a.RunId}.html";
    }

    /// <summary>解析前端回传的 analysis（导出报告时原样带回，不重跑 SQL）。</summary>
    public static Analysis? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<Analysis>(json, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
                IncludeFields = true,
            });
        }
        catch (Exception ex) { throw new InvalidOperationException("analysis 参数不是合法的分析结果：" + ex.Message.Split('\n')[0]); }
    }
}
