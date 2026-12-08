using System.Diagnostics;
using MySqlConnector;

namespace SqlChangeRequest;

public sealed class StmtResult
{
    public int Seq;
    public string StatementText = "";
    public string Type = "";
    public string Status = "ok";     // ok / error / skipped
    public long Affected;
    public long DurationMs;
    public string Error = "";
}

/// <summary>在目标环境上逐条执行脚本（执行凭据来自执行机上的 DBX 保存连接）。</summary>
public static class Executor
{
    /// <summary>表名去掉反引号和库名前缀，便于和 information_schema 比对。</summary>
    static string CleanTable(string target)
    {
        string t = (target ?? "").Replace("`", "").Trim();
        int dot = t.LastIndexOf('.');
        if (dot >= 0) t = t.Substring(dot + 1);
        return t;
    }

    /// <summary>目标库里的表名集合（预演时判断目标表是否存在用）。</summary>
    static HashSet<string> LoadTables(MySqlConnection cn, MySqlTransaction? tx, string db)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cmd = cn.CreateCommand();
            if (tx != null) cmd.Transaction = tx;
            cmd.CommandText = "select table_name from information_schema.tables where table_schema = @d";
            // 用解析出来的库名，不用 cn.Database（那是连接串初值，use 之后不会变）/ database()（可能是 NULL）
            cmd.Parameters.AddWithValue("@d", db ?? "");
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) set.Add(rd.GetString(0));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[exec] load tables failed: " + ex.Message.Split('\n')[0]);
        }
        return set;
    }

    /// <summary>
    /// 预演的安全前提：**表必须是事务引擎**。MyISAM/MEMORY/CSV 等不支持回滚，
    /// 一旦在预演里真跑 DML，数据就永久落库了（现场就踩过“检核把第一条 SQL 执行了”）。
    /// </summary>
    static string TableEngine(MySqlConnection cn, MySqlTransaction? tx, string db, string table, Dictionary<string, string> cache)
    {
        string key = (db ?? "").ToLowerInvariant() + "|" + (table ?? "").ToLowerInvariant();
        if (cache.TryGetValue(key, out var hit)) return hit;
        string engine = "";
        try
        {
            using var cmd = cn.CreateCommand();
            if (tx != null) cmd.Transaction = tx;
            cmd.CommandText = "select engine from information_schema.tables where table_schema=@s and table_name=@t";
            cmd.Parameters.AddWithValue("@s", db ?? "");
            cmd.Parameters.AddWithValue("@t", table ?? "");
            engine = Convert.ToString(cmd.ExecuteScalar() ?? "") ?? "";
        }
        catch (Exception ex) { Console.Error.WriteLine("[dry] engine probe failed: " + ex.Message.Split('\n')[0]); }
        cache[key] = engine;
        return engine;
    }

    /// <summary>列签名（列数:名字拼接）：预演前后各取一次，用来检测“预演期间表结构被动过”。</summary>
    static string ColSig(MySqlConnection cn, MySqlTransaction? tx, string db, string table)
    {
        try
        {
            using var cmd = cn.CreateCommand();
            if (tx != null) cmd.Transaction = tx;
            cmd.CommandText = "select column_name from information_schema.columns where table_schema=@s and table_name=@t order by ordinal_position";
            cmd.Parameters.AddWithValue("@s", db ?? "");
            cmd.Parameters.AddWithValue("@t", table ?? "");
            var names = new List<string>();
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) names.Add(rd.GetString(0));
            return names.Count + ":" + string.Join(",", names);
        }
        catch { return ""; }
    }

    /// <summary>会隐式提交 / 根本不该在事务里跑的语句（预演一律不执行）。</summary>
    static bool ImplicitCommitStmt(string text)
    {
        string t = (text ?? "").TrimStart().ToLowerInvariant();
        string[] heads = { "lock tables", "unlock tables", "flush ", "reset ", "set autocommit", "commit", "rollback",
                           "start transaction", "begin", "savepoint", "release savepoint", "analyze table", "optimize table",
                           "repair table", "load data", "load xml", "install ", "uninstall ", "shutdown", "kill " };
        foreach (var h in heads) if (t.StartsWith(h)) return true;
        return t.Contains(" into outfile") || t.Contains(" into dumpfile");
    }

    /// <summary>等锁上限（秒）。DDL 元数据锁默认能等一年、行锁默认 50s，都必须自己压上限。</summary>
    static int LockWaitSeconds
    {
        get
        {
            int v;
            return int.TryParse(Environment.GetEnvironmentVariable("SCR_LOCK_WAIT_SECONDS"), out v) && v > 0 ? v : 30;
        }
    }

    public static List<StmtResult> Run(MySqlConnection cn, string database, List<SqlStatement> stmts,
                                       bool dryRun, bool stopOnError, Action<int, StmtResult>? onEach = null,
                                       Action<int>? onConnId = null, Func<bool>? aborted = null, int commandTimeoutSec = 600)
    {
        var results = new List<StmtResult>();

        // 预演要开事务；之后**所有**命令（含 set / prepare / 查 information_schema）都必须挂到该事务上，
        // 否则 MySqlConnector 抛 "The transaction associated with this command is not the connection's active transaction"。
        MySqlTransaction? tx = null;
        void Attach(MySqlCommand c) { if (tx != null) c.Transaction = tx; }

        if (!string.IsNullOrWhiteSpace(database))
        {
            using var use = cn.CreateCommand(); Attach(use);
            use.CommandText = "use `" + database.Replace("`", "") + "`";
            use.ExecuteNonQuery();
        }

        // 把服务端线程号报给调用方：执行超时要靠 KILL QUERY 才能真正停下服务端的语句
        try
        {
            using var cid = cn.CreateCommand();
            Attach(cid);
            cid.CommandText = "select connection_id()";
            int cidv = Convert.ToInt32(cid.ExecuteScalar() ?? 0);
            if (cidv > 0) onConnId?.Invoke(cidv);
        }
        catch { /* 非 MySQL 或权限不足：不影响执行 */ }

        if (dryRun) tx = cn.BeginTransaction();

        // 预演金丝雀：先记下所有 DDL 目标表的列签名（预演只 PREPARE、不该改结构；改了就是出了别的问题）
        var sigBefore = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (dryRun && !string.IsNullOrWhiteSpace(database))
        {
            foreach (var t in stmts.Where(x => x.IsDdl && !string.IsNullOrWhiteSpace(x.Target))
                                   .Select(x => CleanTable(x.Target)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (t.Length > 0 && !t.Contains('.')) sigBefore[t] = ColSig(cn, tx, database, t);
        }

        // 等锁必须有上限：MySQL 的 DDL 元数据锁默认能等一年（lock_wait_timeout=31536000），
        // 被别的会话挡住时整次执行会一直挂在"执行中"，链路后序环境也跟着卡死。
        // 这里给每条目标连接设上限，超时即以明确错误结束（单据回到可重试状态）。
        // 值可用环境变量 SCR_LOCK_WAIT_SECONDS 覆盖，默认 30 秒。
        foreach (string setSession in new[]
        {
            "set session lock_wait_timeout = " + LockWaitSeconds,
            "set session innodb_lock_wait_timeout = " + LockWaitSeconds,
            "set session max_execution_time = " + (LockWaitSeconds * 1000),
        })
        {
            try
            {
                using var o = cn.CreateCommand(); Attach(o);
                o.CommandText = setSession;
                o.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                // 非 MySQL / 不支持该变量：忽略，绝不能因此中断执行
                Console.Error.WriteLine("[exec] " + setSession + " -> " + ex.Message.Split('\n')[0]);
            }
        }

        // 预演时 DDL 不真执行，所以"目标表在不在"没人替我们检查（PREPARE 也不查）。
        // 表名笔误在预演里会一片绿，执行时才炸 —— 这里自己查一把 information_schema。
        HashSet<string>? existing = null;
        HashSet<string> createdHere = new(StringComparer.OrdinalIgnoreCase);
        // 本脚本 DDL 里“新增/改名”出来的列：预演时 ALTER 不真跑，后面的 UPDATE/INSERT 会报 1054，
        // 这属于“没法预演”，不是脚本错（真实执行按顺序先加列再更新是能成功的）。
        var colAddSeq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var engineCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in stmts)
        {
            if (st.Type.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(st.Target))
                createdHere.Add(CleanTable(st.Target));
            // drop table X 之后脚本会重建 X：预演里 drop 不执行，后续 alter X 会被当成"表上已有主键/列"
            if ((st.Type.StartsWith("DROP", StringComparison.OrdinalIgnoreCase)
                 || (st.Text ?? "").TrimStart().StartsWith("drop", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(st.Target))
                createdHere.Add(CleanTable(st.Target));
            // rename table a to b：b 也是"本脚本弄出来的表"，预演时并不存在
            var rn = System.Text.RegularExpressions.Regex.Match(st.Text ?? "",
                @"\brename\s+tables?\s+`?[\w.]+`?\s+to\s+`?([\w.]+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (rn.Success) createdHere.Add(CleanTable(rn.Groups[1].Value));

            void NoteCol(string col)
            {
                if (col.Length == 0) return;
                if (!colAddSeq.TryGetValue(col, out var prev) || st.Seq < prev) colAddSeq[col] = st.Seq;
            }
            foreach (System.Text.RegularExpressions.Match mc in System.Text.RegularExpressions.Regex.Matches(
                         st.Text ?? "", @"\badd\s+(?:column\s+)?`?(\w+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                NoteCol(mc.Groups[1].Value);
            foreach (System.Text.RegularExpressions.Match mc in System.Text.RegularExpressions.Regex.Matches(
                         st.Text ?? "", @"\bchange\s+(?:column\s+)?`?\w+`?\s+`?(\w+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                NoteCol(mc.Groups[1].Value);
            foreach (System.Text.RegularExpressions.Match mc in System.Text.RegularExpressions.Regex.Matches(
                         st.Text ?? "", @"\brename\s+column\s+`?\w+`?\s+to\s+`?(\w+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                NoteCol(mc.Groups[1].Value);
        }

        // 语句用到“本脚本新增/改名的列”时，返回 (列名, 该列第一次被加的语句序号)；
        // 顺序是关键：ALTER 在这条 DML 之前 → 真实执行没问题（预演跳过即可）；
        // ALTER 在它之后 → 真实执行也会先跑 DML，必然 1054，必须报错并让人调顺序。
        (string Col, int AddSeq) NewColInfo(string sqlText)
        {
            if (colAddSeq.Count == 0) return ("", 0);
            foreach (var kv in colAddSeq.OrderBy(x => x.Value))
            {
                if (kv.Key.Length == 0) continue;
                if (System.Text.RegularExpressions.Regex.IsMatch(sqlText ?? "",
                        @"\b" + System.Text.RegularExpressions.Regex.Escape(kv.Key) + @"\b",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return (kv.Key, kv.Value);
            }
            return ("", 0);
        }

        // 预演时 DDL 不真跑 → 依赖"本脚本新建/改名的表"的语句必然报 1146，那属于"没法预演"而非脚本有错。
        bool DependsOnNewTable(string sqlText, string target)
        {
            if (!string.IsNullOrWhiteSpace(target) && createdHere.Contains(CleanTable(target))) return true;
            foreach (var t in createdHere)
                if (t.Length > 0 && (sqlText ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
        bool MissingObject(string msg)
            => (msg ?? "").IndexOf("doesn't exist", StringComparison.OrdinalIgnoreCase) >= 0
               || (msg ?? "").IndexOf("Unknown table", StringComparison.OrdinalIgnoreCase) >= 0;

        // 预演不执行 drop/create，所以"对旧表加主键/加列/建索引"会在 PREPARE 阶段报重复定义，
        // 但在真实执行里前面的 drop+create 已经把这些清掉了 —— 属于"没法预演"，不是脚本错。
        bool RedeclareOnOldTable(string msg)
            => (msg ?? "").IndexOf("Multiple primary key", StringComparison.OrdinalIgnoreCase) >= 0
               || (msg ?? "").IndexOf("Duplicate column", StringComparison.OrdinalIgnoreCase) >= 0
               || (msg ?? "").IndexOf("Duplicate key name", StringComparison.OrdinalIgnoreCase) >= 0
               || (msg ?? "").IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0;

        // 本条 DDL 之前，本脚本是否已经对**同一张表**做过 DROP / TRUNCATE。
        // 典型场景：truncate t; alter table t drop primary key; alter table t add primary key(...)；
        // 预演不执行前面的语句（DDL 隐式提交，跑了回滚不掉），所以"再加主键/加列"必然撞上旧定义，
        // 报 "Multiple primary key defined"/"Duplicate column" —— 这是**没法预演**，不是脚本错。
        // 本条 DDL 之前，本脚本是否只是 TRUNCATE/DELETE 过这张表（只清数据，不改结构）——
        // 用来在报“主键/列已存在”时给出准确提示：这种情况真实执行同样会失败。
        bool PriorDataClearOnly(string? target, int seq)
        {
            bool cleared = false;
            string t = CleanTable(target ?? "");
            if (t.Length == 0) return false;
            foreach (var s0 in stmts)
            {
                if (s0.Seq >= seq) break;
                if (!string.Equals(CleanTable(s0.Target ?? ""), t, StringComparison.OrdinalIgnoreCase)) continue;
                string tx = " " + (s0.Text ?? "").ToLowerInvariant() + " ";
                if (tx.Contains(" drop ") || tx.TrimStart().StartsWith("drop ")) return false;
                if (tx.Contains(" truncate ") || tx.Contains(" delete from ")
                    || tx.TrimStart().StartsWith("truncate ") || tx.TrimStart().StartsWith("delete "))
                    cleared = true;
            }
            return cleared;
        }

        bool PriorDestructive(string? target, int seq)
        {
            string t = CleanTable(target ?? "");
            if (t.Length == 0) return false;
            foreach (var s0 in stmts)
            {
                if (s0.Seq >= seq) break;
                if (!string.Equals(CleanTable(s0.Target ?? ""), t, StringComparison.OrdinalIgnoreCase)) continue;
                string tx = " " + (s0.Text ?? "").ToLowerInvariant() + " ";
                // 只有 DROP 才会把旧的主键/列/索引清掉；TRUNCATE/DELETE 只清数据，结构还在
                if (tx.Contains(" drop ") || tx.TrimStart().StartsWith("drop "))
                    return true;
            }
            return false;
        }

        try
        {
            foreach (var s in stmts)
            {
                if (aborted != null && aborted())
                {
                    // 看门狗已经判超时：剩下的语句一律不执行，但要留下“未执行”的痕迹
                    results.Add(new StmtResult
                    {
                        Seq = s.Seq, StatementText = s.Text, Type = s.Type, Status = "skipped",
                        Error = "执行已被中止（超时/重置），本语句未执行",
                    });
                    continue;
                }
                var r = new StmtResult { Seq = s.Seq, StatementText = s.Text, Type = s.Type };
                var sw = Stopwatch.StartNew();
                try
                {
                    // 只对"必须已存在"的目标表做检查：CREATE 的、if exists/if not exists 的、
                    // 本脚本自己刚建的、以及写了别的库前缀的，都不查（避免误报）。
                    if (dryRun && !string.IsNullOrWhiteSpace(s.Target))
                    {
                        string t = CleanTable(s.Target);
                        bool mustExist = !s.Type.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)
                                         && !createdHere.Contains(t)
                                         && s.Text.IndexOf("if exists", StringComparison.OrdinalIgnoreCase) < 0;
                        if (mustExist && !t.Contains('.'))
                        {
                            existing ??= LoadTables(cn, tx, database);
                            if (!existing.Contains(t))
                            {
                                r.Status = "error";
                                r.Error = $"预演：库 {database} 里没有表 {t}（可能是表名笔误或库选错了）";
                                r.DurationMs = sw.ElapsedMilliseconds;
                                results.Add(r);
                                continue;
                            }
                        }
                    }
                    // 预演安全闸 ①：会隐式提交/改会话/写文件/停服的语句，一律不执行
                    if (dryRun && ImplicitCommitStmt(s.Text))
                    {
                        r.Status = "skipped";
                        r.Error = "预演：该语句会隐式提交或改变会话（事务回滚不掉），未执行、未验证 —— 请到测试环境真实验证";
                        results.Add(r);
                        continue;
                    }
                    // 预演安全闸 ①'：DML 用到了本脚本刚才 ALTER 新增/改名的列 —— 预演里 ALTER 没真跑，
                    // 库里还没有这列，硬跑必报 1054。跳过并说明，不要判成脚本错误。
                    if (dryRun && (s.Kind == "dml" || s.Kind == "dql"))
                    {
                        var (used, addSeq) = NewColInfo(s.Text);
                        if (used.Length > 0 && addSeq > 0 && addSeq < s.Seq)
                        {
                            // 加列在本条之前：真实执行没问题，预演跳过
                            r.Status = "skipped";
                            r.Error = $"预演：用到本脚本新增/改名的字段「{used}」（ALTER 未真执行，库里还没有这列），跳过预演；" +
                                      "真实执行按顺序先加列再更新，是可以成功的。";
                            results.Add(r);
                            continue;
                        }
                        if (used.Length > 0 && addSeq >= s.Seq)
                        {
                            // 加列在本条之后（先 UPDATE 后 ALTER）：真实执行必定 1054，必须拦
                            r.Status = "error";
                            r.Error = $"字段「{used}」在本脚本第 {addSeq} 条才新增，而这条语句排在第 {s.Seq} 条：真实执行会先跑这条，" +
                                      "库里还没有该字段，必然报 1054 Unknown column。请把加字段的 ALTER 移到这条语句之前。";
                            results.Add(r);
                            continue;
                        }
                    }
                    // 预演安全闸 ②：目标是**非事务表**（MyISAM/MEMORY…）时，DML 真跑就回滚不掉，直接跳过
                    if (dryRun && (s.Kind == "dml" || s.Kind == "dql") && !string.IsNullOrWhiteSpace(s.Target))
                    {
                        string t2 = CleanTable(s.Target);
                        if (!t2.Contains('.'))
                        {
                            string eng = TableEngine(cn, tx, database, t2, engineCache);
                            if (eng.Length > 0 && !eng.Equals("InnoDB", StringComparison.OrdinalIgnoreCase))
                            {
                                r.Status = "skipped";
                                r.Error = $"预演：表 {t2} 是 {eng} 引擎，不支持事务回滚 —— 未执行、未验证（在 InnoDB 表上才能预演）";
                                results.Add(r);
                                continue;
                            }
                        }
                    }
                    // 预演只在事务里真跑 DML/DQL（跑完回滚）。DDL/DCL 会隐式提交、回滚不掉，绝不能真跑 ——
                    // 但**也不能不看**：用 PREPARE 让 MySQL 自己解析这条语句（只编译不执行），
                    // 这样 "alter tableXXX"（少空格）、"insert ... select * 列数不匹配" 这类
                    // 只有 MySQL 才会发现的错误，在检核阶段就能暴露出来。
                    if (dryRun && s.Kind != "dml" && s.Kind != "dql")
                    {
                        string prep = "scr_check_" + s.Seq;
                        try
                        {
                            using (var setv = cn.CreateCommand())
                            {
                                Attach(setv);
                                setv.CommandText = "set @scr_check_sql = @q";
                                setv.Parameters.AddWithValue("@q", s.Text);
                                setv.ExecuteNonQuery();
                            }
                            using (var pc = cn.CreateCommand())
                            {
                                Attach(pc);
                                pc.CommandText = "prepare " + prep + " from @scr_check_sql";
                                pc.ExecuteNonQuery();
                            }
                            r.Status = "skipped";
                            r.Error = "预演：DDL/DCL 未真执行（隐式提交回滚不掉），已用 PREPARE 让 MySQL 校验语法通过";
                        }
                        catch (Exception ex)
                        {
                            string em = ex.Message;
                            if ((DependsOnNewTable(s.Text, s.Target) || PriorDestructive(s.Target, s.Seq))
                                && (MissingObject(em) || RedeclareOnOldTable(em)))
                            {
                                r.Status = "skipped";
                                r.Error = PriorDestructive(s.Target, s.Seq) && (RedeclareOnOldTable(em) || MissingObject(em))
                                    ? "预演：本脚本前面已对这张表做过 DROP / TRUNCATE / DELETE，预演按要求不真执行前面的语句，"
                                      + "所以这里“再加主键/加列/建索引”会撞上旧定义 —— 无法预演，请在测试环境验证整脚本（真实执行按顺序是先清后加）"
                                    : "预演：依赖本脚本新建/改名的表（DDL 未真执行），无法预演 —— 请在测试环境验证整脚本";
                            }
                            else if (em.IndexOf("prepared statement protocol", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                r.Status = "skipped";
                                r.Error = "预演：该语句类型无法用 PREPARE 校验，未验证（请到测试环境真实验证）";
                            }
                            else
                            {
                                r.Status = "error";
                                string ex1 = em.Length > 900 ? em.Substring(0, 900) : em;
                                if (PriorDataClearOnly(s.Target, s.Seq) && (RedeclareOnOldTable(em) || MissingObject(em)))
                                    ex1 += "｜提示：本脚本前面只有 TRUNCATE / DELETE（只清数据、不改结构），旧的主键/列/索引还在，"
                                         + "所以这里“再加”必然冲突。要重建结构请先用 drop primary key / drop column / drop index，"
                                         + "或改成 drop table + create table（预演不执行 DDL，最终以测试环境验证为准）。";
                                r.Error = ex1;
                            }
                        }
                        finally
                        {
                            try { using var dc = cn.CreateCommand(); dc.CommandText = "deallocate prepare " + prep; dc.ExecuteNonQuery(); }
                            catch { /* 没建成就没什么可释放的 */ }
                        }
                        results.Add(r);
                        continue;
                    }
                    using var cmd = cn.CreateCommand(); Attach(cmd);
                    cmd.CommandText = s.Text;
                    cmd.CommandTimeout = Math.Max(60, commandTimeoutSec);
                    if (tx != null) cmd.Transaction = tx;
                    if (s.Kind == "dql")
                    {
                        using var rd = cmd.ExecuteReader();
                        long n = 0;
                        while (rd.Read()) n++;
                        r.Affected = n;
                    }
                    else
                    {
                        r.Affected = cmd.ExecuteNonQuery();
                        if (r.Affected < 0) r.Affected = 0;
                    }
                    r.Status = "ok";
                }
                catch (Exception ex)
                {
                    string em = ex.Message;
                    if (dryRun && DependsOnNewTable(s.Text, s.Target) && MissingObject(em))
                    {
                        r.Status = "skipped";
                        r.Error = "预演：依赖本脚本新建/改名的表（DDL 未真执行），无法预演 —— 请在测试环境验证整脚本";
                    }
                    else
                    {
                        r.Status = "error";
                        r.Error = em.Length > 900 ? em.Substring(0, 900) : em;
                    }
                }
                sw.Stop();
                r.DurationMs = sw.ElapsedMilliseconds;
                // 看门狗已判超时并 KILL：MySQL 对被 KILL 的 SELECT 可能“成功返回 1”，
                // 这条结果不能算成功，必须标成不可信，否则界面会误以为跑完了。
                if (r.Status == "ok" && aborted != null && aborted())
                {
                    r.Status = "skipped";
                    r.Error = "执行超时被中止：语句可能已被 KILL，返回值不可信，请核对结果";
                }
                results.Add(r);
                onEach?.Invoke(stmts.IndexOf(s) + 1, r);
                if (r.Status == "error" && stopOnError && !dryRun)
                {
                    foreach (var rest in stmts.Skip(stmts.IndexOf(s) + 1))
                        results.Add(new StmtResult { Seq = rest.Seq, StatementText = rest.Text, Type = rest.Type, Status = "skipped", Error = "前一条失败，已中止" });
                    break;
                }
            }
            if (tx != null)
            {
                tx.Rollback();
                tx.Dispose();
                tx = null;
                foreach (var r in results)
                {
                    if (r.Status == "ok") r.Error = "预演：已在事务内执行并回滚，未真正生效";
                }
                // 金丝雀比对：结构在预演期间变了 → 大声报警（正常情况绝不会变）
                foreach (var kv in sigBefore)
                {
                    string now2 = ColSig(cn, tx, database, kv.Key);
                    if (now2 != kv.Value)
                        Console.Error.WriteLine($"[dry][ALERT] 预演期间表 {kv.Key} 结构发生变化！before={kv.Value} after={now2} " +
                                                "(预演只做 PREPARE，正常不会改结构；请查是否有别的会话/工具在改这张表)");
                }
                // 留一行痕迹，便于事后核对“预演到底跑了几条、涉及哪些引擎”
                Console.Error.WriteLine($"[dry] db={database} stmts={results.Count} ran={results.Count(x => x.Status == "ok")} " +
                                        $"skipped={results.Count(x => x.Status == "skipped")} error={results.Count(x => x.Status == "error")} " +
                                        $"engines=[{string.Join(",", engineCache.Values.Distinct())}]");
            }
        }
        finally
        {
            tx?.Dispose();
        }
        return results;
    }
}
