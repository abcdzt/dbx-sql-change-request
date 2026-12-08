using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MySqlConnector;

namespace SqlChangeRequest.TraceTools;

/// <summary>
/// 按交易流水号把一笔联机交易的运行过程查出来：接入日志 → 步骤链 → 路由/配置 → 实现类源码 → 业务落账。
/// 所有 SQL 都是参数化的；每次查询都记进 Queries（报告里的“证据”一节）。
/// </summary>
public sealed class Analyzer
{
    readonly DbxStore _dbx;
    readonly Settings _set;
    readonly SourceIndex _src;
    readonly Action<string> _log;

    MySqlConnection? _cn;
    Analysis _a = new();
    List<TablePlanEntry> _plan = new();
    Dictionary<string, List<string>> _tablesByDb = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, List<DbRow>> _invokeCache = new(StringComparer.Ordinal);
    List<string> _candidates = new();
    bool _trace;          // 本次是否解析代码流程
    bool _scanAll;        // 本次是否全库扫描（不勾库时才算全库；勾了库就只查勾的）   // 本次分析是否解析代码流程
    DbRow? _main;  // 主接入记录（交易级那条）

    public Analyzer(DbxStore dbx, Settings set, SourceIndex src, Action<string> log)
    {
        _dbx = dbx; _set = set; _src = src; _log = log;
    }

    /// <summary>
    /// 直接给连接与口令（搬进 sqlcr 后只有这一条路：目标由 sqlcr「环境管理」解析出
    /// host/port/user/password，引擎不再读 DBX 连接库）。
    /// </summary>
    public Analysis Run(DbxStore.ConnectionInfo ci, string pw, string rawInput, List<string> userDbs, bool traceCode, int maxSteps, bool? scanAll = null)
    {
        var swAll = Stopwatch.StartNew();
        _trace = traceCode;
        _scanAll = scanAll ?? _set.ScanAllDatabases;      // 本次是否解析代码流程：结论文案要用它，而不是配置里的默认值
        _a = new Analysis { StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), RunId = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) };
        _plan = _set.Tables.Where(t => t.Enabled && !string.IsNullOrWhiteSpace(t.Table)).ToList();
        if (_plan.Count == 0) _plan = Settings.DefaultTables();
        _a.TablePlan = _plan;
        _a.CodeTrace = traceCode;

        string input = (rawInput ?? "").Trim();
        _a.TransTrackNo = input;
        if (input.Length == 0) throw new InvalidOperationException("请先输入交易流水号");

        _a.ConnectionId = ci.Id;
        _a.ConnectionName = ci.Label;
        _a.Target = $"{ci.Host}:{(ci.Port <= 0 ? 3306 : ci.Port)}/{ci.Username}";
        _log($"analyze start run={_a.RunId} input={input} conn={ci.Label}");
        try
        {
            _cn = DbxStore.Open(ci, pw);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"连接「{ci.Label}」（{ci.Host}:{(ci.Port <= 0 ? 3306 : ci.Port)}）失败：{ex.Message.Split('\n')[0]}。" +
                "本机 DBX 里可能有几百条连接，先确认这条在当前网络能通（「① 数据源 → 测试环境连通」会逐个目标试）。");
        }

        LoadTableMap();
        _candidates = PickDatabases(userDbs);
        _a.Databases = userDbs.Count > 0 ? userDbs : _set.Databases;
        // 查不到也要把“查了哪几个库”带回界面（没找到时的提示要列出来）
        _a.DatabasesScanned = _candidates;
        _a.ScanAll = _scanAll && userDbs.Count == 0;

        var inLog = Plan(Roles.InLog);
        var runLog = Plan(Roles.RunLog);

        // ① 定位交易（先按交易跟踪号，再按业务流水号，最后按后缀模糊匹配）
        var entry = new List<DbRow>();
        if (inLog != null)
        {
            entry = LookupInLog(inLog, "trans_track_no", input);
            if (entry.Count == 0) entry = LookupInLog(inLog, "global_business_track_no", input);
            if (entry.Count == 0 && input.Length >= 8)
            {
                entry = LookupInLogLike(inLog, "trans_track_no", "%" + input);
                if (entry.Count > 0) _a.InputKind = "suffix-match";
            }
            _a.InputKind = _a.InputKind.Length > 0 ? _a.InputKind : (entry.Count > 0 ? "trans-track-no" : "");
        }
        _a.EntryRows = entry;
        if (entry.Count > 0)
        {
            // 主记录 = 交易级那条（同一流水号下各组件也会各记一行 in_log，取错会把组件耗时当交易耗时）
            var main = PickMain(entry);
            _a.TransTrackNo = S(main, "trans_track_no");
            var gbtn = S(main, "global_business_track_no");
            if (gbtn.Length == 0) gbtn = S(main, "service_call_seq_no");
            _a.Found = true;
            _a.Txn = Summarize(main, gbtn);
            _main = main;
            BuildTxnHeader();
            _a.DatabasesScanned = _candidates;

            // ② 同一业务流水号下的全部接入记录（含 D 模式的补偿/回滚记录）
            if (gbtn.Length > 0 && inLog != null)
                _a.InLogRows = SelectAcross(inLog, "global_business_track_no = @p0", new object?[] { gbtn }, 200);
            if (_a.InLogRows.Count == 0) _a.InLogRows = entry;

            // ③ 步骤链
            if (runLog != null)
            {
                var pairs = _a.InLogRows.Select(r => (r.Db, S(r, "trans_track_no"))).Where(p => p.Item2.Length > 0).Distinct().ToList();
                foreach (var (db, ttn) in pairs)
                {
                    var rows = Select(db, runLog.Table, "trans_track_no = @p0", new object?[] { ttn }, maxSteps, "step_no");
                    _a.RunLogRows.AddRange(rows);
                }
                if (_a.RunLogRows.Count == 0 && _a.TransTrackNo.Length > 0)
                    _a.RunLogRows = SelectAcross(runLog, "trans_track_no = @p0", new object?[] { _a.TransTrackNo }, maxSteps, "step_no");
                BuildSteps();
            }

            // ④ 逐步骤补配置（服务登记 / 调用定义 / 实现类）
            EnrichSteps(traceCode);

            // ⑤ 流程节点视图（flowtrans.xml）
            if (traceCode) BuildFlow();

            // ⑥ 业务层落账核对 + 同交易码对照
            BuildBiz();
            FillTxnCodes();
            FillOutcome();
            BuildBizMatch();

            // ⑦ 报文子表登记情况 + 服务登记表统计
            ProbeSubTables();
            BuildRegistryStats();

            // ⑧ 记录信息表（列名 + 含义 + 本交易取值）
            BuildTableDocs();

            // ⑨ 结论
            Findings();
        }
        else
        {
            _a.Warnings.Add($"在 {_candidates.Count} 个库的 {inLog?.Table ?? "tb_online_in_log"} 里没找到流水号 {input}（按交易跟踪号、业务流水号、后缀都试过）。");
            _a.Findings.Add(new Finding
            {
                Level = "error",
                Title = "没找到这笔交易",
                Detail = "确认流水号是否完整（形如 HEXIN20260805dept202504381786174603），以及交易是否落在当前连接指向的这套环境里；也可以把扫描范围从“全部库”改小到具体库后重试。",
                Evidence = new List<string> { $"扫描库数：{_candidates.Count}", $"扫描的库：{string.Join("、", _candidates.Take(12))}{( _candidates.Count > 12 ? " …" : "")}" },
            });
        }

        _a.ElapsedMs = swAll.ElapsedMilliseconds;
        _a.Stats["库数"] = _candidates.Count.ToString();
        _a.Stats["步骤数"] = _a.Steps.Count.ToString();
        _a.Stats["失败步骤"] = _a.Steps.Count(s => s.Failed).ToString();
        _a.Stats["SQL 次数"] = _a.Queries.Count.ToString();
        _a.Stats["SQL 总耗时"] = _a.Queries.Sum(q => q.Ms) + " ms";
        _a.Stats["分析耗时"] = _a.ElapsedMs + " ms";
        _a.SourceNote = _src.Note;
        try { _cn?.Dispose(); } catch { }
        _cn = null;
        _log($"analyze done run={_a.RunId} found={_a.Found} steps={_a.Steps.Count} ms={_a.ElapsedMs}");
        return _a;
    }

    // ===================== 交易概要 · 登记统计 · 业务日志匹配（报告里“概要 / 五 / 六 / 七”节的数据） =====================

    /// <summary>同一流水号在 in_log 里会有多条（交易级 + 各组件级），主记录优先取交易级那条，取错会把组件耗时当成交易耗时。</summary>
    static DbRow PickMain(List<DbRow> rows)
    {
        var txn = rows.Where(r => !S(r, "internal_service_code").Contains('.')
                               && !S(r, "external_service_code").Contains("rollback", StringComparison.OrdinalIgnoreCase)).ToList();
        if (txn.Count > 0) return txn.OrderByDescending(r => I(r, "elapsed_time")).First();
        var nr = rows.Where(r => !S(r, "external_service_code").Contains("rollback", StringComparison.OrdinalIgnoreCase)).ToList();
        return (nr.Count > 0 ? nr : rows).OrderByDescending(r => I(r, "elapsed_time")).First();
    }

    /// <summary>20260805152732336 → 2026-08-05 15:27:32.336</summary>
    static string FmtTime(string? raw, string fallback)
    {
        var d = (raw ?? "").Trim();
        if (d.Length >= 15 && d.All(char.IsDigit))
        {
            var s = $"{d.Substring(0, 4)}-{d.Substring(4, 2)}-{d.Substring(6, 2)} {d.Substring(8, 2)}:{d.Substring(10, 2)}:{d.Substring(12, 2)}";
            if (d.Length >= 17) s += "." + d.Substring(14, 3);
            return s;
        }
        if (d.Length >= 19 && d[4] == '-') return d;
        return fallback;
    }

    static string AddMs(string time, long ms) =>
        DateTime.TryParse(time, out var dt) ? dt.AddMilliseconds(ms).ToString("yyyy-MM-dd HH:mm:ss.fff") : "";

    static string BS(BizRow b, string k) => b.V.TryGetValue(k, out var v) && v != null ? (Convert.ToString(v) ?? "") : "";

    /// <summary>在报文 JSON 里按 key 找值（commReq / sys 两层嵌套，深度上限 4）。</summary>
    static string Peek(string json, string key)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 3_000_000) return "";
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            var v = Find(node, key, 0);
            return v == null ? "" : (v.ToString() ?? "");
        }
        catch { return ""; }
    }

    static System.Text.Json.Nodes.JsonNode? Find(System.Text.Json.Nodes.JsonNode? n, string key, int depth)
    {
        if (n == null || depth > 4) return null;
        if (n is System.Text.Json.Nodes.JsonObject o)
        {
            if (o.TryGetPropertyValue(key, out var v) && v is not System.Text.Json.Nodes.JsonObject && v is not System.Text.Json.Nodes.JsonArray) return v;
            foreach (var kv in o) { var r = Find(kv.Value, key, depth + 1); if (r != null) return r; }
        }
        else if (n is System.Text.Json.Nodes.JsonArray arr)
            foreach (var x in arr) { var r = Find(x, key, depth + 1); if (r != null) return r; }
        return null;
    }

    /// <summary>交易自己的服务登记行（按外部/内部服务码找，优先 T 流程交易类型）+ 发生时间。</summary>
    void BuildTxnHeader()
    {
        var t = _a.Txn;
        if (_main != null)
        {
            t.ZoneId = S(_main, "zone_id");
            t.DataCenterId = S(_main, "data_center_id");
            t.CreateTime = S(_main, "create_time");
            t.TxnTime = FmtTime(S(_main, "trans_reception_time"), t.CreateTime);
            if (t.ElapsedMs is long ms && ms > 0) t.TxnEndTime = AddMs(t.TxnTime, ms);
        }
        var reg = Plan(Roles.ServiceIn);
        if (reg != null && t.ExternalServiceCode.Length > 0)
        {
            foreach (var db in _candidates)
            {
                if (!HasTable(db, reg.Table)) continue;
                var rows = Select(db, reg.Table, "external_service_code = @p0 or internal_service_code = @p1",
                                  new object?[] { t.ExternalServiceCode, t.TransCode }, 8, "");
                if (rows.Count == 0) continue;
                var pick = rows.FirstOrDefault(r => S(r, "service_category") == "T") ?? rows[0];
                t.RegistryDb = db;
                t.RegistryId = S(pick, "id");
                t.TxnMode = S(pick, "txn_mode");
                t.TxnModeText = Decode.Plain("txn_mode", S(pick, "txn_mode"));
                t.ConfirmFailStrategy = S(pick, "confirm_fail_strategy");
                t.ConfirmStrategy = S(pick, "confirm_strategy");
                t.ServiceCategory = S(pick, "service_category");
                t.FunctionDesc = S(pick, "function_desc");
                break;
            }
        }
    }

    /// <summary>核心交易码 / 渠道交易码 / 交易名称：run_log 的 busi_additional_data 报文头里最全，其次核心日志。</summary>
    void FillTxnCodes()
    {
        var t = _a.Txn;
        if (t.TxnName.Length == 0) t.TxnName = t.FunctionDesc;
        var row = _a.RunLogRows.FirstOrDefault(r => S(r, "busi_additional_data").Contains("\"txn_code\""));
        if (row != null)
        {
            string d = S(row, "busi_additional_data");
            if (t.TxnCodeCore.Length == 0) t.TxnCodeCore = Peek(d, "txn_code");
            if (t.ThirdPartyTxnCode.Length == 0) t.ThirdPartyTxnCode = Peek(d, "third_party_txn_code");
            if (t.TxnName.Length == 0) t.TxnName = Peek(d, "txn_nm");
        }
        if (t.TxnCodeCore.Length == 0 || t.TxnName.Length == 0)
            foreach (var b in _a.BizRows)
            {
                if (t.TxnCodeCore.Length == 0) t.TxnCodeCore = BS(b, "txn_code");
                if (t.ThirdPartyTxnCode.Length == 0) t.ThirdPartyTxnCode = BS(b, "third_party_txn_code");
                if (t.TxnName.Length == 0) t.TxnName = BS(b, "third_party_txn_nm");
                if (t.TxnCodeCore.Length > 0 && t.TxnName.Length > 0) break;
            }
        if (t.TxnCodeCore.Length == 0) t.TxnCodeCore = t.TransCode.TrimStart('/');
    }

    /// <summary>结局类概要：首断点、核心留痕行数、结束时间。</summary>
    void FillOutcome()
    {
        var t = _a.Txn;
        var brk = _a.Steps.FirstOrDefault(s => s.Failed);
        t.BreakStep = brk == null ? "" : $"第 {brk.StepNo} 步 · {brk.ServiceCode}（{brk.TargetSystemId}）";
        t.KapbRows = _a.BizRows.Count;
        if (t.TxnEndTime.Length == 0 && t.ElapsedMs is long ms && ms > 0) t.TxnEndTime = AddMs(t.TxnTime, ms);
    }

    /// <summary>分组统计（三段式：维度、取值、计数）。</summary>
    List<(string a, string b, long c)> Agg(string db, string sql, object?[] ps)
    {
        var res = new List<(string, string, long)>();
        var sw = Stopwatch.StartNew();
        try
        {
            using var cmd = _cn!.CreateCommand();
            cmd.CommandText = sql;
            for (int i = 0; i < ps.Length; i++) cmd.Parameters.AddWithValue("@p" + i, ps[i] ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                res.Add((r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0)) ?? "",
                         r.IsDBNull(1) ? "" : Convert.ToString(r.GetValue(1)) ?? "",
                         r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2))));
        }
        catch (Exception ex) { _a.Warnings.Add($"{db} 统计失败：{ex.Message}"); }
        sw.Stop();
        _a.Queries.Add(new QueryLog { Db = db, Sql = sql, Ms = sw.ElapsedMilliseconds, Rows = res.Count });
        return res;
    }

    long Scalar(string db, string sql, object?[] ps)
    {
        var sw = Stopwatch.StartNew();
        long n = 0;
        try
        {
            using var cmd = _cn!.CreateCommand();
            cmd.CommandText = sql;
            for (int i = 0; i < ps.Length; i++) cmd.Parameters.AddWithValue("@p" + i, ps[i] ?? DBNull.Value);
            var o = cmd.ExecuteScalar();
            if (o != null && o != DBNull.Value) n = Convert.ToInt64(o);
        }
        catch (Exception ex) { _a.Warnings.Add($"{db} 计数失败：{ex.Message}"); }
        sw.Stop();
        _a.Queries.Add(new QueryLog { Db = db, Sql = sql, Ms = sw.ElapsedMilliseconds, Rows = (int)Math.Min(n, int.MaxValue) });
        return n;
    }

    /// <summary>核心业务日志按“业务流水号”对齐 APS 日志：glbl_rung_num 与 rqst_rung_num 任一命中即算留痕。</summary>
    long BizCount(string db, string table, List<string> vals)
    {
        var v = vals.Where(x => x.Length > 0).Take(30).ToList();
        if (v.Count == 0) return 0;
        string ph1 = string.Join(",", v.Select((_, i) => "@p" + i));
        string ph2 = string.Join(",", v.Select((_, i) => "@p" + (v.Count + i)));
        var ps = v.Cast<object?>().ToList();
        ps.AddRange(v.Cast<object?>());
        var sql = $"select count(*) from {Fq(db, table)} where glbl_rung_num in ({ph1}) or rqst_rung_num in ({ph2})";
        return Scalar(db, sql, ps.ToArray());
    }

    /// <summary>核心业务日志的对齐键：优先后端业务流水号 global_business_track_no。</summary>
    static string BizKey(DbRow r)
    {
        var g = S(r, "global_business_track_no");
        return g.Length > 0 ? g : S(r, "trans_track_no");
    }

    /// <summary>run_log 一行是否算失败（与 BuildSteps 同一口径）。</summary>
    static bool RowFailed(DbRow r)
    {
        string c = S(r, "response_code"), i = S(r, "response_info");
        if (c.Length > 0 && c != "000000") return true;
        return i.Length > 0 && i != "交易成功" && i != "成功";
    }

    /// <summary>服务登记表在本套环境里的规模与维度分布（严格只在扫描范围内查）。</summary>
    void BuildRegistryStats()
    {
        var reg = Plan(Roles.ServiceIn);
        if (reg == null) return;
        string[] dims = { "system_id", "application_name", "service_category", "txn_mode", "register_com_log_mode", "confirm_fail_strategy", "confirm_strategy" };
        foreach (var db in _candidates)
        {
            if (!HasTable(db, reg.Table)) continue;
            string tb = Fq(db, reg.Table);
            var bySys = Agg(db, $"select coalesce(system_id,'(空)'), '', count(*) from {tb} group by 1", new object?[0]);
            long n = bySys.Sum(x => x.c);
            if (n == 0) continue;
            _a.Registry.Add(new RegistryStat { Db = db, Rows = n, SystemIds = bySys.Select(x => x.a).ToList() });
            var parts = dims.Select(d => $"select '{d}', coalesce({d},'(空)'), count(*) from {tb} group by 2").ToList();
            foreach (var (dim, val, cnt) in Agg(db, string.Join(" union all ", parts), new object?[0]))
                _a.RegistryDist.Add(new DistRow { Dimension = dim, Value = val, ValueText = Decode.Show(dim, val), Count = cnt });
        }
    }

    /// <summary>同一交易码下“APS 日志 ↔ 核心业务日志”的匹配统计 + 一笔成功样本对照（报告“根因分析”的原料）。</summary>
    void BuildBizMatch()
    {
        var m = _a.BizMatch;
        var t = _a.Txn;
        var inLog = Plan(Roles.InLog);
        var biz = Plan(Roles.BizLog);
        m.TxnCode = t.TxnCodeCore.Length > 0 ? t.TxnCodeCore : t.TransCode.TrimStart('/');
        m.Partition = t.PartitionDate;
        if (inLog == null || !_a.Found || m.TxnCode.Length == 0) return;

        var dbs = _a.InLogRows.Select(r => r.Db).Distinct().ToList();
        string where = "(external_service_code = @p0 or internal_service_code = @p1 or external_service_code = @p2 or internal_service_code = @p3)";
        var ps = new List<object?> { t.ExternalServiceCode, t.TransCode, "/" + m.TxnCode, m.TxnCode };
        if (t.PartitionDate.Length > 0) { where += " and partition_date = @p4"; ps.Add(t.PartitionDate); }
        var parr = ps.ToArray();

        foreach (var db in dbs)
        {
            if (!HasTable(db, inLog.Table)) continue;
            foreach (var (st, _, c) in Agg(db, $"select coalesce(status,'(空)'), '', count(*) from {Fq(db, inLog.Table)} where {where} group by 1", parr))
            {
                m.Total += c;
                if (st == "01") m.Ok += c; else m.Fail += c;
            }
        }
        if (m.Total == 0) { m.Note = "同交易码、同分区没有可比对的其它交易。"; return; }

        var okT = new List<string>();
        var failT = new List<string>();
        foreach (var db in dbs)
        {
            if (!HasTable(db, inLog.Table)) continue;
            okT.AddRange(Select(db, inLog.Table, where + " and status = '01'", parr, 20, "create_time desc").Select(BizKey));
            failT.AddRange(Select(db, inLog.Table, where + " and (status is null or status <> '01')", parr, 20, "create_time desc").Select(BizKey));
        }
        okT = okT.Distinct().ToList();
        failT = failT.Distinct().ToList();
        if (biz != null)
            foreach (var db in _candidates)
            {
                if (!HasTable(db, biz.Table)) continue;
                m.OkMatched += BizCount(db, biz.Table, okT);
                m.FailMatched += BizCount(db, biz.Table, failT);
            }

        m.Note = $"{m.Partition} 分区、交易码 {m.TxnCode}：共 {m.Total} 笔（成功 {m.Ok} / 失败 {m.Fail}），核心业务日志命中 成功 {m.OkMatched} / 失败 {m.FailMatched}。";

        bool curFailed = _a.Steps.Any(s => s.Failed) || !t.Succeeded;
        m.SampleKind = curFailed ? "success" : "fail";
        var pool = curFailed ? okT : failT;
        var sampleTtn = pool.FirstOrDefault(x => x.Length > 0 && x != BizKey(_main ?? new DbRow()));
        if (sampleTtn == null) { m.Note += $" 同分区没有{(curFailed ? "成功" : "失败")}笔，做不了对照。"; return; }
        m.SampleTtn = sampleTtn;
        foreach (var db in dbs)
        {
            if (!HasTable(db, inLog.Table)) continue;
            var rows = Select(db, inLog.Table, "(trans_track_no = @p0 or global_business_track_no = @p0 or service_call_seq_no = @p0)", new object?[] { sampleTtn }, 5, "");
            if (rows.Count == 0) continue;
            m.SampleInLog = PickMain(rows);
            break;
        }
        var sampleTrans = m.SampleInLog == null ? sampleTtn : S(m.SampleInLog, "trans_track_no");
        if (m.SampleInLog != null)
        {
            m.SampleTime = FmtTime(S(m.SampleInLog, "trans_reception_time"), S(m.SampleInLog, "create_time"));
            var el = S(m.SampleInLog, "elapsed_time");
            m.SampleElapsed = el.Length > 0 ? el + "ms" : "";
        }
        var runLog = Plan(Roles.RunLog);
        foreach (var db in _candidates)
        {
            if (runLog != null && HasTable(db, runLog.Table))
                m.SampleRunLog.AddRange(Select(db, runLog.Table, "trans_track_no = @p0", new object?[] { sampleTrans }, 200, "step_no"));
            if (biz != null && m.SampleBiz == null && HasTable(db, biz.Table))
            {
                var rows = Select(db, biz.Table, "(glbl_rung_num = @p0 or rqst_rung_num = @p0 or glbl_rung_num = @p1 or rqst_rung_num = @p1)", new object?[] { sampleTtn, sampleTrans }, 5, "");
                if (rows.Count > 0) m.SampleBiz = new BizRow { Db = db, V = rows[0].V };
            }
        }
        m.SampleSteps = m.SampleRunLog.Select(r => I(r, "step_no")).Where(x => x > 0).Distinct().Count();

        // 关键步骤：谁失败就取谁的断点（本笔失败取本笔的，本笔成功取对照失败笔的）
        int keyStep = 0;
        if (curFailed) keyStep = (_a.Steps.FirstOrDefault(s => s.Failed) ?? _a.Steps.LastOrDefault())?.StepNo ?? 0;
        if (keyStep == 0) keyStep = m.SampleRunLog.Where(RowFailed).Select(r => I(r, "step_no")).DefaultIfEmpty(0).Min();
        if (keyStep == 0) keyStep = (_a.Steps.LastOrDefault()?.StepNo ?? 0);
        var curRow = _a.Steps.FirstOrDefault(s => s.StepNo == keyStep);
        var smpRow = m.SampleRunLog.FirstOrDefault(r => I(r, "step_no") == keyStep);
        string smpRoute = smpRow == null ? "" : S(smpRow, "route_mapping_element_info");
        string curRoute = curRow?.RouteRaw ?? "";
        string curTarget = curRow?.TargetSystemId ?? "", smpTarget = smpRow == null ? "(该笔无此步)" : S(smpRow, "target_system_id");
        string curOut = curRow?.Outbound == true ? "true" : "false", smpOut = smpRow == null ? "-" : (Peek(smpRoute, "outbound").Length > 0 ? Peek(smpRoute, "outbound") : "false");
        string curLocal = Peek(curRoute, "localInvokeFlag"), smpLocal = smpRow == null ? "-" : Peek(smpRoute, "localInvokeFlag");
        string curResp = ((curRow?.ResponseCode ?? "") + " " + (curRow?.ResponseInfo ?? "")).Trim();
        string smpResp = smpRow == null ? "-" : (S(smpRow, "response_code") + " " + S(smpRow, "response_info")).Trim();
        string curSteps = string.Join(",", _a.Steps.Select(s => s.StepNo));
        string smpSteps = string.Join(",", m.SampleRunLog.Select(r => I(r, "step_no")).Where(x => x > 0).Distinct().OrderBy(x => x));
        string curErr = (t.ResponseCode + " " + t.ResponseInfo).Trim();
        string smpErr = (S(m.SampleInLog, "response_code") + " " + S(m.SampleInLog, "response_info")).Trim();

        string[] failSide = curFailed
            ? new[] { curTarget, curOut, curLocal, curResp, curSteps, curErr }
            : new[] { smpTarget, smpOut, smpLocal, smpResp, smpSteps, smpErr };
        string[] okSide = curFailed
            ? new[] { smpTarget, smpOut, smpLocal, smpResp, smpSteps, smpErr }
            : new[] { curTarget, curOut, curLocal, curResp, curSteps, curErr };
        string fl = curFailed ? "本笔" : "对照笔", ol = curFailed ? "对照笔(成功)" : "本笔(成功)";
        string[] items = { $"step{keyStep} 目标系统 target_system_id", "外呼 outbound", "本地调用 localInvokeFlag",
                           $"step{keyStep} 响应", "执行的步骤号", "错误 / 响应信息" };
        for (int i = 0; i < items.Length; i++)
            m.Diff.Add(new DiffRow { Item = items[i], Fail = failSide[i].Length > 0 ? failSide[i] : "-", Ok = okSide[i].Length > 0 ? okSide[i] : "-" });
        m.Diff.Add(new DiffRow { Item = "核心业务日志留痕", Fail = (curFailed ? _a.BizRows.Count : (m.SampleBiz != null ? 1 : 0)) + " 行",
                                 Ok = (curFailed ? (m.SampleBiz != null ? 1 : 0) : _a.BizRows.Count) + " 行" });
        m.OutcomeNote = $"{fl} 失败 / {ol} 成功";
    }

    TablePlanEntry? Plan(string role) => _plan.FirstOrDefault(p => p.Role == role);
    static string Q(string id) => "`" + id.Replace("`", "") + "`";
    string Fq(string db, string table) => Q(db) + "." + Q(table);

    /// <summary>information_schema 里本套环境的表分布，用来决定扫哪些库、跳过不存在的表。</summary>
    void LoadTableMap()
    {
        var names = _plan.Select(p => p.Table).Distinct().ToList();
        var sql = "select table_schema, table_name from information_schema.tables where table_name in (" +
                  string.Join(",", names.Select((_, i) => "@p" + i)) + ")";
        var sw = Stopwatch.StartNew();
        int n = 0;
        try
        {
            using var cmd = _cn!.CreateCommand();
            cmd.CommandText = sql;
            for (int i = 0; i < names.Count; i++) cmd.Parameters.AddWithValue("@p" + i, names[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                n++;
                string db = r.GetString(0), tb = r.GetString(1);
                if (!_tablesByDb.TryGetValue(db, out var l)) _tablesByDb[db] = l = new List<string>();
                l.Add(tb);
            }
        }
        catch (Exception ex) { _a.Warnings.Add("读 information_schema 失败：" + ex.Message); }
        sw.Stop();
        _a.Queries.Add(new QueryLog { Db = "(information_schema)", Sql = sql, Ms = sw.ElapsedMilliseconds, Rows = n });
    }

    bool HasTable(string db, string table) =>
        _tablesByDb.TryGetValue(db, out var l) && l.Contains(table, StringComparer.OrdinalIgnoreCase);

    /// <summary>扫哪些库：勾了具体库就**只在勾的库里查**（不外扩）；没勾才按“所有含接入日志表的库”扫。</summary>
    List<string> PickDatabases(List<string> userDbs)
    {
        var inLog = Plan(Roles.InLog);
        var all = _tablesByDb.Keys.ToList();
        var res = new List<string>();
        void Add(string d) { if (!res.Contains(d, StringComparer.OrdinalIgnoreCase)) res.Add(d); }
        if (userDbs.Count > 0)
        {
            foreach (var d in userDbs) Add(d);
            _a.Stats["库范围"] = "按勾选的 " + res.Count + " 个库";
            return res.Take(80).ToList();
        }
        _a.Stats["库范围"] = _scanAll ? "全部含日志表的库（未勾选具体库）" : "设置里默认的库";
        if (_scanAll && inLog != null)
            foreach (var d in all.Where(d => HasTable(d, inLog.Table)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) Add(d);
        else if (!_scanAll && userDbs.Count == 0)
            foreach (var d in _set.Databases) Add(d);
        if (res.Count == 0 && inLog != null) foreach (var d in all) Add(d);
        return res.Take(80).ToList();
    }

    List<DbRow> LookupInLog(TablePlanEntry t, string column, string value)
    {
        var res = new List<DbRow>();
        foreach (var db in _candidates)
        {
            if (!HasTable(db, t.Table)) continue;
            res.AddRange(Select(db, t.Table, column + " = @p0", new object?[] { value }, 20, ""));
            if (res.Count > 0) break;   // 已经定位到，就不再扫其它库（同号重复的场景极少）
        }
        return res;
    }

    List<DbRow> LookupInLogLike(TablePlanEntry t, string column, string like)
    {
        var res = new List<DbRow>();
        foreach (var db in _candidates)
        {
            if (!HasTable(db, t.Table)) continue;
            res.AddRange(Select(db, t.Table, column + " like @p0", new object?[] { like }, 20, ""));
            if (res.Count > 0) break;
        }
        return res;
    }

    List<DbRow> SelectAcross(TablePlanEntry t, string where, object?[] ps, int limit, string order = "")
    {
        var res = new List<DbRow>();
        foreach (var db in _candidates)
            if (HasTable(db, t.Table)) res.AddRange(Select(db, t.Table, where, ps, limit, order));
        return res;
    }

    List<DbRow> Select(string db, string table, string where, object?[] ps, int limit, string order = "")
    {
        var list = new List<DbRow>();
        string sql = $"select * from {Fq(db, table)} where {where}" + (order.Length > 0 ? " order by " + order : "") + $" limit {limit}";
        var sw = Stopwatch.StartNew();
        string err = "";
        try
        {
            using var cmd = _cn!.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 40;
            for (int i = 0; i < ps.Length; i++) cmd.Parameters.AddWithValue("@p" + i, ps[i] ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            int nc = r.FieldCount;
            var names = new string[nc];
            for (int i = 0; i < nc; i++) names[i] = r.GetName(i);
            while (r.Read())
            {
                var row = new DbRow { Db = db, Table = table };
                for (int i = 0; i < nc; i++) row.V[names[i]] = Norm(r.IsDBNull(i) ? null : r.GetValue(i));
                list.Add(row);
            }
        }
        catch (Exception ex)
        {
            err = ex.Message.Split('\n')[0];
            _log($"sql failed [{db}.{table}]: {err} ({sql})");
        }
        sw.Stop();
        _a.Queries.Add(new QueryLog { Db = db, Sql = sql, Ms = sw.ElapsedMilliseconds, Rows = list.Count, Error = err });
        return list;
    }

    static object? Norm(object? v) => v switch
    {
        null => null,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss"),
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString(CultureInfo.InvariantCulture),
        byte[] b => "0x" + Convert.ToHexString(b, 0, Math.Min(b.Length, 32)),
        string s => Decode.Fix(s),
        _ => v,
    };

    static string S(DbRow? r, string col) => r != null && r.V.TryGetValue(col, out var v) && v != null ? Convert.ToString(v) ?? "" : "";
    static string S(DbRow r, string col, string def) { var s = S(r, col); return s.Length == 0 ? def : s; }
    static int I(DbRow? r, string col) { var s = S(r, col); return int.TryParse(s, out int n) ? n : 0; }

    TxnSummary Summarize(DbRow row, string gbtn)
    {
        string ext = S(row, "external_service_code");
        string code = ext.TrimStart('/');
        if (code.Length == 0) code = S(row, "internal_service_code");
        var t = new TxnSummary
        {
            TransTrackNo = S(row, "trans_track_no"),
            GlobalBusinessTrackNo = gbtn,
            SystemId = S(row, "system_id"),
            ApplicationName = S(row, "application_name"),
            ExternalServiceCode = ext,
            InternalServiceCode = S(row, "internal_service_code"),
            TransCode = code,
            ServiceTypeCode = S(row, "service_type_code"),
            ServiceTypeText = Decode.Plain("service_type_code", S(row, "service_type_code")),
            Status = S(row, "status"),
            StatusText = Decode.Plain("status", S(row, "status")),
            GlobalTxnStatus = S(row, "global_txn_status"),
            GlobalTxnStatusText = Decode.Plain("global_txn_status", S(row, "global_txn_status")),
            ResponseTypeCode = S(row, "response_type_code"),
            ResponseCode = S(row, "response_code"),
            ResponseInfo = S(row, "response_info"),
            PartitionDate = S(row, "partition_date"),
            TransReceptionTime = S(row, "trans_reception_time"),
            StartSystemId = S(row, "start_system_id"),
            SendSystemId = S(row, "send_system_id"),
            TargetSystemId = S(row, "target_system_id"),
            TxcExecutionStatus = Decode.Show("txc_execution_status", S(row, "txc_execution_status")),
            InstanceId = S(row, "instance_id"),
        };
        long el;
        if (long.TryParse(S(row, "elapsed_time"), out el)) t.ElapsedMs = el;
        t.Succeeded = t.Status == "01" && t.ResponseTypeCode != "02";
        t.Verdict = !t.Succeeded
            ? $"交易未正常结束（状态 {t.Status}）"
            : (t.ResponseCode == "000000" || t.ResponseCode.Length == 0 ? "交易正常结束且响应成功" : $"交易正常结束但响应码为 {t.ResponseCode}");
        return t;
    }

    void BuildSteps()
    {
        var list = new List<StepInfo>();
        var svc = Plan(Roles.ServiceIn);
        foreach (var r in _a.RunLogRows.OrderBy(x => I(x, "step_no")).ThenBy(x => S(x, "create_time")))
        {
            string code = S(r, "internal_service_code");
            string method = "", bundle = "";
            int dot = code.LastIndexOf('.');
            if (dot > 0) { bundle = code.Substring(0, dot); method = code.Substring(dot + 1); }
            var st = new StepInfo
            {
                Db = r.Db,
                StepNo = I(r, "step_no"),
                ServiceCode = code,
                Bundle = bundle,
                Method = method,
                TargetSystemId = S(r, "target_system_id"),
                BranchTxnStatus = S(r, "branch_txn_status"),
                BranchTxnStatusText = Decode.Plain("branch_txn_status", S(r, "branch_txn_status")),
                ResponseCode = S(r, "response_code"),
                ResponseInfo = S(r, "response_info"),
                ResponseTypeCode = Decode.Plain("response_type_code", S(r, "response_code")) ,
                ServiceAccessStartTime = S(r, "service_access_start_time"),
                CreateTime = S(r, "create_time"),
                UpdateTime = S(r, "update_time"),
                CustNo = S(r, "cust_no"),
                ShardId = S(r, "shard_id"),
                ForceRouteFlag = S(r, "force_route_flag"),
                ServiceCallSeqNo = S(r, "service_call_seq_no"),
                AdditionalData = Trim(S(r, "additional_data"), 600),
                BusiAdditionalData = Trim(S(r, "busi_additional_data"), 20000),
                RouteRaw = Trim(S(r, "route_mapping_element_info"), 900),
            };
            long el;
            if (long.TryParse(S(r, "elapsed_time"), out el)) st.ElapsedMs = el;
            st.Failed = st.ResponseCode.Length > 0 && st.ResponseCode != "000000";
            if (!st.Failed && st.ResponseInfo.Length > 0 && st.ResponseInfo != "交易成功" && st.ResponseInfo != "成功") st.Failed = true;
            st.ResponseTypeCode = st.Failed ? "失败" : "成功";
            ParseRoute(st);
            st.TargetApplication = JsonGet(Trim(S(r, "additional_data"), 4000), "targetApplicationName");
            list.Add(st);
        }
        _a.Steps = list;
    }

    static string Trim(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "…";

    void ParseRoute(StepInfo st)
    {
        string json = S2(_a.RunLogRows.FirstOrDefault(x => I(x, "step_no") == st.StepNo && S(x, "internal_service_code") == st.ServiceCode && x.Db == st.Db) ?? new DbRow(), "route_mapping_element_info");
        if (json.Length == 0) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool? B(string k) => root.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : (bool?)null;
            string Str(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            st.Outbound = B("outbound");
            st.LocalInvokeFlag = B("localInvokeFlag");
            st.NullRouteResultFlag = root.TryGetProperty("nullRouteResultFlag", out var nv) ? nv.ToString() : "";
            var kr = root.TryGetProperty("bizRouterKey", out var bkr) && bkr.ValueKind == JsonValueKind.Object ? bkr : default;
            if (kr.ValueKind == JsonValueKind.Object)
            {
                st.RouteKey = (kr.TryGetProperty("keyName", out var kn) && kn.ValueKind == JsonValueKind.String ? kn.GetString() : "") ?? "";
                var tp = kr.TryGetProperty("type", out var tv) && tv.ValueKind == JsonValueKind.Object ? tv : default;
                if (tp.ValueKind == JsonValueKind.Object && tp.TryGetProperty("description", out var dd))
                    st.RouteKey += (st.RouteKey.Length > 0 ? "（" : "") + dd.ToString() + (st.RouteKey.Length > 0 ? "）" : "");
            }
            if (string.IsNullOrEmpty(Str("targetSystemId"))) { }
            string ts = Str("targetSystemId");
            if (ts.Length > 0) st.TargetSystemId = ts;
        }
        catch (Exception ex) { _log($"route json parse failed step={st.StepNo}: {ex.Message}"); }
    }

    static string S2(DbRow r, string col) => r.V.TryGetValue(col, out var v) && v != null ? Convert.ToString(v) ?? "" : "";

    static string JsonGet(string json, string key)
    {
        if (string.IsNullOrEmpty(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var v)) return v.ToString();
        }
        catch { }
        return "";
    }

    /// <summary>逐步骤补：服务登记（事务模式/登记模式/实现类）、调用定义（目标系统号）、实现类源码位置。</summary>
    void EnrichSteps(bool traceCode)
    {
        var svcPlan = Plan(Roles.ServiceIn);
        var invPlan = Plan(Roles.InvokeDef);
        var swPlan = Plan(Roles.SwRoute);
        var codes = _a.Steps.Select(s => s.ServiceCode).Where(c => c.Length > 0).Distinct().ToList();
        if (codes.Count == 0) return;

        var cfgByDb = new Dictionary<string, List<ServiceCfg>>(StringComparer.Ordinal);
        if (svcPlan != null)
        {
            foreach (var db in _candidates)
            {
                if (!HasTable(db, svcPlan.Table)) continue;
                var rows = SelectBatch(db, svcPlan, "internal_service_code", codes);
                if (rows.Count > 0) cfgByDb[db] = rows.Select(r => ToServiceCfg(db, r)).ToList();
            }
        }
        if (swPlan != null)
        {
            foreach (var db in _candidates)
            {
                if (!HasTable(db, swPlan.Table)) continue;
                _a.SwRouteCfg.AddRange(SelectBatch(db, swPlan, "internal_service_code", codes).Where(r => r.V.Count > 0));
            }
        }

        var invokeRows = new List<DbRow>();
        if (invPlan != null)
        {
            foreach (var db in _candidates)
            {
                if (!HasTable(db, invPlan.Table)) continue;
                invokeRows.AddRange(SelectBatch(db, invPlan, "internal_service_code", codes));
            }
            // 外部服务码兜底（有些登记只按外部码写调用定义）
            var extCodes = _a.Steps.Select(s => s.Bundle).Where(c => c.Length > 0).Distinct().Take(20).ToList();
            if (invokeRows.Count == 0 && extCodes.Count > 0)
                foreach (var db in _candidates.Where(d => HasTable(d, invPlan.Table)))
                    invokeRows.AddRange(SelectBatch(db, invPlan, "external_service_code", extCodes));
            _a.InvokeCfg = invokeRows;
        }

        foreach (var st in _a.Steps)
        {
            // 服务登记：优先步骤自己所在库（每个系统只登记自己的服务）
            ServiceCfg? cfg = null;
            if (cfgByDb.TryGetValue(st.Db, out var local))
                cfg = local.FirstOrDefault(c => Same(c.InternalServiceCode, st.ServiceCode));
            if (cfg == null)
                foreach (var kv in cfgByDb)
                {
                    var hit = kv.Value.FirstOrDefault(c => Same(c.InternalServiceCode, st.ServiceCode));
                    if (hit != null) { cfg = hit; break; }
                }
            st.Config = cfg;
            st.ImplId = cfg?.ImplId ?? "";
            var inv = invokeRows.FirstOrDefault(r => Same(S2(r, "internal_service_code"), st.ServiceCode));
            st.RouteCheck = "";
            if (inv != null)
            {
                var tgt = S2(inv, "target_system_id");
                if (tgt.Length > 0 && st.TargetSystemId.Length > 0 && !Same(tgt, st.TargetSystemId))
                    st.RouteCheck = $"路由不一致：tp_service_invoke_definition.target_system_id={tgt}，而 run_log.target_system_id={st.TargetSystemId}（引擎可能按“发送异常则认为老核心”兜底）";
                else if (tgt.Length > 0 && st.TargetSystemId.Length == 0)
                    st.RouteCheck = $"调用配置的目标系统号为 {tgt}，但步骤日志没有记目标系统号";
            }
            else if (st.TargetSystemId.Length > 0 && invokeRows.Count > 0
                     && !invokeRows.Any(r => Same(S2(r, "target_system_id"), st.TargetSystemId)))
            {
                st.RouteCheck = $"run_log.target_system_id={st.TargetSystemId} 在本套环境的调用配置里找不到对应记录";
            }

            // 实现类 → 源码 path:line（服务方法名 → 方法定义行）
            if (traceCode && st.ImplId.Length > 0)
            {
                foreach (var e in _src.Lookup(st.ImplId))
                {
                    var hit = new CodeHit { Class = e.Name, Kind = e.Kind, Path = e.Path, Line = e.Line, ForService = st.ServiceCode, Method = st.Method };
                    int ml = _src.MethodLine(e.Path, st.Method);
                    if (ml > 0)
                    {
                        hit.MethodLine = ml;
                        hit.MethodNote = $"服务方法 {st.Method} 定义于第 {ml} 行";
                    }
                    else
                    {
                        // 实现方法名常常和服务码方法名不同（IoDpPrcAcctDrawAps → prcAcctDraw）：
                        // 按驼峰拆词找名字最像的那个 @Override 方法；一个都对不上就不指行，避免指错。
                        var (ln, nm, score, total) = _src.BestOverrideMethod(e.Path, st.Method);
                        if (ln > 0 && score > 0)
                        {
                            hit.MethodLine = ln;
                            hit.MethodNote = $"实现入口方法 {nm}() 定义于第 {ln} 行（与服务码方法 {st.Method} 名字重合 {score} 段）";
                        }
                        else if (ln > 0)
                        {
                            hit.MethodLine = ln;
                            hit.MethodNote = $"该文件只有 {total} 个 @Override 方法，就是 {nm}() 第 {ln} 行（服务码方法 {st.Method} 由接口映射）";
                        }
                        else if (total > 0)
                            hit.MethodNote = $"该文件有 {total} 个 @Override 方法，按名字没能对上是哪一个（服务码方法 {st.Method} 由接口映射），请在文件里按服务码搜索";
                        else
                            hit.MethodNote = $"该文件里没找到方法 {st.Method}，也没有 @Override 方法（可能由父类实现）";
                    }
                    st.Code.Add(hit);
                    if (!_a.Code.Any(c => c.Path == hit.Path && c.Method == hit.Method))
                        _a.Code.Add(hit);
                }
                // 接口定义（bundle 名就是 Svtp 接口名）：服务码方法在这里能对上号
                if (st.Bundle.Length > 0 && _src.Lookup(st.Bundle).Count > 0)
                {
                    foreach (var e in _src.Lookup(st.Bundle).Take(1))
                    {
                        int ml2 = _src.MethodLine(e.Path, st.Method);
                        if (ml2 > 0)
                        {
                            var ih = new CodeHit
                            {
                                Class = e.Name, Kind = e.Kind, Path = e.Path, Line = e.Line, ForService = st.ServiceCode,
                                Method = st.Method, MethodLine = ml2, Note = "服务接口定义（服务码方法就在这里）",
                                MethodNote = $"服务方法 {st.Method} 定义于第 {ml2} 行",
                            };
                            st.Code.Add(ih);
                            _a.Code.Add(ih);
                        }
                    }
                }
                if (st.Code.Count == 0)
                {
                    // 退一步：用 bundle 名（Svtp 接口）找文件，至少能指到接口定义
                    foreach (var nm in new[] { st.Bundle, st.Bundle + "Impl" })
                    {
                        if (nm.Length == 0) continue;
                        foreach (var e in _src.Lookup(nm))
                        {
                            var hit = new CodeHit { Class = e.Name, Kind = e.Kind, Path = e.Path, Line = e.Line, ForService = st.ServiceCode, Note = "未找到实现类，回退到接口/bundle 定义" };
                            st.Code.Add(hit);
                            _a.Code.Add(hit);
                            break;
                        }
                        if (st.Code.Count > 0) break;
                    }
                }
            }
        }

        // 汇总本笔涉及的服务登记（界面“服务登记”页与报告第五节用）：只保留本笔步骤真正命中的登记行
        var used = new HashSet<string>(_a.Steps.Select(s => s.ServiceCode), StringComparer.OrdinalIgnoreCase);
        _a.ServiceCfg = cfgByDb
            .SelectMany(kv => kv.Value)
            .Where(c => used.Contains(c.InternalServiceCode))
            .GroupBy(c => c.Db + "|" + c.InternalServiceCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(c => c.Db).ThenBy(c => c.InternalServiceCode)
            .ToList();
    }

    static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    List<DbRow> SelectBatch(string db, TablePlanEntry t, string column, List<string> values)
    {
        var res = new List<DbRow>();
        for (int i = 0; i < values.Count; i += 40)
        {
            var chunk = values.Skip(i).Take(40).ToList();
            string where = column + " in (" + string.Join(",", chunk.Select((_, k) => "@p" + k)) + ")";
            res.AddRange(Select(db, t.Table, where, chunk.Cast<object?>().ToArray(), Math.Max(60, chunk.Count * 6), ""));
        }
        return res;
    }

    ServiceCfg ToServiceCfg(string db, DbRow r) => new()
    {
        Db = db,
        SystemId = S(r, "system_id"),
        ApplicationName = S(r, "application_name"),
        ExternalServiceCode = S(r, "external_service_code"),
        InternalServiceCode = S(r, "internal_service_code"),
        ImplId = S(r, "internal_svc_impl_id"),
        ServiceCategory = Decode.Show("service_category", S(r, "service_category")),
        BusinessServiceType = Decode.Show("business_service_type", S(r, "business_service_type")),
        TxnMode = Decode.Show("txn_mode", S(r, "txn_mode")),
        RegisterComLogMode = Decode.Show("register_com_log_mode", S(r, "register_com_log_mode")),
        Timeout = S(r, "timeout"),
        EnableFlag = Decode.Show("enable_flag", S(r, "enable_flag")),
        FunctionDesc = S(r, "function_desc"),
    };

    /// <summary>流程节点视图：flowtrans.xml 的节点 × 本交易的执行情况。</summary>
    void BuildFlow()
    {
        var entry = _a.EntryRows.FirstOrDefault() ?? new DbRow();
        string code = S(entry, "external_service_code").TrimStart('/');
        if (code.Length == 0) code = _a.Txn.InternalServiceCode;
        if (code.Length == 0) code = _a.Txn.TransCode;
        var flow = new FlowView { Code = code };
        if (code.Length == 0) { flow.Note = "接入记录里没有服务码，无法定位流程文件"; _a.Flow = flow; return; }

        var cands = _src.FlowCandidates(code);
        flow.Candidates = cands.Take(8).Select(c => c.Path).ToList();
        SourceIndex.FlowFile? file = null;
        string how = "";
        if (cands.Count > 0) { file = cands[0]; how = $"按交易码 {code} 命中流程文件"; }
        else
        {
            // 兜底：按 run_log 里的服务码反查哪个 flowtrans 定义了这些服务
            var codes = _a.Steps.Select(s => s.ServiceCode).Where(c => c.Length > 0).ToList();
            var best = _src.Flows.Count == 0 ? null : _src.FlowByService(codes.FirstOrDefault() ?? "")
                            .OrderByDescending(f => _src.Services(f).Count(s => codes.Contains(s))).FirstOrDefault();
            if (best != null)
            {
                int hit = _src.Services(best).Count(s => codes.Contains(s));
                if (hit >= Math.Max(2, codes.Count / 3)) { file = best; how = $"按服务码反查命中流程文件（{hit} 个服务重合）"; }
            }
        }
        if (file == null)
        {
            flow.Note = $"源码根目录里没找到 {code}.flowtrans.xml（已索引 {_src.FlowFiles2} 个流程文件），可能是新交易或源码根目录没配到。";
            _a.Flow = flow;
            return;
        }
        var view = _src.ParseFlow(file.Path, code, how, flow.Candidates);
        // 回填每个节点在本交易里的执行情况
        foreach (var n in view.Nodes)
        {
            if (n.Kind != "service") { n.StatusText = n.Kind == "method" ? "方法节点（不产生 run_log）" : "分支节点"; continue; }
            var hits = _a.Steps.Where(s => Same(s.ServiceCode, n.ServiceName)).ToList();
            if (hits.Count == 0)
            {
                n.Status = "not-executed";
                n.StatusText = n.Condition.Length > 0 ? "未执行（节点带条件判断）" : "未执行（本交易没有对应步骤记录）";
                continue;
            }
            n.StepNo = hits[0].StepNo;
            n.StepNos = string.Join("/", hits.Select(h => h.StepNo.ToString()));
            n.Db = hits[0].Db;
            var bad = hits.FirstOrDefault(h => h.Failed);
            n.ResponseCode = (bad ?? hits[0]).ResponseCode;
            n.ResponseInfo = (bad ?? hits[0]).ResponseInfo;
            n.Status = bad != null ? "executed-fail" : "executed-ok";
            n.StatusText = hits.Count > 1 ? $"执行 {hits.Count} 次（步骤 {n.StepNos}）" : "已执行";
        }
        _a.Flow = view;
    }

    void BuildBiz()
    {
        var biz = Plan(Roles.BizLog);
        if (biz == null) return;
        string g = _a.Txn.GlobalBusinessTrackNo;
        if (g.Length == 0) return;
        string col = string.IsNullOrWhiteSpace(biz.MatchColumn) ? "glbl_rung_num" : biz.MatchColumn;
        var alt = col == "glbl_rung_num" ? "rqst_rung_num" : "glbl_rung_num";
        foreach (var db in _candidates)
        {
            if (!HasTable(db, biz.Table)) continue;
            var rows = Select(db, biz.Table, $"({col} = @p0 or {alt} = @p0)", new object?[] { g }, 50, "");
            foreach (var r in rows) _a.BizRows.Add(new BizRow { Db = db, V = r.V });
        }
    }

    void ProbeSubTables()
    {
        var dbs = _a.InLogRows.Select(r => r.Db).Distinct().ToList();
        foreach (var role in new[] { Roles.InSub, Roles.RunSub })
        {
            var t = Plan(role);
            if (t == null) continue;
            foreach (var db in dbs)
            {
                if (!HasTable(db, t.Table)) continue;
                var rows = Select(db, t.Table, "trans_track_no = @p0", new object?[] { _a.TransTrackNo }, 5, "");
                _a.SubProbes.Add(new SubProbe { Db = db, Table = t.Table, Rows = rows.Count });
            }
        }
    }

    void BuildTableDocs()
    {
        var wanted = new List<(string db, string role, string table, DbRow? sample)>();
        foreach (var role in new[] { Roles.InLog, Roles.RunLog, Roles.ServiceIn, Roles.InvokeDef, Roles.SwRoute, Roles.BizLog })
        {
            var t = Plan(role);
            if (t == null) continue;
            var dbs = new List<string>();
            switch (role)
            {
                case Roles.InLog: dbs = _a.InLogRows.Select(r => r.Db).Distinct().ToList(); break;
                case Roles.RunLog: dbs = _a.RunLogRows.Select(r => r.Db).Distinct().ToList(); break;
                case Roles.BizLog: dbs = _a.BizRows.Where(b => b.Db.Length > 0).Select(b => b.Db).Distinct().ToList(); break;
                default: dbs = _a.Steps.Select(s => s.Db).Distinct().ToList(); break;
            }
            foreach (var db in dbs.Distinct())
            {
                if (!HasTable(db, t.Table)) continue;
                DbRow? sample = role switch
                {
                    Roles.InLog => _a.InLogRows.FirstOrDefault(r => r.Db == db),
                    Roles.RunLog => _a.RunLogRows.LastOrDefault(r => r.Db == db && r.V.Count > 0),
                    Roles.BizLog => null,
                    _ => null,
                };
                wanted.Add((db, role, t.Table, sample));
            }
        }
        foreach (var (db, role, table, sample) in wanted.Distinct())
        {
            var doc = new TableDoc { Db = db, Table = table, Role = role, Purpose = Roles.Cn(role) };
            var cols = Columns(db, table);
            Dictionary<string, object?>? vals = sample?.V;
            if (vals == null || vals.Count == 0)
            {
                if (role == Roles.ServiceIn) { var c = _a.Steps.FirstOrDefault(s => s.Config != null)?.Config; vals = CfgToDict(c); }
                else if (role == Roles.BizLog)
                {
                    var b = _a.BizRows.FirstOrDefault(x => x.Db == doc.Db) ?? _a.BizRows.FirstOrDefault();
                    if (b != null) { vals = b.V; doc.Db = b.Db; }
                }
            }
            foreach (var c in cols)
            {
                c.Value = vals != null && vals.TryGetValue(c.Name, out var v) && v != null ? Convert.ToString(v) ?? "" : "";
                // 大字段（busi_additional_data / additional_data / route_mapping_element_info …）可能几十 KB：
                // 报告/界面只显示一段并提供“详情”，这里存下来时也设个上限，别把 runs/*.json 撑爆。
                if (c.Value.Length > 20000) c.Value = c.Value.Substring(0, 20000) + "…（原始值过长，已截断保存）";
                doc.Columns.Add(c);
                if (c.Value.Length > 0) doc.HasValue = true;
            }
            // 表总行数（报告“分层视图”里的“N 行”）
            if (HasTable(db, table))
            {
                doc.RowCount = (int)Math.Min(int.MaxValue, Scalar(db, $"select count(*) from {Fq(db, table)}", new object?[0]));
                doc.Counted = true;
            }
            _a.Tables.Add(doc);
        }
    }

    static Dictionary<string, object?>? CfgToDict(ServiceCfg? c) => c == null ? null : new Dictionary<string, object?>
    {
        ["system_id"] = c.SystemId,
        ["application_name"] = c.ApplicationName,
        ["external_service_code"] = c.ExternalServiceCode,
        ["internal_service_code"] = c.InternalServiceCode,
        ["internal_svc_impl_id"] = c.ImplId,
        ["service_category"] = c.ServiceCategory,
        ["business_service_type"] = c.BusinessServiceType,
        ["txn_mode"] = c.TxnMode,
        ["register_com_log_mode"] = c.RegisterComLogMode,
        ["timeout"] = c.Timeout,
        ["enable_flag"] = c.EnableFlag,
        ["function_desc"] = c.FunctionDesc,
    };

    List<ColumnDef> Columns(string db, string table)
    {
        var res = new List<ColumnDef>();
        string sql = "select column_name, column_type, column_comment from information_schema.columns where table_schema=@p0 and table_name=@p1 order by ordinal_position";
        var sw = Stopwatch.StartNew();
        try
        {
            using var cmd = _cn!.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@p0", db);
            cmd.Parameters.AddWithValue("@p1", table);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                res.Add(new ColumnDef { Name = r.GetString(0), Type = r.GetString(1), Comment = r.IsDBNull(2) ? "" : Decode.Fix(r.GetString(2)) });
        }
        catch (Exception ex) { _log("columns failed " + db + "." + table + ": " + ex.Message); }
        sw.Stop();
        _a.Queries.Add(new QueryLog { Db = db, Sql = sql, Ms = sw.ElapsedMilliseconds, Rows = res.Count });
        return res;
    }

    void F(string level, string title, string detail, params string[] evidence)
    {
        _a.Findings.Add(new Finding { Level = level, Title = title, Detail = detail, Evidence = evidence.Where(e => !string.IsNullOrWhiteSpace(e)).ToList() });
    }

    /// <summary>结论 / 根因决策链。每条都带可核对的证据（表 + 字段值 / 源码 path:line）。</summary>
    void Findings()
    {
        var t = _a.Txn;
        var bad = _a.Steps.Where(s => s.Failed).ToList();

        F(t.Succeeded ? "info" : "error",
          t.Succeeded ? "交易正常结束" : "交易非正常结束",
          $"接入层状态 status={t.Status}（{t.StatusText}）、global_txn_status={t.GlobalTxnStatus}（{t.GlobalTxnStatusText}）、响应码 {t.ResponseCode} {t.ResponseInfo}。",
          $"tb_online_in_log.trans_track_no = {t.TransTrackNo}",
          $"分区 partition_date = {t.PartitionDate}，耗时 {t.ElapsedMs} ms");

        if (t.Status == "02" && t.GlobalTxnStatus == "05")
            F("info", "失败但已回滚干净", "D 模式下业务步骤失败后引擎发起全局回滚且回滚成功（global_txn_status=05），所以业务表里查不到这笔交易的落账数据是预期的，不是新问题。",
              "global_txn_status=05 回滚成功", $"status=02（{t.StatusText}）");

        if (bad.Count > 0)
        {
            var first = bad.First();
            F("error", $"断点在第 {first.StepNo} 步：{first.ServiceCode}",
              $"该步响应码 {first.ResponseCode} {first.ResponseInfo}；分支事务状态 {first.BranchTxnStatus}（{first.BranchTxnStatusText}）。",
              $"tb_online_run_log.step_no = {first.StepNo}",
              first.RouteRaw.Length > 0 ? "route_mapping_element_info = " + first.RouteRaw : "",
              $"目标系统 {first.TargetSystemId}，目标应用 {first.TargetApplication}");
        }

        foreach (var s in _a.Steps.Where(s => s.RouteCheck.Length > 0))
            F("warn", $"路由需要核对（第 {s.StepNo} 步）", s.RouteCheck,
              $"服务码 {s.ServiceCode}",
              $"run_log.target_system_id = {s.TargetSystemId}",
              s.Config != null ? $"tp_online_service_in.internal_svc_impl_id = {s.Config.ImplId}（库 {s.Config.Db}）" : "该服务在扫描到的库里没有登记行");

        var outbound = _a.Steps.Where(s => s.Outbound == true).ToList();
        if (outbound.Count > 0)
            F("info", $"{outbound.Count} 个步骤是外呼（outbound=true）",
              "接入侧判断 targetSys ≠ 本系统时会走远程/外呼通道；若同时 nullRouteResultFlag 为 true，说明路由没结果、引擎按“发送异常则认为老核心”兜底。",
              string.Join("、", outbound.Take(8).Select(s => $"step {s.StepNo} {s.ServiceCode}")));

        var sw1 = _a.SwRouteCfg.Where(r => S2(r, "sw_route_type") == "1").ToList();
        if (sw1.Count > 0)
            F("info", $"{sw1.Count} 个服务配了直通老核心（sw_route_type=1）",
              "kapp_sw_service_definition 里显式配置的切换过渡路由，属有意为之，不是故障。",
              string.Join("、", sw1.Take(6).Select(r => S2(r, "internal_service_code"))));

        if (_a.SubProbes.Count > 0 && _a.SubProbes.All(p => p.Rows == 0))
        {
            var modes = _a.Steps.Select(s => s.Config?.RegisterComLogMode).Where(m => !string.IsNullOrEmpty(m)).Distinct().ToList();
            F("warn", "报文子表为空：看不到请求/响应报文",
              "tb_online_in_log_sub / tb_online_run_log_sub 只有 register_com_log_mode 为 2（登记并幂等）或 3（登记不处理）才会写数据；本环境普遍为 1（登记并防重），属预期，但因此只能靠步骤链、路由与配置推断根因。",
              _a.SubProbes.Select(p => $"{p.Db}.{p.Table} 0 行").Concat(modes.Count > 0 ? new[] { "本交易涉及服务的登记模式：" + string.Join("、", modes) } : Array.Empty<string>()).ToArray());
        }

        if (t.Status == "01" && _a.BizRows.Count == 0 && Plan(Roles.BizLog) != null)
            F("warn", "已正常结束但业务层日志查不到",
              $"status=01（正常结束）却按 {Plan(Roles.BizLog)!.Table} 的 {Plan(Roles.BizLog)!.MatchColumn} 查不到记录 —— 这才是真正要跟的落账异常（失败/回滚交易查不到是预期）。",
              $"查询值 {t.GlobalBusinessTrackNo}");

        var dbs = _a.RunLogRows.Select(r => r.Db).Distinct().ToList();
        if (dbs.Count > 1)
            F("info", "这笔交易跨了多个模块库", $"步骤日志分布在 {string.Join("、", dbs)}；每一步的服务登记只写在各模块自己的库里，跨库才能看全。",
              string.Join("、", dbs));

        var gaps = StepGaps();
        if (gaps.Count > 0)
            F("info", $"步骤号跳号 {gaps.Count} 处（正常现象）",
              "step_no 是流程节点序号：method / case 节点不产生 run_log，业务组件注入的服务（不在 flowtrans.xml 里）也占号，所以不连续不代表日志不全。",
              "跳号处：" + string.Join("、", gaps.Take(10).Select(g => $"{g}")));

        if (_a.Flow.Nodes.Count > 0)
        {
            var notRun = _a.Flow.Nodes.Where(n => n.Status == "not-executed").ToList();
            F("info", $"流程节点：执行 {_a.Flow.Nodes.Count(n => n.Status.StartsWith("executed"))} / 未执行 {notRun.Count}（共 {_a.Flow.Nodes.Count} 个节点）",
              _a.Flow.How + "；未执行的多为带条件的分支节点，属正常。",
              notRun.Take(8).Select(n => $"{n.Id} {n.Name}{(n.Condition.Length > 0 ? " 条件：" + Trim(n.Condition, 90) : "")}").ToArray());
        }

        if (_a.Code.Count == 0 && _trace)
            F("warn", "没有定位到实现类源码",
              "要么服务没在 tp_online_service_in 里登记 internal_svc_impl_id，要么源码根目录没配到本机实际路径（设置里可改）。",
              "当前源码根目录：" + string.Join("、", _src.Roots));

        var noCfgSteps = _a.Steps.Where(s => s.Config == null && s.ServiceCode.Length > 0).ToList();
        if (noCfgSteps.Count > 0)
            F("info", $"{noCfgSteps.Count} 个步骤在扫描范围内没有服务登记行",
              "多半是业务组件直接注入的服务（不在 flowtrans.xml、也不走 tp_online_service_in 登记），或是登记写在本次没扫到的库里。",
              string.Join("、", noCfgSteps.Take(8).Select(s => s.ServiceCode)));
    }

    List<int> StepGaps()
    {
        var nums = _a.Steps.Select(s => s.StepNo).Where(n => n > 0).OrderBy(n => n).ToList();
        var res = new List<int>();
        for (int i = 1; i < nums.Count; i++)
            if (nums[i] - nums[i - 1] > 1) res.Add(nums[i - 1]);
        return res;
    }
}
