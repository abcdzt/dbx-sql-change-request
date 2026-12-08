using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace SqlChangeRequest.Assoc;

/// <summary>
/// 关联调用分析引擎。
///
/// 判定口径：tb_online_in_log 里存在 start_system_id = 对照表 A（ESB系统号）
/// 且 internal_service_code = 对照表 G（迁入接口号）→ 这个接口在该环境被调用过；
/// response_code = '000000' 计成功，其余计失败。
///
/// 取数方式：每个库、每批系统号只发 <b>一条</b> 聚合 SQL，把界面上选的所有统计维度
/// （当天 / 近 N 天 / 日期区间）用 sum(case when ...) 一次算完，并 group by (系统号, 接口号)
/// 以便逐行判定；库与库之间并发查询，某个库连不通只记该库的错误，不影响其它库。
///
/// 目标库在开发机上通常连不通，因此取数走可替换的委托 <see cref="AssocQuery"/>：
/// 生产默认直连 MySQL，测试注入假数据。
/// </summary>
public static class AssocAnalyzer
{
    public const string SuccessCode = AssocDefaults.SuccessCode;

    /// <summary>一次 SQL 里放多少个系统号（参数太多会让 MySQL 变慢；72 个号一批就够）。</summary>
    public const int SystemBatch = 100;

    public delegate IReadOnlyList<IDictionary<string, object?>> AssocQuery(
        AssocDbTarget db, string sql, IReadOnlyList<(string Name, object? Value)> args);

    /// <summary>测试替换点：设成假查询就不碰真实 MySQL（不做任何网络 IO）。</summary>
    public static AssocQuery? QueryOverride { get; set; }

    public static AssocQuery Query => QueryOverride ?? OpenAndQuery;

    /// <summary>生产实现：按目标（地址/端口/账号/口令/库）直连 MySQL 执行查询。</summary>
    public static IReadOnlyList<IDictionary<string, object?>> OpenAndQuery(
        AssocDbTarget db, string sql, IReadOnlyList<(string Name, object? Value)> args)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = db.Conn.Host,
            Port = (uint)(db.Conn.Port <= 0 ? 3306 : db.Conn.Port),
            UserID = db.Conn.Username,
            Password = db.Password ?? "",
            Database = string.IsNullOrWhiteSpace(db.DbName) ? null : db.DbName,
            ConnectionTimeout = 10,
            DefaultCommandTimeout = 300,
            CharacterSet = "utf8mb4",
            AllowUserVariables = true,
        };
        try
        {
            if (!string.IsNullOrWhiteSpace(db.Conn.UrlParams))
                b = new MySqlConnectionStringBuilder(b.ConnectionString + db.Conn.UrlParams);
        }
        catch { /* 附加参数写坏了不影响主连接串 */ }
        using var cn = new MySqlConnection(b.ConnectionString);
        cn.Open();
        var list = AuditStore.Query(cn, sql, args.Select(x => (x.Name, x.Value)).ToArray());
        return list.Cast<IDictionary<string, object?>>().ToList();
    }

    /// <summary>跑一遍分析（同步，调用方负责放到后台线程）。</summary>
    public static AssocResult Run(AssocRunInput input, AssocQuery? query = null,
        Action<string, int, int>? progress = null, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var q = query ?? Query;
        var dims = input.Dims;
        if (dims.Count == 0) throw new InvalidOperationException("至少需要一个统计维度");
        foreach (var d in dims) d.Resolve(input.Now);

        var result = new AssocResult
        {
            SourceName = input.SourceName,
            SheetName = input.SheetName,
            Table = input.Table,
            TimeColumnHint = input.TimeColumn,
            AliasText = string.Join("；", input.Aliases.Select(kv => kv.Key + "=" + string.Join(",", kv.Value))),
            GeneratedAt = DateTime.Now,
        };
        foreach (var d in dims) result.PerDim.Add(new AssocDimStat { Label = d.Label });

        // 行 → 结果；接口号 → 行下标（一个号可能对多行：同一系统同一接口在不同迁出接口号下重复出现）
        var results = new List<AssocRowResult>(input.Rows.Count);
        var codeIndex = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < input.Rows.Count; i++)
        {
            results.Add(new AssocRowResult
            {
                Row = input.Rows[i],
                Ok = new long[dims.Count],
                All = new long[dims.Count],
            });
            foreach (var c in input.Rows[i].InCodes)
            {
                if (!codeIndex.TryGetValue(c, out var l)) codeIndex[c] = l = new List<int>();
                l.Add(i);
            }
        }
        var codes = codeIndex.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
        // 对照表里的系统号（KPI 和“已调用系统数”都以此为分母，别把别名算成新系统）
        var rowSystems = input.Rows.Select(r => r.SystemNo).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // 查询用的系统号 = 对照表系统号 + 别名（如 0025 需要同时统计 00F4），否则 SQL 根本查不到它们
        var systems = new List<string>(rowSystems);
        foreach (var k in input.Aliases.Keys.ToList())
            foreach (var v in input.Aliases[k])
                if (!string.IsNullOrWhiteSpace(v) && !systems.Contains(v, StringComparer.OrdinalIgnoreCase))
                    systems.Add(v.Trim());

        result.Rows = input.Rows.Count;
        result.Systems = rowSystems.Count;
        result.EnvText = string.Join("、", input.Targets.Select(t => t.EnvCode).Distinct(StringComparer.OrdinalIgnoreCase));

        if (codes.Count == 0) result.Warnings.Add("对照表里没有可用的迁入接口号，无法比对调用");
        if (systems.Count == 0) result.Warnings.Add("对照表里没有 ESB 系统号，无法按系统号过滤");
        if (input.Targets.Count == 0) result.Warnings.Add("所选环境没有可查询的库");

        if (codes.Count > 0 && systems.Count > 0 && input.Targets.Count > 0)
        {
            var outcomes = new List<DbOutcome>();
            int total = input.Targets.Count, done = 0;
            progress?.Invoke("准备查询 " + total + " 个库…", 0, total);

            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(12, input.MaxParallel)),
                CancellationToken = ct,
            };
            Parallel.ForEach(input.Targets, opts, t =>
            {
                DbOutcome o;
                try
                {
                    o = RunOne(t, input, codes, systems, codeIndex, q, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    o = new DbOutcome
                    {
                        Target = t,
                        Probe = new AssocDbProbe { EnvCode = t.EnvCode, DbName = t.DbName, Error = Explain(ex, t) },
                        Ok = new long[dims.Count],
                        All = new long[dims.Count],
                    };
                }
                lock (outcomes) outcomes.Add(o);
                int d = Interlocked.Increment(ref done);
                progress?.Invoke($"已查 {d}/{total} 个库（{t.EnvCode}/{t.DbName}）", d, total);
            });

            // 合并（单线程，避免逐行加锁）
            foreach (var o in outcomes)
            {
                foreach (var hit in o.Hits)
                {
                    var rr = results[hit.RowIndex];
                    for (int k = 0; k < dims.Count; k++)
                    {
                        rr.Ok[k] += hit.Ok[k];
                        rr.All[k] += hit.All[k];
                    }
                    rr.EverOk += hit.EverOk;
                    rr.EverAll += hit.EverAll;
                    if (hit.Env.Length > 0) rr.Envs.Add(hit.Env);
                    if (hit.Sid.Length > 0) rr.Sids.Add(hit.Sid);
                    if (hit.Svc.Length > 0) rr.CalledCodes.Add(hit.Svc);
                }
            }
            MergeEnvStats(result, input, outcomes, dims);
            foreach (var o in outcomes.OrderBy(x => x.Target.EnvCode, StringComparer.Ordinal)
                                      .ThenBy(x => x.Target.DbName, StringComparer.Ordinal))
                result.Probes.Add(o.Probe);
            foreach (var o in outcomes)
                foreach (var m in o.Mismatch)
                    if (result.SystemMismatch.Count < 200 && !result.SystemMismatch.Contains(m)) result.SystemMismatch.Add(m);
            result.SystemMismatch.Sort(StringComparer.Ordinal);
        }

        // 逐行定性 + 汇总
        foreach (var rr in results)
        {
            rr.TotalOk = rr.Ok.Sum();
            rr.TotalAll = rr.All.Sum();
            rr.Status = rr.Row.InCodes.Count == 0 ? "无接口号"
                : rr.TotalAll == 0 ? "未调用"
                : rr.TotalOk > 0 ? "已调用" : "已调用(全失败)";
        }
        for (int k = 0; k < dims.Count; k++)
        {
            result.PerDim[k].Ok = results.Sum(r => r.Ok[k]);
            result.PerDim[k].Fail = results.Sum(r => r.All[k]) - result.PerDim[k].Ok;
        }
        result.OkTotal = results.Sum(r => r.TotalOk);
        result.FailTotal = results.Sum(r => r.Fail);
        result.CalledSystems = results.Where(r => r.TotalAll > 0)
            .Select(r => NormSys(r.Row.SystemNo)).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        // 接口口径：按 internal_service_code 去重（一行一个接口号，多个系统可能共用同一接口）
        string[] allCodes = results.SelectMany(r => r.Row.InCodes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        result.Codes = allCodes.Length;
        // 只统计“这个接口号本身”出现过调用；同一行里其它接口号不连带
        var calledCodeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results)
            foreach (var c in r.CalledCodes) calledCodeSet.Add(c);
        result.CalledCodes = calledCodeSet.Count(c => allCodes.Contains(c, StringComparer.OrdinalIgnoreCase));
        result.UncalledCodes = Math.Max(0, result.Codes - result.CalledCodes);

        // 调用方维度（A 列系统号 + B 列名称）：不受统计维度限制，用 Ever* 计数
        result.Callers = results
            .Where(r => r.Row.SystemNo.Length > 0)
            .GroupBy(r => r.Row.SystemNo + "|" + r.Row.CallerSystem, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                // 接口数按「迁出接口号」去重（一行 = 一个待改造接口），没有迁出号时退回行号；
                // 不按迁入接口号去重——多对一时会把 711 算成 298。
                string KeyOf(AssocRowResult x) =>
                    string.IsNullOrWhiteSpace(x.Row.OutCode) ? "R" + x.Row.No : x.Row.OutCode.Trim();
                var keys = g.Select(KeyOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                int called = 0, dep = 0, ret = 0, mig = 0;
                foreach (var grp in g.GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase))
                {
                    if (grp.Any(x => x.EverCalled)) called++;
                    var sem = grp.Select(x => x.Row.Semantic).ToList();
                    if (sem.Contains("废弃")) dep++;
                    else if (sem.Contains("保留")) ret++;
                    else if (sem.Contains("迁出")) mig++;
                }
                return new AssocCallerStat
                {
                    SystemNo = g.First().Row.SystemNo,
                    CallerSystem = g.First().Row.CallerSystem,
                    Codes = keys.Count,
                    CalledCodes = called,
                    Deprecated = dep,
                    Retained = ret,
                    Migrated = mig,
                    Ok = g.Sum(x => x.EverOk),
                    Fail = g.Sum(x => x.EverAll - x.EverOk),
                };
            })
            .OrderByDescending(x => x.Codes).ThenBy(x => x.SystemNo, StringComparer.Ordinal)
            .ToList();

        result.Detail = results;
        sw.Stop();
        result.Ms = sw.ElapsedMilliseconds;
        progress?.Invoke("分析完成", input.Targets.Count, input.Targets.Count);
        return result;
    }

    /* ------------------------------ 单库查询 ------------------------------ */

    sealed class DbOutcome
    {
        public AssocDbTarget Target = new();
        public AssocDbProbe Probe = new();
        public List<Hit> Hits = new();
        public HashSet<string> HitSids = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Mismatch = new();
        public long[] Ok = Array.Empty<long>();
        public long[] All = Array.Empty<long>();
    }

    sealed class Hit
    {
        public int RowIndex;
        public long[] Ok = Array.Empty<long>();
        public long[] All = Array.Empty<long>();
        public string Env = "";
        public string Sid = "";
        public string Svc = "";
        public long EverOk;
        public long EverAll;
    }

    static DbOutcome RunOne(AssocDbTarget t, AssocRunInput input, List<string> codes, List<string> systems,
        Dictionary<string, List<int>> codeIndex, AssocQuery q, CancellationToken ct)
    {
        int n = input.Dims.Count;
        var o = new DbOutcome
        {
            Target = t,
            Probe = new AssocDbProbe
            {
                EnvCode = t.EnvCode, DbName = t.DbName,
                Note = t.Conn == null ? "" : $"{t.Conn.Username}@{t.Conn.Host}:{t.Conn.Port}",
            },
            Ok = new long[n],
            All = new long[n],
        };
        if (t.PreError.Length > 0)
        {
            o.Probe.Error = t.PreError;
            return o;
        }

        // ① 表结构探测：列名 + 类型（时间列要按类型自动识别）
        var cols = QueryRetry(q, t, o.Probe, "select column_name as column_name, data_type as data_type, column_type as column_type " +
            "from information_schema.columns where table_schema = database() and table_name = @t order by ordinal_position",
            new[] { ("@t", (object?)input.Table) });
        foreach (var c in cols) o.Probe.Columns.Add(S(c, "column_name"));
        o.Probe.TableFound = o.Probe.Columns.Count > 0;
        if (!o.Probe.TableFound)
        {
            o.Probe.Error = "库里没有表 " + input.Table;
            return o;
        }

        string ColOf(string want) => want.Length == 0 ? ""
            : o.Probe.Columns.FirstOrDefault(c => c.Equals(want, StringComparison.OrdinalIgnoreCase)) ?? "";

        string sysCol = ColOf(input.SysColumn), codeCol = ColOf(input.CodeColumn), respCol = ColOf(input.RespColumn);
        var missing = new List<string>();
        if (sysCol.Length == 0) missing.Add(input.SysColumn);
        if (codeCol.Length == 0) missing.Add(input.CodeColumn);
        if (respCol.Length == 0) missing.Add(input.RespColumn);
        if (missing.Count > 0)
        {
            o.Probe.Error = "表 " + input.Table + " 缺少列：" + string.Join("、", missing);
            return o;
        }

        // ② 时间列：界面给了就用（不存在直接报错），否则自动识别
        var candidates = TimeCandidates(cols);
        o.Probe.TimeCandidates.AddRange(candidates);
        string dt = "";
        if (!string.IsNullOrWhiteSpace(input.TimeColumn))
        {
            dt = ColOf(input.TimeColumn.Trim());
            if (dt.Length == 0)
            {
                o.Probe.Error = "指定的时间字段 " + input.TimeColumn + " 不在表里" +
                                (candidates.Count > 0 ? "（可用：" + string.Join("、", candidates) + "）" : "");
                return o;
            }
        }
        else if (candidates.Count > 0) dt = candidates[0];
        o.Probe.TimeColumn = dt;
        if (dt.Length == 0)
            o.Probe.Note = "表里没有可识别的时间字段，统计维度不按时间过滤（可手工指定时间字段）";

        // ③ 每个系统号批次一条聚合 SQL（所有维度一次算完）
        var dimConds = new List<string>();
        for (int k = 0; k < n; k++) dimConds.Add("1=1");
        // 接口号大小写变体一起下发：对照表里是 ap0025，核心库有的存 AP0025（列用 _bin 排序规则时
        // 不改写就会一条都命中不了 —— 那种错是静默的，代价太大）。
        var codeVariants = WithCaseVariants(codes);

        foreach (var batch in systems.Chunk(SystemBatch))
        {
            ct.ThrowIfCancellationRequested();
            var args = new List<(string Name, object? Value)>();
            for (int k = 0; k < n; k++)
            {
                var d = input.Dims[k];
                if (dt.Length == 0) { dimConds[k] = "1=1"; continue; }
                string p1 = "@d" + k + "f", p2 = "@d" + k + "t";
                args.Add((p1, d.Start.ToString("yyyy-MM-dd HH:mm:ss")));
                args.Add((p2, d.End.ToString("yyyy-MM-dd HH:mm:ss")));
                dimConds[k] = Q(dt) + " >= " + p1 + " and " + Q(dt) + " < " + p2;
            }
            string sql = BuildSql(input, sysCol, codeCol, respCol, WithCaseVariants(batch), codeVariants, dimConds, args);
            var rows = QueryRetry(q, t, o.Probe, sql, args);
            o.Probe.Groups += rows.Count;

            foreach (var r in rows)
            {
                string svc = S(r, "svc"), sid = S(r, "sid");
                if (svc.Length == 0 || sid.Length == 0) continue;
                if (!codeIndex.TryGetValue(svc, out var idxs)) continue;

                var ok = new long[n];
                var all = new long[n];
                for (int k = 0; k < n; k++)
                {
                    ok[k] = L(r, "d" + k + "_ok");
                    all[k] = L(r, "d" + k + "_all");
                }
                bool matched = false;
                foreach (int idx in idxs)
                {
                    if (!SystemMatchRow(input, idx, sid)) continue;
                    matched = true;
                    o.Hits.Add(new Hit { RowIndex = idx, Ok = ok, All = all, Env = t.EnvCode, Sid = sid, Svc = svc,
                        EverOk = L(r, "ever_ok"), EverAll = L(r, "ever_all") });
                    o.HitSids.Add(sid);
                    for (int k = 0; k < n; k++) { o.Ok[k] += ok[k]; o.All[k] += all[k]; }
                }
                if (!matched && o.Mismatch.Count < 50) o.Mismatch.Add(sid + "/" + svc);
            }
        }
        return o;
    }

    static string BuildSql(AssocRunInput input, string sysCol, string codeCol, string respCol,
        List<string> batch, List<string> codes, List<string> dimConds, List<(string Name, object? Value)> args)
    {
        var sb = new StringBuilder(256 + codes.Count * 12);
        sb.Append("select ").Append(Q(sysCol)).Append(" as sid, ").Append(Q(codeCol)).Append(" as svc");
        for (int k = 0; k < dimConds.Count; k++)
        {
            sb.Append(", sum(case when ").Append(dimConds[k]).Append(" and ").Append(Q(respCol))
              .Append(" = '").Append(SuccessCode).Append("' then 1 else 0 end) as d").Append(k).Append("_ok");
            sb.Append(", sum(case when ").Append(dimConds[k]).Append(" then 1 else 0 end) as d").Append(k).Append("_all");
        }
        // 不限时间的历史累计：调用方维度统计用它，避免“只选了当天 → 以前调过的算未调用”
        sb.Append(", sum(case when ").Append(Q(respCol)).Append(" = '").Append(SuccessCode).Append("' then 1 else 0 end) as ever_ok");
        sb.Append(", count(*) as ever_all");
        sb.Append(" from ").Append(Q(input.Table));
        sb.Append(" where ").Append(Q(sysCol)).Append(" in (");
        for (int i = 0; i < batch.Count; i++)
        {
            if (i > 0) sb.Append(',');
            string p = "@s" + i;
            sb.Append(p);
            args.Add((p, batch[i]));
        }
        sb.Append(") and ").Append(Q(codeCol)).Append(" in (");
        for (int i = 0; i < codes.Count; i++)
        {
            if (i > 0) sb.Append(',');
            string p = "@c" + i;
            sb.Append(p);
            args.Add((p, codes[i]));
        }
        sb.Append(") group by ").Append(Q(sysCol)).Append(", ").Append(Q(codeCol));
        return sb.ToString();
    }

    static void MergeEnvStats(AssocResult result, AssocRunInput input, List<DbOutcome> outcomes, List<AssocDim> dims)
    {
        foreach (var g in input.Targets.GroupBy(t => t.EnvCode, StringComparer.OrdinalIgnoreCase))
        {
            var st = new AssocEnvStat { Code = g.Key, Name = g.First().EnvName, Dbs = g.Count() };
            for (int k = 0; k < dims.Count; k++) st.Dims.Add(new AssocDimStat { Label = dims[k].Label });
            var sidSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in outcomes.Where(x => string.Equals(x.Target.EnvCode, g.Key, StringComparison.OrdinalIgnoreCase)))
            {
                if (o.Probe.Error.Length > 0) st.Errors.Add(new AssocDbError { Db = o.Target.DbName, Msg = o.Probe.Error });
                foreach (var s in o.HitSids) sidSet.Add(s);
                for (int k = 0; k < dims.Count; k++)
                {
                    st.Dims[k].Ok += o.Ok[k];
                    st.Dims[k].Fail += o.All[k] - o.Ok[k];
                }
            }
            st.HitSystemList = sidSet.OrderBy(x => x, StringComparer.Ordinal).ToList();
            st.HitSystems = sidSet.Count;
            result.PerEnv.Add(st);
        }
    }

    /* ------------------------------ 工具 ------------------------------ */

    /// <summary>
    /// 大小写变体：含字母的值额外补上全大写/全小写（MySQL 列若是 _bin 排序规则，只在内存里
    /// 忽略大小写是不够的 —— IN 列表按字面比较，一条都命中不了）。纯数字值原样。
    /// </summary>
    internal static List<string> WithCaseVariants(IEnumerable<string> values)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string v)
        {
            if (v.Length == 0 || v.Length > 64) return;
            if (seen.Add(v)) list.Add(v);
        }
        foreach (var v in values)
        {
            string t = (v ?? "").Trim();
            if (t.Length == 0) continue;
            Add(t);
            if (t.Any(char.IsLetter))
            {
                Add(t.ToUpperInvariant());
                Add(t.ToLowerInvariant());
            }
        }
        return list;
    }

    /// <summary>标识符白名单校验 + 反引号包裹（表名/列名来自配置，绝不能原样拼进 SQL）。</summary>
    internal static string Q(string ident)
    {
        if (string.IsNullOrWhiteSpace(ident) || !Regex.IsMatch(ident, @"^[A-Za-z0-9_$]{1,64}$"))
            throw new InvalidOperationException("非法的表名/列名：" + ident);
        return "`" + ident + "`";
    }

    /// <summary>时间列候选：优先 datetime/timestamp/date 类型，其次名字里带 time/date/dt/day 的。</summary>
    internal static List<string> TimeCandidates(IEnumerable<IDictionary<string, object?>> cols)
    {
        var typed = new List<string>();
        var named = new List<string>();
        foreach (var c in cols)
        {
            string name = S(c, "column_name");
            if (name.Length == 0) continue;
            string type = S(c, "data_type").ToLowerInvariant();
            string ctype = S(c, "column_type").ToLowerInvariant();
            if (type is "datetime" or "timestamp" or "date") typed.Add(name);
            else if (type is "char" or "varchar" or "bigint" or "int" or "decimal")
            {
                if (Regex.IsMatch(name, "(time|date|dt$|_dt|day)", RegexOptions.IgnoreCase)) named.Add(name);
            }
        }
        var list = new List<string>();
        string[] preferred =
        {
            "create_time", "log_time", "txn_time", "trans_time", "trade_time", "happen_time", "oper_time",
            "request_time", "req_time", "create_date", "start_time", "submit_time", "time_stamp", "timestamp",
            "txn_date", "log_date", "trans_date",
            "trade_date", "biz_date", "sys_date", "datetime", "date", "time", "log_dt", "txn_dt",
        };
        foreach (var p in preferred)
        {
            string? hit = typed.Concat(named).FirstOrDefault(x => x.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (hit != null && !list.Contains(hit, StringComparer.OrdinalIgnoreCase)) list.Add(hit);
        }
        foreach (var x in typed.Concat(named))
            if (!list.Contains(x, StringComparer.OrdinalIgnoreCase)) list.Add(x);
        return list;
    }

    /// <summary>系统号归一化：纯数字去前导零（'0002' 与 '2' 视为同一个），其它按大写比。</summary>
    internal static string NormSys(string? s)
    {
        string t = (s ?? "").Trim();
        if (t.Length == 0) return "";
        if (t.All(char.IsDigit))
        {
            string cut = t.TrimStart('0');
            return cut.Length == 0 ? "0" : cut;
        }
        return t.ToUpperInvariant();
    }


    /// <summary>
    /// 每个库最多再试一次：MySQL 偶发 1040/1045/2003/2013/锁超时、以及刚改过口令时的认证抖动，
    /// 往往重试一次就过（现场“重跑一次就正常”就是这类）。真正没权限的 1044/1142 不重试，直接报清楚。
    /// </summary>
    static IReadOnlyList<IDictionary<string, object?>> QueryRetry(AssocQuery q, AssocDbTarget t, AssocDbProbe probe,
        string sql, IReadOnlyList<(string Name, object? Value)>? args = null)
    {
        args ??= Array.Empty<(string, object?)>();
        try { return q(t, sql, args); }
        catch (Exception ex) when (IsRetryable(ex))
        {
            probe.Note = "第 1 次失败已重试：" + Explain(ex);
            Thread.Sleep(400);
            return q(t, sql, args);   // 第二次失败就走外层 catch，记录到该库 errors
        }
    }

    static bool IsRetryable(Exception ex)
    {
        string m = ex.Message ?? "";
        return System.Text.RegularExpressions.Regex.IsMatch(m, @"\b(1040|1045|1053|1205|1213|2002|2003|2006|2013)\b")
               || m.Contains("Too many connections", StringComparison.OrdinalIgnoreCase)
               || m.Contains("Timeout", StringComparison.OrdinalIgnoreCase)
               || m.Contains("temporarily", StringComparison.OrdinalIgnoreCase)
               || m.Contains("Deadlock", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把 MySQL 常见错误翻译成“该怎么办”，并带上实际使用的账号/库。</summary>
    internal static string Explain(Exception ex, AssocDbTarget? t = null)
    {
        string m = ex.Message ?? "";
        string who = t == null ? "" : $"{t.Conn?.Username}@{t.Conn?.Host}:{t.Conn?.Port}/{t.DbName}";
        string hint = "";
        // 顺序很重要：1044 的原文也是 “Access denied for user … to database …”，必须先判库级权限
        if (m.Contains("1044") || m.Contains("to database", StringComparison.OrdinalIgnoreCase))
            hint = "该账号没有这个库的权限（1044）：让 DBA 给这个账号授 SELECT（至少 tb_online_in_log）";
        else if (m.Contains("1045") || m.Contains("Access denied for user", StringComparison.OrdinalIgnoreCase))
            hint = "账号或口令被拒绝（1045）：检查「环境管理 → 库信息」里这个库/环境的账号口令，或本机 DBX 连接是否用了同一个账号";
        else if (m.Contains("1142"))
            hint = "该账号没有这张表的权限（1142）：授 SELECT on tb_online_in_log";
        else if (m.Contains("1049"))
            hint = "库不存在（1049）：检查环境里这个库名是否写错/已下线";
        else if (m.Contains("1146"))
            hint = "表不存在（1146）：这个库没有 tb_online_in_log";
        string core = m.Split('\n')[0];
        return (hint.Length > 0 ? hint + "；" : "") + (who.Length > 0 ? "（" + who + "）" : "") + core;
    }

    internal static bool SystemMatch(string a, string b)
        => a.Length > 0 && b.Length > 0 && NormSys(a) == NormSys(b);

    /// <summary>行匹配：本系统号或它的别名命中都算调用过。</summary>
    internal static bool SystemMatchRow(AssocRunInput input, int idx, string sid)
    {
        var row = input.Rows[idx];
        if (SystemMatch(row.SystemNo, sid)) return true;
        if (input.Aliases.Count == 0) return false;
        string key = NormSys(row.SystemNo);
        if (input.Aliases.TryGetValue(key, out var extra) || input.Aliases.TryGetValue(row.SystemNo, out extra))
            return extra.Any(a => SystemMatch(a, sid));
        return false;
    }

    static string S(IDictionary<string, object?> r, string key)
        => r.TryGetValue(key, out var v) && v != null && v != DBNull.Value
            ? (Convert.ToString(v, CultureInfo.InvariantCulture) ?? "").Trim()
            : "";

    static long L(IDictionary<string, object?> r, string key)
    {
        if (!r.TryGetValue(key, out var v) || v == null || v == DBNull.Value) return 0;
        try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
    }

    static string Short(Exception ex) => (ex.Message ?? "").Split('\n')[0].Trim();
}