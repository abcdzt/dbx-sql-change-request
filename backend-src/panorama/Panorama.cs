using System.Diagnostics;
using System.Text.Json.Serialization;

namespace SqlChangeRequest.Panorama;

/// <summary>
/// 一次全景查询的目标：sqlcr 环境里「地址 + 端口 + 账号」相同的一组库（通常是同一实例的几个分片）。
/// 由 Service.PanoramaQuery 用 ResolveTarget 解析好后传进来 —— 引擎不再读 DBX 连接库。
/// </summary>
public sealed class PanoTarget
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
/// 全景查询的编排层（原插件 Program.cs 里的 PanoramaOnce / EngineOf / NormDbs 原样搬过来）：
/// 解析三键 → 逐表统计命中 → 账户主档 → 对公信息 → 分层结果。
/// 输出形状与原插件 query/panorama 完全一致（前端直接复用渲染代码）。
/// </summary>
public static class PanoramaRunner
{
    // 引擎带元数据缓存（information_schema 那次扫描很贵），整套查询串行复用；
    // sqlcr 侧车是单用户工具，串行没有代价，反而避免多线程同时刷新元数据缓存。
    static readonly object Gate = new();
    static Engine? _engine;
    static string _engineKey = "";

    static void Log(string msg) => Console.Error.WriteLine("[pano] " + msg);

    /// <summary>引擎参数：默认值与插件版一致（法人 9999、过滤 rec_ste、分层 main/cust/corp/state/detl）。</summary>
    public static Settings Cfg(List<string>? layers, int maxRows)
    {
        var s = Settings.Default();
        if (layers != null && layers.Count > 0) s.Layers = layers;
        if (maxRows > 0) s.MaxRows = maxRows;
        return s;
    }

    static Engine EngineOf(DbxStore.ConnectionInfo ci, string pw, Settings cfg)
    {
        string key = $"{ci.Id}|{cfg.LglPernCode}|{cfg.UseRecSte}|{cfg.IncludeBackup}";
        if (_engine == null || _engineKey != key)
        {
            _engine = new Engine(new DbxStore(), cfg, Log);
            _engineKey = key;
        }
        _engine.CurCi = ci;
        _engine.CurPw = pw;
        return _engine;
    }

    /* ---------------- 库名归一（配置里可能写 deptrd1db，真实 schema 是 apsbattest_deptrd1db） ---------------- */

    static readonly Dictionary<string, (List<string> dbs, DateTime at)> _schemaCache = new();

    static List<string> AllSchemas(DbxStore.ConnectionInfo ci, string pw)
    {
        lock (_schemaCache)
            if (_schemaCache.TryGetValue(ci.Id, out var c) && (DateTime.UtcNow - c.at).TotalMinutes < 10) return c.dbs;
        var list = DbxStore.Databases(ci, pw);
        lock (_schemaCache) _schemaCache[ci.Id] = (list, DateTime.UtcNow);
        return list;
    }

    /// <summary>把配置的库名对到实例上真实存在的 schema（对不上就原样返回，让报错更直观）。</summary>
    public static List<string> NormDbs(DbxStore.ConnectionInfo ci, string pw, List<string> want)
    {
        List<string> all;
        try { all = AllSchemas(ci, pw); }
        catch (Exception ex)
        {
            Log($"schema list failed ({ci.Host}:{ci.Port}): {ex.Message.Split('\n')[0]}");
            return want.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        }
        var outList = new List<string>();
        foreach (var w in want)
        {
            if (string.IsNullOrWhiteSpace(w)) continue;
            var hit = all.FirstOrDefault(s => s.Equals(w, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(s => s.EndsWith("_" + w, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(s => s.EndsWith(w, StringComparison.OrdinalIgnoreCase));
            outList.Add(hit ?? w);
        }
        return outList.Distinct().ToList();
    }

    /* ---------------- 一次完整的全景流水 ---------------- */

    public sealed class PanoramaOut
    {
        public bool ok;
        public string input = "";
        public Keys resolved = new();
        public bool isCorp;
        public List<Engine.AcctView> accounts = new();
        public object? corp;
        public List<object> groups = new();
        public object? totals;
        public object? timings;
        public string? message;
        public long elapsedMs;
        [JsonIgnore] public DbxStore.ConnectionInfo? ci;
    }

    sealed class LayerOut
    {
        public string code = "", name = "";
        public List<object> tables = new();
    }

    /// <summary>一次「解析三键 → 跨表命中 → 账户主档」的完整流水（一个目标走一次）。</summary>
    public static PanoramaOut Once(PanoTarget t, string input, string hint, List<string>? layers,
                                   bool withCorp, int maxRows, bool includeEmpty, bool refreshMeta)
    {
        lock (Gate)
        {
            var sw = Stopwatch.StartNew();
            var cfg = Cfg(layers, maxRows);
            var ci = DbxStore.Target(t.Host, t.Port, t.User);
            var pw = t.Password ?? "";
            var dbs = NormDbs(ci, pw, t.Dbs);
            var e = EngineOf(ci, pw, cfg);
            var metaSw = Stopwatch.StartNew();
            e.LoadMeta(ci, pw, dbs, refreshMeta);
            metaSw.Stop();
            var keys = e.Resolve(ci, pw, dbs, input, hint);
            var o = new PanoramaOut { input = input, resolved = keys, ci = ci };
            if (keys.CustNum.Length == 0)
            {
                o.ok = false;
                o.message = string.Join("；", keys.Notes);
                o.elapsedMs = sw.ElapsedMilliseconds;
                return o;
            }
            var tbls = e.RelevantTables(layers != null && layers.Count > 0 ? layers : null)
                        .Where(x => (keys.IsCorp && withCorp) || !x.CorpOnly).ToList();   // 对私客户不展开对公专区
            var hits = e.Counts(ci, pw, dbs, keys, tbls);
            var accounts = e.AccountViews(ci, pw, dbs, keys);
            Engine.DetailResult? corp = keys.IsCorp ? SafeCorp(e, ci, pw, dbs, keys) : null;

            o.ok = true;
            o.isCorp = keys.IsCorp;
            o.accounts = accounts;
            if (corp != null) o.corp = new { found = corp.Rows.Count > 0, db = corp.Db, cols = corp.Cols, rows = corp.Rows };
            o.groups = Catalog.LayerOrder
                .Select(l => new LayerOut
                {
                    code = l.Code,
                    name = l.Name,
                    tables = hits.Where(h => h.LayerCode == l.Code)
                                 .OrderByDescending(h => h.Rows).ThenBy(h => h.T)
                                 .Select(h => new
                                 {
                                     t = h.T, cn = h.Cn, rows = h.Rows, exists = h.Exists, note = h.Note, dbs = h.Dbs,
                                     important = Engine.Tables.FirstOrDefault(x => x.Name == h.T)?.Important ?? false,
                                 })
                                 .Where(x => includeEmpty || x.exists)
                                 .Cast<object>()
                                 .ToList(),
                })
                .Where(g => g.tables.Count > 0)
                .Select(g => (object)g)
                .ToList();
            o.totals = new
            {
                tables = hits.Count(h => h.Exists),
                hitTables = hits.Count(h => h.Rows > 0),
                rows = hits.Sum(h => h.Rows),
                accounts = accounts.Count,
                shards = dbs,
                probedDbs = e.ProbedDbs,
            };
            o.timings = new { metaMs = metaSw.ElapsedMilliseconds, totalMs = sw.ElapsedMilliseconds };
            return o;
        }
    }

    static Engine.DetailResult SafeCorp(Engine e, DbxStore.ConnectionInfo ci, string pw, List<string> dbs, Keys k)
    {
        try { return e.CorpInfo(ci, pw, dbs, k); }
        catch (Exception ex)
        {
            Log("corp info failed: " + ex.Message.Split('\n')[0]);
            return new Engine.DetailResult { Table = "kcfb_corp_info", Note = ex.Message.Split('\n')[0] };
        }
    }

    /* ---------------- 单表明细（原 query/table） ---------------- */

    /// <summary>取某张表的明细：先用同一目标重新解析三键（命中元数据缓存），再按需拉明细。</summary>
    public static object Detail(PanoTarget t, string input, string hint, string table, int limit)
    {
        if (string.IsNullOrWhiteSpace(table)) throw new InvalidOperationException("缺少 table 参数");
        lock (Gate)
        {
            var cfg = Cfg(null, limit);
            var ci = DbxStore.Target(t.Host, t.Port, t.User);
            var pw = t.Password ?? "";
            var dbs = NormDbs(ci, pw, t.Dbs);
            var e = EngineOf(ci, pw, cfg);
            e.LoadMeta(ci, pw, dbs);
            var keys = e.Resolve(ci, pw, dbs, input, hint);
            var d = e.Details(ci, pw, dbs, keys, table, limit);
            return new
            {
                table = d.Table, cn = d.Cn, db = d.Db, cols = d.Cols, rows = d.Rows,
                truncated = d.Truncated, note = d.Note, resolved = keys,
            };
        }
    }
}
