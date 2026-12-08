using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MySqlConnector;

namespace SqlChangeRequest.Panorama;

/// <summary>
/// 全景查询引擎：解析三键 → 采集元数据 → 跨(分)库统计命中 → 取明细。
/// 所有 SQL 都在这里拼；排序规则按目标列的实际 collation 显式转换，避免
/// "Illegal mix of collations"（SIT 库里 utf8mb4_bin / unicode_ci 混用）。
/// </summary>
public sealed class Engine
{
    readonly DbxStore _store;
    readonly Settings _cfg;
    readonly Action<string> _log;
    readonly ConcurrentDictionary<string, TblMeta> _meta = new();
    string _metaKey = "";

    public static readonly List<Tbl> Tables = ParseCatalog();
    public static readonly Dictionary<string, string> LayerNames = Catalog.LayerOrder.ToDictionary(x => x.Code, x => x.Name);

    public List<string> ProbedDbs { get; } = new();

    public Engine(DbxStore store, Settings cfg, Action<string> log)
    {
        _store = store; _cfg = cfg; _log = log;
    }

    static List<Tbl> ParseCatalog()
    {
        var list = new List<Tbl>();
        foreach (var line in Catalog.Raw)
        {
            var p = line.Split('|');
            if (p.Length < 6) continue;
            list.Add(new Tbl
            {
                Name = p[0], Cn = p[1], Layer = p[2], LayerCode = p[3],
                CorpOnly = p[4] == "C", Important = p[5] == "1",
            });
        }
        return list;
    }

    public static bool IsBackupTable(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name, @"_\d{4}(_\d+)?$");
        return m.Success;
    }

    public List<Tbl> RelevantTables(List<string>? layers)
    {
        var want = (layers == null || layers.Count == 0) ? _cfg.Layers : layers;
        bool all = want == null || want.Count == 0;
        return Tables.Where(t =>
            (all || want!.Contains(t.LayerCode)) &&
            (_cfg.IncludeBackup || !IsBackupTable(t.Name))).ToList();
    }

    /* ------------------------- 元数据 ------------------------- */

    public void LoadMeta(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, bool force = false)
    {
        string key = ci.Id + "|" + string.Join(",", dbs);
        if (!force && key == _metaKey && _meta.Count > 0) return;
        _meta.Clear();
        ProbedDbs.Clear();
        var names = Tables.Select(t => t.Name).Distinct().ToList();
        var inList = new StringBuilder();
        foreach (var n in names)
        {
            if (inList.Length > 0) inList.Append(',');
            inList.Append('\'').Append(n.Replace("'", "''")).Append('\'');
        }
        Parallel.ForEach(dbs, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Math.Max(1, dbs.Count)) }, db =>
        {
            try
            {
                using var cn = DbxStore.Open(ci, pw, db);
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "select table_name, column_name, coalesce(column_comment,''), coalesce(collation_name,''), ordinal_position " +
                                  "from information_schema.columns where table_schema=@db and table_name in (" + inList + ")";
                cmd.Parameters.AddWithValue("@db", db);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string t = r.GetString(0), c = r.GetString(1);
                    var tm = _meta.GetOrAdd(db + "|" + t, _ => new TblMeta { Db = db, Table = t });
                    var col = new ColMeta { Name = c, Cn = r.GetString(2), Collation = r.GetString(3), Ordinal = r.GetInt32(4) };
                    col.Short = ColMeta.ShortOf(col.Cn);
                    tm.Cols[c] = col;
                    if (col.Collation.Length > 0) _collCache[db + "|" + t + "|" + c] = col.Collation;
                }
                lock (ProbedDbs) ProbedDbs.Add(db);
            }
            catch (Exception ex)
            {
                _log($"meta {db} failed: {ex.Message.Split('\n')[0]}");
            }
        });
        _metaKey = key;
        _log($"meta loaded: {ProbedDbs.Count}/{dbs.Count} dbs, {_meta.Count} table-meta");
    }

    public TblMeta? Meta(string db, string table) => _meta.TryGetValue(db + "|" + table, out var m) ? m : null;

    /* ------------------------- 键解析 ------------------------- */

    /// <summary>输入客户号 / 客户账号 / 负债账号，解析出三键（含合约号集合）。</summary>
    public Keys Resolve(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, string input, string kindHint = "")
    {
        var k = new Keys { Input = input, Kind = "" };
        var order = new List<string>();
        if (kindHint == "cust" || kindHint == "acct" || kindHint == "lblty") order.Add(kindHint);
        foreach (var x in new[] { "cust", "acct", "lblty" })
            if (!order.Contains(x)) order.Add(x);

        foreach (var kind in order)
        {
            foreach (var db in dbs)
            {
                string? cust = null;
                try
                {
                    using var cn = DbxStore.Open(ci, pw, db);
                    if (kind == "cust")
                        cust = Scalar(cn, $"select cust_num from `{db}`.kdpa_cust_acct_num where cust_num={Pv(db, "kdpa_cust_acct_num", "cust_num", "@k0")} limit 1", input)
                            ?? Scalar(cn, $"select cust_num from `{db}`.kdpa_acct_info where cust_num={Pv(db, "kdpa_acct_info", "cust_num", "@k0")} limit 1", input);
                    else if (kind == "acct")
                        cust = Scalar(cn, $"select cust_num from `{db}`.kdpa_cust_acct_num where cust_acct_num={Pv(db, "kdpa_cust_acct_num", "cust_acct_num", "@k0")} limit 1", input)
                            ?? Scalar(cn, $"select cust_num from `{db}`.kdpa_acct_info where cust_acct_num={Pv(db, "kdpa_acct_info", "cust_acct_num", "@k0")} limit 1", input)
                            ?? Scalar(cn, $"select cust_num from `{db}`.kdpa_cust_acct_num_cmprs where cust_acct_num={Pv(db, "kdpa_cust_acct_num_cmprs", "cust_acct_num", "@k0")} limit 1", input);
                    else
                        cust = Scalar(cn, $"select cust_num from `{db}`.kdpa_acct_info where lblty_acct_num={Pv(db, "kdpa_acct_info", "lblty_acct_num", "@k0")} limit 1", input);
                }
                catch (Exception ex) { k.Notes.Add($"{db}: {ex.Message.Split('\n')[0]}"); }
                if (!string.IsNullOrEmpty(cust))
                {
                    k.CustNum = cust!;
                    k.Kind = kind;
                    k.HomeDb = db;
                    break;
                }
            }
            if (k.CustNum.Length > 0) break;
        }

        if (k.CustNum.Length == 0)
        {
            k.Notes.Add("未能在所选分片中按客户号/客户账号/负债账号匹配到该输入");
            return k;
        }

        // 账户清单（各分片都查，合起来）
        var accts = new List<string>(); var lblty = new List<string>(); var ctrcts = new List<string>();
        foreach (var db in dbs)
        {
            try
            {
                using var cn = DbxStore.Open(ci, pw, db);
                ReadInto(cn, $"select cust_acct_num from `{db}`.kdpa_cust_acct_num where cust_num={Pv(db, "kdpa_cust_acct_num", "cust_num", "@k0")}", k.CustNum, accts);
                ReadInto(cn, $"select lblty_acct_num from `{db}`.kdpa_acct_info where cust_num={Pv(db, "kdpa_acct_info", "cust_num", "@k0")}", k.CustNum, lblty);
                if (accts.Count > 0 && Meta(db, "kdpa_cust_acct_num_cmprs") != null)
                    ReadIntoMulti(cn, $"select ctrct_num from `{db}`.kdpa_cust_acct_num_cmprs where cust_acct_num in ({{IN}})", accts, ctrcts);
            }
            catch (Exception ex) { k.Notes.Add($"{db} 账户清单: {ex.Message.Split('\n')[0]}"); }
        }
        k.CustAccts = accts.Distinct().ToList();
        k.LbltyAccts = lblty.Distinct().ToList();
        k.Ctrcts = ctrcts.Where(x => x.Trim().Length > 0).Distinct().ToList();
        if (string.IsNullOrEmpty(k.Input)) k.Input = k.CustNum;

        // 客户类型 + 客户名（对公/对私）
        foreach (var db in dbs)
        {
            try
            {
                using var cn = DbxStore.Open(ci, pw, db);
                if (k.CustTp.Length == 0 && HasColumn(db, "kcfb_route", "cust_tp"))
                    k.CustTp = Scalar(cn, $"select cust_tp from `{db}`.kcfb_route where cust_num={Pv(db, "kcfb_route", "cust_num", "@k0")} limit 1", k.CustNum) ?? "";
                string? corpName = Meta(db, "kcfb_corp_info")?.Has("cust_nm") == true
                    ? Scalar(cn, $"select cust_nm from `{db}`.kcfb_corp_info where cust_num={Pv(db, "kcfb_corp_info", "cust_num", "@k0")} limit 1", k.CustNum) : null;
                if (corpName != null)
                {
                    k.IsCorp = true;
                    if (k.CustName.Length == 0) k.CustName = corpName;
                }
                if (k.CustName.Length == 0 && HasColumn(db, "kcfb_rtl_info", "cust_nm"))
                    k.CustName = Scalar(cn, $"select cust_nm from `{db}`.kcfb_rtl_info where cust_num={Pv(db, "kcfb_rtl_info", "cust_num", "@k0")} limit 1", k.CustNum) ?? "";
            }
            catch (Exception ex) { k.Notes.Add($"{db} 客户类型: {ex.Message.Split('\n')[0]}"); }
        }
        k.CustTpText = CustTpText(k.CustTp);
        return k;
    }

    public static string CustTpText(string tp) => tp switch
    {
        // 真库实测：kcfb_route.cust_tp 为 DS(对私) / DG(对公)；同时兼容枚举常量名写法
        "DG" or "DGKH" => "对公客户",
        "DS" or "DSKH" => "对私客户",
        "TY" or "TYKH" => "同业客户",
        "1" => "对公客户", "0" => "对私客户", "2" => "同业客户",
        "" => "",
        _ => tp,
    };

    /* ------------------------- 统计 / 明细 ------------------------- */

    public sealed class TableHit
    {
        public string T = "", Cn = "", Layer = "", LayerCode = "";
        public long Rows;
        public bool Exists;
        public string Note = "";
        public List<string> Dbs = new();
        public List<ColMeta> Cols = new();
    }

    /// <summary>跨分片统计：每张表命中多少行（先 COUNT，再按需取明细）。</summary>
    public List<TableHit> Counts(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, Keys k, List<Tbl> tables)
    {
        var hits = new ConcurrentDictionary<string, TableHit>();
        foreach (var t in tables)
        {
            var h = hits[t.Name] = new TableHit { T = t.Name, Cn = t.Cn, Layer = t.Layer, LayerCode = t.LayerCode };
            foreach (var db in dbs)
            {
                var m = Meta(db, t.Name);
                if (m == null) continue;
                h.Exists = true;
                foreach (var c in m.Cols.Values.OrderBy(x => x.Ordinal))
                    if (!h.Cols.Any(x => x.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase))) h.Cols.Add(c);
            }
        }
        var work = new List<(string Db, Tbl T, TblMeta M)>();
        foreach (var db in dbs)
            foreach (var t in tables)
            {
                var m = Meta(db, t.Name);
                if (m != null) work.Add((db, t, m));
            }
        // 逐表逐分片查询会有几百次往返（实测 ~15s），改成每个分片批量 UNION ALL：一批 25 张表
        Parallel.ForEach(dbs, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Math.Max(1, dbs.Count)) }, db =>
        {
            var swDb = Stopwatch.StartNew();
            try
            {
                var mine = work.Where(x => x.Db == db).ToList();
                var built = new List<(Tbl T, string Sql, List<KeyValuePair<string, object>> Ps)>();
                foreach (var item in mine)
                {
                    var w = BuildWhere(item.M, k, db, "t" + built.Count + "_");
                    if (w == null) { var h0 = hits[item.T.Name]; lock (h0) { if (h0.Note.Length == 0) h0.Note = "无可用关联键"; } continue; }
                    built.Add((item.T, w.Value.Sql, w.Value.Params));
                }
                using var cn = DbxStore.Open(ci, pw, db);
                // 第一批：EXISTS（命中即返回，避免大表全扫）
                var alive = new List<(Tbl T, string Where, List<KeyValuePair<string, object>> Ps)>();
                foreach (var chunk in Chunk(built, 25))
                {
                    var sb = new System.Text.StringBuilder();
                    var ps = new List<KeyValuePair<string, object>>();
                    foreach (var (t, where, wp) in chunk)
                    {
                        if (sb.Length > 0) sb.Append(" union all ");
                        sb.Append($"select '{t.Name}' as t, exists(select 1 from `{db}`.`{t.Name}` where {where}) as e");
                        ps.AddRange(wp);
                    }
                    using var cmd = cn.CreateCommand();
                    cmd.CommandText = sb.ToString();
                    foreach (var kv in ps) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        string tname = r.GetString(0);
                        bool has = !r.IsDBNull(1) && Convert.ToInt64(r.GetValue(1)) == 1;
                        if (has) alive.Add(chunk.First(x => x.T.Name == tname));
                    }
                }
                // 第二批：只对命中的表取行数
                foreach (var chunk in Chunk(alive, 25))
                {
                    var sb = new System.Text.StringBuilder();
                    var ps = new List<KeyValuePair<string, object>>();
                    foreach (var (t, where, wp) in chunk)
                    {
                        if (sb.Length > 0) sb.Append(" union all ");
                        sb.Append($"select '{t.Name}' as t, count(*) as c from `{db}`.`{t.Name}` where {where}");
                        ps.AddRange(wp);
                    }
                    using var cmd = cn.CreateCommand();
                    cmd.CommandText = sb.ToString();
                    foreach (var kv in ps) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        string tname = r.GetString(0);
                        long n = r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1));
                        var hit = hits[tname];
                        lock (hit) { hit.Rows += n; if (n > 0) hit.Dbs.Add(db); }
                    }
                }
            }
            catch (Exception ex)
            {
                _log($"count {db} failed: {ex.Message.Split('\n')[0]}");
                foreach (var (d, t, _) in work.Where(x => x.Db == db))
                {
                    var h = hits[t.Name];
                    lock (h) { if (h.Note.Length == 0) h.Note = $"{d}: {ex.Message.Split('\n')[0]}"; }
                }
            }
            swDb.Stop();
            if (swDb.ElapsedMilliseconds > 3000) _log($"slow shard {db} {swDb.ElapsedMilliseconds}ms");
        });
        return hits.Values.ToList();
    }

    static IEnumerable<List<T>> Chunk<T>(List<T> src, int size)
    {
        for (int i = 0; i < src.Count; i += size)
            yield return src.GetRange(i, Math.Min(size, src.Count - i));
    }

    public sealed class DetailResult
    {
        public string Table = "", Db = "", Cn = "";
        public List<ColMeta> Cols = new();
        public List<List<string>> Rows = new();
        public bool Truncated;
        public string Note = "";
    }

    /// <summary>取某张表的明细（第一个有数据的分片）。</summary>
    public DetailResult Details(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, Keys k, string table, int limit)
    {
        var res = new DetailResult { Table = table, Cn = Tables.FirstOrDefault(t => t.Name == table)?.Cn ?? "" };
        foreach (var db in dbs)
        {
            var m = Meta(db, table);
            if (m == null) continue;
            res.Db = db;
            var built = BuildWhere(m, k, db);
            if (built == null) { res.Note = "无可用关联键"; return res; }
            try
            {
                using var cn = DbxStore.Open(ci, pw, db);
                using var cmd = cn.CreateCommand();
                var cols = PickCols(m, table);
                res.Cols = cols;
                var names = string.Join(",", cols.Select(c => "`" + c.Name + "`"));
                cmd.CommandText = $"select {names} from `{db}`.`{table}` where {built.Value.Sql} limit {Math.Max(1, Math.Min(limit, 500))}";
                foreach (var kv in built.Value.Params) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var row = new List<string>();
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        var v = r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i)) ?? "";
                        if (v.Length > 4000) { v = v.Substring(0, 4000) + "…(已截断)"; res.Truncated = true; }
                        row.Add(v);
                    }
                    res.Rows.Add(row);
                }
                if (res.Rows.Count > 0) return res;
            }
            catch (Exception ex) { res.Note = ex.Message.Split('\n')[0]; _log($"detail {db}.{table} failed: {res.Note}"); }
        }
        return res;
    }

    /// <summary>账户主档清单（含余额补充里的冻结/控制金额）。</summary>
    public List<Dictionary<string, string>> Accounts(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, Keys k)
    {
        var want = new[] { "lblty_acct_num", "cust_acct_num", "acct_nm", "prod_code", "ccy_code_num", "acct_ste",
            "dept_catg", "prod_blgd_obj", "acct_clasf", "acct_attr", "cur_acct_bal", "affr_bal", "last_dy_acct_bal",
            "dept_prd", "open_acct_dt", "matu_dt", "acct_blgd_org", "open_acct_org", "open_acct_tlr_num",
            "virt_real_acct", "stlmt_acct_flg", "aprvl_filg_flg", "lgl_pern_code" };
        var wantBal = new[] { "lblty_acct_num", "acmld_frz_amt", "ctrl_amt", "wait_draw_int", "mntnc_dt", "mntnc_tlr" };
        var outRows = new List<Dictionary<string, string>>();
        foreach (var db in dbs)
        {
            var m = Meta(db, "kdpa_acct_info");
            if (m == null) continue;
            try
            {
                using var cn = DbxStore.Open(ci, pw, db);
                var cols = want.Where(c => m.Has(c)).ToList();
                if (cols.Count == 0) continue;
                using var cmd = cn.CreateCommand();
                cmd.CommandText = $"select {string.Join(",", cols.Select(c => "`" + c + "`"))} from `{db}`.kdpa_acct_info " +
                                  $"where cust_num={Pv(db, "kdpa_acct_info", "cust_num", "@k0")}" +
                                  (m.Has("rec_ste") && _cfg.UseRecSte ? " and rec_ste='0'" : "") + " order by lblty_acct_num";
                if (m.Has("cust_num")) cmd.Parameters.AddWithValue("@k0", k.CustNum);
                var mine = new List<Dictionary<string, string>>();
                using (var r = cmd.ExecuteReader())          // reader 用完立即释放，否则同一连接上再开命令会报 "connection already in use"
                {
                    while (r.Read())
                    {
                        var d = new Dictionary<string, string>();
                        for (int i = 0; i < r.FieldCount; i++) d[cols[i]] = r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i)) ?? "";
                        d["_db"] = db;
                        mine.Add(d);
                    }
                }
                outRows.AddRange(mine);
                // 余额补充：累计冻结/控制金额
                var bm = Meta(db, "kdpa_acct_bal_info");
                if (bm != null && mine.Count > 0 && bm.Has("lblty_acct_num"))
                {
                    var accs = mine.Where(x => x.ContainsKey("lblty_acct_num")).Select(x => x["lblty_acct_num"]).Distinct().ToList();
                    var bcols = wantBal.Where(c => bm.Has(c)).ToList();
                    using var cmd2 = cn.CreateCommand();
                    cmd2.CommandText = $"select {string.Join(",", bcols.Select(c => "`" + c + "`"))} from `{db}`.kdpa_acct_bal_info " +
                                       $"where lblty_acct_num in ({string.Join(",", accs.Select((_, i) => "@k" + i))})" +
                                       (bm.Has("rec_ste") && _cfg.UseRecSte ? " and rec_ste='0'" : "");
                    AddParams(cmd2, accs, db, "kdpa_acct_bal_info", "lblty_acct_num");
                    using (var r2 = cmd2.ExecuteReader())
                    {
                        while (r2.Read())
                        {
                            var acc = Convert.ToString(r2.GetValue(0)) ?? "";
                            var row = mine.FirstOrDefault(x => x.GetValueOrDefault("lblty_acct_num") == acc);
                            if (row == null) continue;
                            for (int i = 1; i < r2.FieldCount; i++) row[bcols[i]] = r2.IsDBNull(i) ? "" : Convert.ToString(r2.GetValue(i)) ?? "";
                        }
                    }
                }
                // 对公账户的关键信息（账户信息补充表）
                var sm = Meta(db, "kdpa_acct_info_splmty");
                var smCols = new[] { "basic_acct_acct_num", "basic_acct_open_acct_bank_nm", "basic_acct_open_acct_lics_num",
                                     "temp_spec_acct_lics_num", "cheq_acct_flg", "anul_inspct_ste", "enabl_dt", "open_acct_quick_flg" };
                if (sm != null && mine.Count > 0 && sm.Has("lblty_acct_num") && smCols.Any(sm.Has))
                {
                    var accs = mine.Select(x => x.GetValueOrDefault("lblty_acct_num", "")).Where(x => x.Length > 0).Distinct().ToList();
                    var scols = smCols.Where(sm.Has).ToList();
                    using var cmd3 = cn.CreateCommand();
                    cmd3.CommandText = $"select lblty_acct_num,{string.Join(",", scols.Select(c => "`" + c + "`"))} from `{db}`.kdpa_acct_info_splmty " +
                                       $"where lblty_acct_num in ({string.Join(",", accs.Select((_, i) => "@s" + i))})" +
                                       (sm.Has("rec_ste") && _cfg.UseRecSte ? " and rec_ste='0'" : "");
                    for (int i = 0; i < accs.Count; i++) cmd3.Parameters.AddWithValue("@s" + i, accs[i]);
                    using (var r3 = cmd3.ExecuteReader())
                    {
                        while (r3.Read())
                        {
                            var acc = Convert.ToString(r3.GetValue(0)) ?? "";
                            var row = mine.FirstOrDefault(x => x.GetValueOrDefault("lblty_acct_num") == acc);
                            if (row == null) continue;
                            for (int i = 1; i < r3.FieldCount; i++) row[scols[i - 1]] = r3.IsDBNull(i) ? "" : Convert.ToString(r3.GetValue(i)) ?? "";
                        }
                    }
                }
            }
            catch (Exception ex) { _log($"accounts {db} failed: {ex.Message.Split('\n')[0]}"); }
        }
        return outRows;
    }

    /// <summary>对公客户信息（kcfb_corp_info 全字段）。</summary>
    public DetailResult CorpInfo(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, Keys k)
        => Details(ci, pw, dbs, k, "kcfb_corp_info", 1);

    /* ------------------------- 业务视角：账户主档 ------------------------- */

    public sealed class KeyField
    {
        public string Label = "", Value = "", Kind = "text";
        public string Code = "";      // 原始代码（翻译过时一并带出，方便开发对照）
    }

    public sealed class AcctView
    {
        public string Db = "";
        public string LbltyAcctNum = "", CustAcctNum = "", AcctNm = "", ProdCode = "", ProdNm = "";
        public string SteText = "", CcyText = "", TypeText = "", IsCorpText = "";
        public string BalText = "", AvlText = "", LastDyBalText = "", FrzText = "", CtrlText = "", WaitIntText = "";
        public List<KeyField> Key = new();   // 业务关键字段（已翻译枚举）
        public Dictionary<string, string> Raw = new();
    }

    /// <summary>账户主档（业务视角）：关键字段 + 枚举中文 + 余额/冻结等，供界面直接展示。</summary>
    public List<AcctView> AccountViews(DbxStore.ConnectionInfo ci, string pw, List<string> dbs, Keys k)
    {
        var raw = Accounts(ci, pw, dbs, k);
        var list = new List<AcctView>();
        foreach (var a in raw)
        {
            var db = a.GetValueOrDefault("_db", "");
            if (db.Length == 0) continue;
            string G(string c) => a.TryGetValue(c, out var v) ? v : "";
            string Lbl(string c, string v)   // 用列注释里的枚举说明翻译取值
            {
                var t = EnumLabel(db, "kdpa_acct_info", c, v);
                return t.Length > 0 ? t : v;
            }
            var v = new AcctView
            {
                Db = db,
                LbltyAcctNum = G("lblty_acct_num"), CustAcctNum = G("cust_acct_num"), AcctNm = G("acct_nm"),
                ProdCode = G("prod_code"), ProdNm = ProdName(db, G("prod_code")),
                SteText = Lbl("acct_ste", G("acct_ste")),
                CcyText = CcyTextOf(db, G("ccy_code_num")),
                TypeText = Lbl("dept_catg", G("dept_catg")),
                IsCorpText = G("prod_blgd_obj") == "2" ? "对公" : (G("prod_blgd_obj") == "1" ? "对私" : ""),
                Raw = a,
            };
            v.BalText = G("cur_acct_bal"); v.AvlText = G("affr_bal"); v.LastDyBalText = G("last_dy_acct_bal");
            v.FrzText = G("acmld_frz_amt"); v.CtrlText = G("ctrl_amt"); v.WaitIntText = G("wait_draw_int");
            void Add(string label, string col, string kind = "text")
            {
                var val = G(col);
                if (val.Length == 0) return;
                var txt = EnumLabel(db, "kdpa_acct_info", col, val);
                v.Key.Add(new KeyField { Label = label, Value = txt.Length > 0 ? txt : val, Kind = kind, Code = txt.Length > 0 ? val : "" });
            }
            Add("客户账号", "cust_acct_num", "mono");
            Add("账户名称", "acct_nm");
            Add("存款种类", "dept_catg");
            Add("账户分类", "acct_clasf");
            Add("账户属性", "acct_attr");
            Add("核准备案", "aprvl_filg_flg");
            Add("结算账户", "stlmt_acct_flg");
            Add("钞汇标志", "acct_cash_rmtc_flg");
            Add("产品类型", "lblty_prod_tp");
            Add("虚实账户", "virt_real_acct");
            Add("利息支付", "int_pymt_way");
            Add("起息方式", "strt_int_caln_way");
            Add("存期", "dept_prd", "mono");
            Add("开户日期", "open_acct_dt", "date");
            Add("到期日期", "matu_dt", "date");
            Add("销户日期", "cncl_acct_dt", "date");
            Add("账户归属机构", "acct_blgd_org", "mono");
            Add("开户机构", "open_acct_org", "mono");
            Add("开户柜员", "open_acct_tlr_num", "mono");
            Add("开户渠道", "open_acct_chnl");
            Add("最后业务日期", "last_busi_dt", "date");
            Add("首次存入日期", "first_dept_dt", "date");
            Add("账户有效期", "acct_vld_prd", "mono");
            Add("外管账户性质", "fx_mgmt_acct_charic");
            // 对公账户的关键信息（账户信息补充表里的基本户/支票户/年检）
            if (G("prod_blgd_obj") == "2")
                foreach (var c in new[] { "basic_acct_acct_num", "basic_acct_open_acct_bank_nm", "basic_acct_open_acct_lics_num",
                                           "temp_spec_acct_lics_num", "cheq_acct_flg", "anul_inspct_ste", "enabl_dt" })
                {
                    if (!a.TryGetValue(c, out var val) || val.Length == 0) continue;
                    var lab = Meta(db, "kdpa_acct_info_splmty")?.Get(c)?.Short ?? c;
                    var txt = EnumLabel(db, "kdpa_acct_info_splmty", c, val);
                    v.Key.Add(new KeyField { Label = "对公 · " + lab, Value = txt.Length > 0 ? txt : val });
                }
            list.Add(v);
        }
        return list;
    }

    /// <summary>列注释里常写成「代码(0-含义,1-含义)」，据此把取值翻成中文（数据驱动，不写死字典）。</summary>
    readonly ConcurrentDictionary<string, Dictionary<string, string>> _enumCache = new();

    public string EnumLabel(string db, string table, string col, string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var key = db + "|" + table + "|" + col;
        var map = _enumCache.GetOrAdd(key, _ =>
        {
            var m = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cm = Meta(db, table)?.Get(col)?.Cn ?? "";
            int a = cm.IndexOfAny(new[] { '(', '（' });
            int b = cm.LastIndexOfAny(new[] { ')', '）' });
            var body = (a >= 0 && b > a) ? cm.Substring(a + 1, b - a - 1) : "";
            if (body.Length == 0) return m;
            foreach (System.Text.RegularExpressions.Match mm in System.Text.RegularExpressions.Regex.Matches(
                         body, @"([0-9A-Za-z]{1,8})\s*[-－]\s*([^,，、;；)）]+)"))
                m[mm.Groups[1].Value.Trim()] = mm.Groups[2].Value.Trim();
            return m;
        });
        return map.TryGetValue(value, out var t) ? t : "";
    }

    string CcyTextOf(string db, string code)
    {
        var t = EnumLabel(db, "kdpa_acct_info", "ccy_code_num", code);
        if (t.Length > 0) return t;
        return code switch { "156" => "人民币", "840" => "美元", "978" => "欧元", "344" => "港币", "392" => "日元", "826" => "英镑", _ => code };
    }

    readonly ConcurrentDictionary<string, string> _prodCache = new();

    string ProdName(string db, string prodCode)
    {
        if (prodCode.Length == 0) return "";
        var key = db + "|" + prodCode;
        if (_prodCache.TryGetValue(key, out var c)) return c;
        string name = "";
        foreach (var col in new[] { "prod_nm", "prod_name" })      // 不依赖元数据（表/列名在不同版本里可能不同）
        {
            try
            {
                using var cn = DbxStore.Open(CurCi!, CurPw!, db);
                using var cmd = cn.CreateCommand();
                cmd.CommandText = $"select `{col}` from `{db}`.kdpf_prod_info where prod_code={Pv(db, "kdpf_prod_info", "prod_code", "@p")} limit 1";
                cmd.Parameters.AddWithValue("@p", prodCode);
                var o = cmd.ExecuteScalar();
                if (o != null && o != DBNull.Value) { name = Convert.ToString(o) ?? ""; break; }
            }
            catch { }
        }
        _prodCache[key] = name;
        return name;
    }

    public DbxStore.ConnectionInfo? CurCi;
    public string? CurPw;

    /* ------------------------- SQL 构造 ------------------------- */

    readonly ConcurrentDictionary<string, string> _collCache = new();

    /// <summary>参数占位符带目标列排序规则：列侧不动（走索引），只把参数侧转成列的排序规则。</summary>
    string Pv(string db, string table, string col, string param)
    {
        string cl = "utf8mb4_general_ci";
        if (_collCache.TryGetValue(db + "|" + table + "|" + col, out var cached) && !string.IsNullOrEmpty(cached)) cl = cached;
        string cs = cl.StartsWith("utf8mb3") ? "utf8mb3" : "utf8mb4";
        return $"CONVERT({param} USING {cs}) COLLATE {cl}";
    }

    /// <summary>拼 WHERE：按表里实际存在的键列挑一个（负债账号 &gt; 客户账号 &gt; 客户号 &gt; 合约号）。
    /// prefix 用于把多张表的参数区分开（批量 UNION ALL 时同一语句里参数名不能重复）。</summary>
    (string Sql, List<KeyValuePair<string, object>> Params)? BuildWhere(TblMeta m, Keys k, string db, string prefix = "")
    {
        string? col = null; List<string> vals = new();
        foreach (var c in new[] { "lblty_acct_num", "cust_acct_num", "cust_num", "ctrct_num" })
        {
            if (!m.Has(c)) continue;
            var v = c switch
            {
                "lblty_acct_num" => k.LbltyAccts,
                "cust_acct_num" => k.CustAccts,
                "cust_num" => k.CustNum.Length > 0 ? new List<string> { k.CustNum } : new List<string>(),
                _ => k.Ctrcts,
            };
            if (v.Count == 0) continue;
            col = c; vals = v; break;
        }
        if (col == null) return null;
        int n = Math.Min(vals.Count, 200);
        var ps = new List<KeyValuePair<string, object>>();
        var parts = new List<string>();
        for (int i = 0; i < n; i++)
        {
            parts.Add(Pv(db, m.Table, col, "@" + prefix + "k" + i));
            ps.Add(new KeyValuePair<string, object>("@" + prefix + "k" + i, vals[i]));
        }
        string where = $"`{col}` in ({string.Join(",", parts)})";
        if (m.Has("rec_ste") && _cfg.UseRecSte) where += " and rec_ste='0'";
        if (m.Has("lgl_pern_code") && _cfg.LglPernCode.Trim().Length > 0)
        {
            where += $" and lgl_pern_code = {Pv(db, m.Table, "lgl_pern_code", "@" + prefix + "lgl")}";
            ps.Add(new KeyValuePair<string, object>("@" + prefix + "lgl", _cfg.LglPernCode.Trim()));
        }
        return (where, ps);
    }

    List<ColMeta> PickCols(TblMeta m, string table)
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "lgl_pern_code", "rec_ste", "tmstp", "glbl_affr_rung_num", "affr_ste_upd_num", "dtbs_tmstp" };
        var cols = m.Cols.Values.Where(c => !skip.Contains(c.Name)).OrderBy(c => c.Ordinal).ToList();
        var first = cols.FirstOrDefault(c => c.Name.Equals("lblty_acct_num", StringComparison.OrdinalIgnoreCase))
                    ?? cols.FirstOrDefault(c => c.Name.Equals("cust_acct_num", StringComparison.OrdinalIgnoreCase));
        var rest = cols.Where(c => c != first).ToList();
        var pick = new List<ColMeta>();
        if (first != null) pick.Add(first);
        pick.AddRange(cols.Where(c => c != first).Take(30 - pick.Count));   // 取到 30 列，界面默认只显示前 8 列，可切换看全部
        return pick;
    }

    /* ------------------------- 小工具 ------------------------- */

    static string? Scalar(MySqlConnection cn, string sql, params object[] ps)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < ps.Length; i++) cmd.Parameters.AddWithValue("@k" + i, ps[i]);
        var o = cmd.ExecuteScalar();
        return o == null || o == DBNull.Value ? null : Convert.ToString(o);
    }

    static void ReadInto(MySqlConnection cn, string sql, string v, List<string> into)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@k0", v);
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (!r.IsDBNull(0)) into.Add(r.GetString(0));
    }

    static void ReadIntoMulti(MySqlConnection cn, string sql, List<string> vals, List<string> into)
    {
        int n = Math.Min(vals.Count, 200);
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql.Replace("{IN}", string.Join(",", Enumerable.Range(0, n).Select(i => "@k" + i)));
        for (int i = 0; i < n; i++) cmd.Parameters.AddWithValue("@k" + i, vals[i]);
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (!r.IsDBNull(0)) into.Add(r.GetString(0));
    }

    static void AddParams(MySqlCommand cmd, List<string> vals, string db, string table, string col)
    {
        for (int i = 0; i < vals.Count && i < 200; i++) cmd.Parameters.AddWithValue("@k" + i, vals[i]);
    }

    string? InList(string db, string table, string col, List<string> vals)
        => vals.Count == 0 ? null : string.Join(",", vals.Take(200).Select((_, i) => "@k" + i));

    bool HasColumn(string db, string table, string col)
    {
        var m = Meta(db, table);
        return m != null && m.Has(col);
    }
}
