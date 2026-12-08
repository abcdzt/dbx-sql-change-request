using System.Data.Common;
using System.Text;
using MySqlConnector;

namespace SqlChangeRequest;

/// <summary>业务逻辑：用户 / 环境 / 申请 / 审批 / 执行，全部读写审核库。</summary>
public sealed partial class Service
{
    public AuditStore Store { get; }
    public SessionTable Sessions { get; } = new();

    public Service(AuditStore store) => Store = store;

    static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    static string Host() => Environment.MachineName;

    /* ================= 初始化 ================= */

    public bool Initialized()
    {
        try
        {
            using var cn = Store.Open();
            var o = AuditStore.Scalar(cn, "select count(*) from scr_user");
            return o != null && Convert.ToInt32(o) > 0;
        }
        catch { return false; }
    }

    public object Status()
    {
        string err = "";
        bool ok = false;
        var missing = new List<string>();
        int users = 0;
        if (!Store.ConfigFileExists)
        {
            // 还没配置过：不去碰数据库（避免第一次打开就建出空文件/连错库）
            return new
            {
                configured = false, savedConfig = false, provider = "", describe = "尚未配置审核库",
                configPath = Store.ConfigPath, reachable = false, error = "", initialized = false, userCount = 0,
                missingTables = new List<string>(), host = "", port = 3306, username = "", hasPassword = false,
                sqlitePath = Store.Cfg.SqlitePath, connectionId = "", connectionName = "", database = "",
                logPath = Path.Combine(Store.PluginDir, "sidecar.log"),
            };
        }
        try
        {
            using var cn = Store.Open();
            ok = true;
            missing = Store.MissingTables();
            var o = AuditStore.Scalar(cn, "select count(*) from scr_user");
            users = o == null ? 0 : Convert.ToInt32(o);
        }
        catch (Exception ex) { err = ex.Message; }
        return new
        {
            configured = true,
            savedConfig = true,
            provider = Store.Cfg.Provider,
            describe = Store.Describe(),
            configPath = Store.ConfigPath,
            reachable = ok,
            error = err,
            initialized = ok && users > 0,
            userCount = users,
            missingTables = missing,
            host = Store.Cfg.Host,
            port = Store.Cfg.Port,
            username = Store.Cfg.Username,
            hasPassword = !string.IsNullOrEmpty(Store.Cfg.PasswordEnc),
            sqlitePath = Store.Cfg.SqlitePath,
            connectionId = Store.Cfg.ConnectionId,
            connectionName = Store.Cfg.ConnectionName,
            database = Store.Cfg.Database,
            logPath = Path.Combine(Store.PluginDir, "sidecar.log"),
        };
    }

    /// <summary>写入审核库配置：口令用 DPAPI 加密后落在本机 plugin-data/config.json（不传口令时保留原值）。</summary>
    public StoreConfig ApplyConfig(StoreConfig cfg, string? plainPassword)
    {
        if (cfg.Provider != "sqlite" && cfg.Provider != "mysql") throw new InvalidOperationException("provider 只能是 sqlite 或 mysql");
        var old = Store.Cfg;
        if (cfg.Provider == "mysql")
        {
            if (string.IsNullOrWhiteSpace(cfg.Host) && string.IsNullOrWhiteSpace(cfg.ConnectionId))
                throw new InvalidOperationException("请填写审核库的地址、账号、口令（或选一个 DBX 已保存连接）");
            if (string.IsNullOrWhiteSpace(cfg.Database)) throw new InvalidOperationException("请填写审核库名（不存在且账号有权限时会自动创建）");
            if (cfg.Port <= 0) cfg.Port = 3306;
            cfg.PasswordEnc = !string.IsNullOrEmpty(plainPassword)
                ? Secrets.Protect(plainPassword!)
                : (cfg.Host == old.Host && cfg.Username == old.Username ? old.PasswordEnc : "");
            if (cfg.Host == old.Host && cfg.Username == old.Username && string.IsNullOrEmpty(cfg.PasswordEnc) && !string.IsNullOrEmpty(old.PasswordEnc))
                cfg.PasswordEnc = old.PasswordEnc;
        }
        if (string.IsNullOrWhiteSpace(cfg.SqlitePath)) cfg.SqlitePath = Store.DefaultSqlitePath;
        Store.Cfg = cfg;
        Store.Save();
        return cfg;
    }

    public object Configure(StoreConfig cfg, bool initSchema, string? plainPassword)
    {
        ApplyConfig(cfg, plainPassword);
        if (initSchema) Store.EnsureSchema();
        return Status();
    }

    /// <summary>
    /// 把当前审核库的数据迁移到新审核库（管理员改连接时用）。
    /// 目标库先建表建索引，再**先清空同名表**、按批插入（审核库链路每次往返 ~80ms，所以用多值 insert 分批，不逐行插）。
    /// </summary>
    public object MigrateStore(Session s, StoreConfig target, string? plainPassword)
    {
        RequireAdmin(s);
        var cur = Store.Cfg;
        if (cur == null || string.IsNullOrWhiteSpace(cur.Database))
            throw new InvalidOperationException("当前还没配置审核库，没有可迁移的数据");
        bool same = string.Equals(cur.Database, target.Database, StringComparison.OrdinalIgnoreCase)
                    && string.Equals((cur.Host ?? "").Trim(), (target.Host ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                    && (cur.Port <= 0 ? 3306 : cur.Port) == (target.Port <= 0 ? 3306 : target.Port);
        if (same) throw new InvalidOperationException("目标和当前审核库是同一个连接，无需迁移");

        string[] tables = { "scr_user", "scr_level", "scr_module", "scr_flow", "scr_env", "scr_env_db",
                            "scr_rollout", "scr_request", "scr_action", "scr_exec_log", "scr_audit" };
        var report = new List<object>();
        int total = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var oldCn = Store.Open();
        using var newCn = AuditStore.OpenArbitrary(target, plainPassword);
        bool targetMySql = !string.Equals(target.Provider, "sqlite", StringComparison.OrdinalIgnoreCase);
        AuditStore.ApplySchema(newCn);                                   // 目标建表（幂等）
        AuditStore.EnsureIndexesOn(newCn, target.Database, targetMySql);  // 目标建索引
        foreach (var t in tables)
        {
            var rows = AuditStore.Query(oldCn, "select * from " + t);
            var cols = AuditStore.ColumnsOf(newCn, t, targetMySql, target.Database)
                .Where(c => rows.Count == 0 || rows[0].ContainsKey(c)).ToList();
            if (rows.Count == 0 || cols.Count == 0) { report.Add(new { table = t, rows = 0 }); continue; }
            AuditStore.Exec(newCn, "delete from " + t);              // 目标同名表清空后全量覆盖
            int done = BulkInsert(newCn, t, cols, rows);
            total += done;
            report.Add(new { table = t, rows = done });
        }
        sw.Stop();
        try
        {
            using var auditCn = Store.Open();
            Audit(auditCn, s.User.Username, "storeMigrate", $"{target.Host}:{target.Port}/{target.Database}",
                $"从 {cur.Host}:{cur.Port}/{cur.Database} 迁移 {total} 行、{report.Count(t => ReportRows(t) > 0)} 张表，耗时 {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex) { Console.Error.WriteLine("[migrate] audit skipped: " + ex.Message.Split('\n')[0]); }
        return new
        {
            ok = true, totalRows = total, elapsedMs = sw.ElapsedMilliseconds,
            source = $"{cur.Host}:{cur.Port}/{cur.Database}",
            target = $"{target.Host}:{target.Port}/{target.Database}",
            tables = report,
        };
    }

    /// <summary>取迁移报表里的行数（报表是匿名对象，用反射读，避免 dynamic 绑定开销）。</summary>
    static int ReportRows(object entry)
    {
        try
        {
            var p = entry.GetType().GetProperty("rows");
            return p == null ? 0 : Convert.ToInt32(p.GetValue(entry) ?? 0);
        }
        catch { return 0; }
    }

    /// <summary>分批多值插入（每批参数总量控制在 400 以内，兼顾往返与参数上限）。</summary>
    static int BulkInsert(System.Data.Common.DbConnection cn, string table, List<string> cols, List<Dictionary<string, object?>> rows)
    {
        int perStmt = Math.Max(1, 400 / Math.Max(1, cols.Count));
        int done = 0;
        for (int i = 0; i < rows.Count; i += perStmt)
        {
            var chunk = rows.Skip(i).Take(perStmt).ToList();
            var sb = new System.Text.StringBuilder("insert into " + table + " (" + string.Join(", ", cols) + ") values ");
            var ps = new List<(string Name, object? Value)>();
            for (int r = 0; r < chunk.Count; r++)
            {
                if (r > 0) sb.Append(", ");
                sb.Append('(');
                for (int c = 0; c < cols.Count; c++)
                {
                    if (c > 0) sb.Append(", ");
                    string pn = "@p" + r + "_" + c;
                    sb.Append(pn);
                    ps.Add((pn, chunk[r].TryGetValue(cols[c], out var v) ? v : null));
                }
                sb.Append(')');
            }
            AuditStore.Exec(cn, sb.ToString(), ps.ToArray());
            done += chunk.Count;
        }
        return done;
    }

    /// <summary>自检：插件版本期望的审核库结构与实际库是否一致（管理员）。</summary>
    public object SchemaCheck(Session s)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        return Store.CheckSchema(cn, Store.IsMySql, Store.Cfg.Database);
    }

    /// <summary>一条明细的列值（列名见 ExecLogColumns，两处必须同长）。</summary>
    static object?[] ExecLogValues(string requestId, string db, int seq, string stmtText, string stmtType,
                                   string status, long affected, long durationMs, long connectMs, string error, string at)
        => new object?[]
        {
            AuditStore.NewId("l"), requestId, db, seq, stmtText, stmtType, status,
            affected, durationMs, connectMs, error, at,
        };

    /// <summary>
    /// 一次写多行明细（大脚本必备）：一条 800 行的脚本 × 16 个库 = 12800 行，
    /// 逐行 insert 在窄链路上就是 12800 次往返（≈17 分钟）；按 200 行一批只要 64 次。
    /// </summary>
    static void InsertExecLogMany(System.Data.Common.DbConnection cn, string requestId, string db,
                                  IReadOnlyList<StmtResult> rows, long connectMs, string at)
    {
        if (rows == null || rows.Count == 0) return;
        var cols = ExecLogColumns;
        // 12 个参数/行：MySQL 单条语句最多 65535 个占位符，200 行=2400，安全；
        // SQLite 老版本变量上限 999，按 40 行走（=480）。
        int per = cn is MySqlConnection ? 200 : 40;
        for (int start = 0; start < rows.Count; start += per)
        {
            int n = Math.Min(per, rows.Count - start);
            var sb = new System.Text.StringBuilder("insert into scr_exec_log (").Append(string.Join(",", cols)).Append(") values ");
            var ps = new List<(string, object?)>(n * cols.Length);
            for (int i = 0; i < n; i++)
            {
                var x = rows[start + i];
                var vals = ExecLogValues(requestId, db, x.Seq, x.StatementText, x.Type, x.Status,
                                         x.Affected, x.DurationMs, connectMs, x.Error, at);
                if (vals.Length != cols.Length)
                    throw new InvalidOperationException("scr_exec_log 列名与值数量不一致（代码 bug，请报告）");
                if (i > 0) sb.Append(',');
                sb.Append('(');
                for (int j = 0; j < vals.Length; j++)
                {
                    if (j > 0) sb.Append(',');
                    string pn = "@p" + i + "_" + j;
                    sb.Append(pn);
                    ps.Add((pn, vals[j]));
                }
                sb.Append(')');
            }
            AuditStore.Exec(cn, sb.ToString(), ps.ToArray());
        }
    }

    /// <summary>
    /// 写执行明细的**唯一入口**：列名和值来自同一条语句的同一份定义，不会再出现
    /// 「列写了 12 个、值只给 11 个」这种手写 SQL 与表结构对不上的问题（v1.0.56 的 1136 事故）。
    /// </summary>
    static void InsertExecLog(System.Data.Common.DbConnection cn, System.Data.Common.DbTransaction? tx,
                              string requestId, string db, int seq, string stmtText, string stmtType,
                              string status, long affected, long durationMs, long connectMs, string error, string at)
    {
        var cols = ExecLogColumns;
        object?[] vals = ExecLogValues(requestId, db, seq, stmtText, stmtType, status,
                                       affected, durationMs, connectMs, error, at);
        if (cols.Length != vals.Length)
            throw new InvalidOperationException("scr_exec_log 列名与值数量不一致（代码 bug，请报告）");
        using var cmd = cn.CreateCommand();
        if (tx != null) cmd.Transaction = tx;
        var sb = new System.Text.StringBuilder("insert into scr_exec_log (").Append(string.Join(",", cols)).Append(") values (");
        for (int i = 0; i < cols.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("@p").Append(i);
        }
        sb.Append(')');
        cmd.CommandText = sb.ToString();
        for (int i = 0; i < cols.Length; i++)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = "@p" + i;
            p.Value = vals[i] ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        cmd.ExecuteNonQuery();
    }

    static readonly string[] ExecLogColumns =
    {
        "id", "request_id", "db_name", "seq_no", "statement_text", "stmt_type",
        "status", "affected", "duration_ms", "connect_ms", "error", "at",
    };

    /// <summary>
    /// 代码里的写入 SQL 与审核库结构是否真的对得上：在事务里真写一条明细再回滚。
    /// 「库结构自检」只比 DDL（表/列/索引），**看不到 C# 里手写 SQL 的列值个数** ——
    /// v1.0.56 的 1136 就是结构全绿、代码写错，这里补上这道运行时自检。
    /// </summary>
    public object SelfTest()
    {
        try
        {
            using var cn = Store.Open();
            using var tx = cn.BeginTransaction();
            try
            {
                InsertExecLog(cn, tx, "selftest", "selftest_db", 0, "select 1", "DQL", "ok", 0, 0, 0, "", Now());
                tx.Rollback();
            }
            catch { try { tx.Rollback(); } catch { } throw; }
            return new { ok = true, error = "", at = Now() };
        }
        catch (Exception ex)
        {
            Program.Log("[selftest] 写入自检失败：" + ex.Message.Split('\n')[0]);
            return new { ok = false, error = ex.Message.Split('\n')[0], at = Now() };
        }
    }

    /// <summary>
    /// 按自检结果执行增量升级（管理员）：只建表/加列/建索引，绝不删列删表，数据不动。
    /// 升完再自检一次并把结构版本写成当前插件版本。
    /// </summary>
    public object SchemaUpgrade(Session s)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        var before = Store.CheckSchema(cn, Store.IsMySql, Store.Cfg.Database);
        var plan = PlanOf(before);
        var applied = Store.UpgradeSchema(cn, plan);
        AuditStore.MetaSet(cn, "schema_version", AuditStore.PluginSchemaVersion);
        var after = Store.CheckSchema(cn, Store.IsMySql, Store.Cfg.Database);
        int okN = applied.Count(x => DdlOk(x));
        Audit(Store.Open(), s.User.Username, "storeSchemaUpgrade",
            $"{Store.Cfg.Host}:{Store.Cfg.Port}/{Store.Cfg.Database}",
            $"插件 {AuditStore.PluginSchemaVersion}：执行 {plan.Count} 条增量 DDL（成功 {okN}），升级后仍待处理 {PlanOf(after).Count} 项");
        return new { plan, applied, after };
    }

    static List<string> PlanOf(object report)
    {
        var list = new List<string>();
        try
        {
            var v = report.GetType().GetProperty("plan")?.GetValue(report) as System.Collections.IEnumerable;
            if (v != null) foreach (var x in v) if (x != null) list.Add(x.ToString()!);
        }
        catch { }
        return list;
    }

    static bool DdlOk(object entry)
    {
        try
        {
            var p = entry.GetType().GetProperty("ok");
            return p != null && p.GetValue(entry) is bool b && b;
        }
        catch { return false; }
    }

    /// <summary>用给定（或已保存的）连接信息试连审核库：只读探测，不建表。</summary>
    /// <summary>导出"审核库连接串"：管理员配好审核库、登录后在界面里导出，发给同事导入。</summary>
    public object ExportBundle(Session s, bool includePassword)
    {
        RequireAdmin(s);
        var cfg = Store.Cfg;
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.Database))
            throw new InvalidOperationException("审核库还没配置好，无法导出连接串");
        string pw = "";
        if (includePassword)
        {
            pw = cfg.UseManualConnection
                ? Secrets.Unprotect(cfg.PasswordEnc)
                : Store.Dbx.WithPassword(cfg.ConnectionId).Item2;
        }
        var payload = new
        {
            v = 1,
            provider = string.IsNullOrWhiteSpace(cfg.Provider) ? "mysql" : cfg.Provider,
            host = cfg.Host, port = cfg.Port <= 0 ? 3306 : cfg.Port, user = cfg.Username,
            database = cfg.Database, sqlitePath = cfg.SqlitePath,
            password = includePassword ? pw : "",
            hasPassword = includePassword && !string.IsNullOrEmpty(pw) || (includePassword == false && cfg.UseManualConnection && !string.IsNullOrWhiteSpace(cfg.PasswordEnc)),
            exportedAt = Now(), exportedBy = s.User.Username,
        };
        string bundle = Secrets.ProtectBundle(System.Text.Json.JsonSerializer.Serialize(payload));
        if (string.IsNullOrEmpty(bundle)) throw new InvalidOperationException("连接串生成失败");
        try
        {
            Audit(Store.Open(), s.User.Username, "storeExportBundle",
                $"{payload.provider}://{cfg.Host}:{payload.port}/{cfg.Database}",
                includePassword ? "含口令（等同于该账号凭据，注意保密）" : "不含口令");
        }
        catch (Exception ex) { Console.Error.WriteLine("[bundle] audit skipped: " + ex.Message.Split('\n')[0]); }
        return new
        {
            bundle, includePassword,
            host = payload.host, port = payload.port, user = payload.user, database = payload.database, provider = payload.provider,
            warning = includePassword
                ? "这条串里含审核库口令（AES-GCM 混淆，非密钥隔离）：谁拿到它、又装了本插件，就能解出该口令。请只发给需要用的人，并建议给审核库用一个只对 scr_* 表有权限的专用账号。"
                : "这条串里不含口令：同事导入后还要自己填一次审核库口令（适合每人一个审核库账号的场景）。",
        };
    }

    /// <summary>导入管理员给的连接串（无需登录，只是把连接写到本机配置）。</summary>
    public object ImportBundle(string bundle)
    {
        string json = Secrets.UnprotectBundle(bundle ?? "");
        if (string.IsNullOrEmpty(json))
            throw new InvalidOperationException("连接串无效或已损坏（请确认复制完整，包含开头的 SCR1:）");
        System.Text.Json.JsonElement el;
        try
        {
            el = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
        }
        catch (Exception ex) { throw new InvalidOperationException("连接串内容无法解析：" + ex.Message.Split('\n')[0]); }
        string Get(string k) => el.TryGetProperty(k, out var v) ? (v.GetString() ?? "") : "";
        int GetN(string k)
        {
            try { return el.TryGetProperty(k, out var v) ? v.GetInt32() : 0; } catch { return 0; }
        }
        var cfg = new StoreConfig
        {
            Provider = string.IsNullOrWhiteSpace(Get("provider")) ? "mysql" : Get("provider"),
            Host = Get("host"), Port = GetN("port") <= 0 ? 3306 : GetN("port"),
            Username = Get("user"), Database = Get("database"), SqlitePath = Get("sqlitePath"),
            AutoCreateDatabase = true,
        };
        string pw = Get("password");
        ApplyConfig(cfg, string.IsNullOrEmpty(pw) ? null : pw);   // 口令在本机按 DPAPI 存，不落审核库
        bool reachable = false; string err = "";
        if (cfg.Provider == "mysql")
        {
            try { using var cn = Store.Open(ensureDatabase: false); reachable = true; }
            catch (Exception ex) { err = ex.Message.Split('\n')[0]; }
        }
        try
        {
            Audit(Store.Open(), "import", "storeImportBundle", $"{cfg.Provider}://{cfg.Host}:{cfg.Port}/{cfg.Database}",
                reachable ? "导入连接串并试连成功" : "导入连接串，试连失败：" + err);
        }
        catch (Exception ex) { Console.Error.WriteLine("[bundle] audit skipped: " + ex.Message.Split('\n')[0]); }
        return new
        {
            ok = true, provider = cfg.Provider, host = cfg.Host, port = cfg.Port, user = cfg.Username, database = cfg.Database,
            hasPassword = !string.IsNullOrEmpty(pw), reachable, error = err,
            hint = string.IsNullOrEmpty(pw)
                ? "这条连接串不含口令：请在上面的「口令」输入框里填审核库口令，再点「保存连接并建表」。"
                : (reachable ? "已导入并试连成功，直接填自己的账号口令登录即可。" : "已导入，但试连失败：" + err),
        };
    }

    public object TestConnection(StoreConfig incoming, string? plainPassword)
    {
        var saved = Store.Cfg;
        ApplyConfig(incoming, plainPassword);
        try
        {
            using var cn = Store.Open(ensureDatabase: false);
            string ver = AuditStore.Scalar(cn, "select version()")?.ToString() ?? "";
            var dbs = new List<string>();
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = "select schema_name from information_schema.schemata where schema_name not in ('information_schema','mysql','performance_schema','sys') order by schema_name";
                using var r = cmd.ExecuteReader();
                while (r.Read()) dbs.Add(r.GetString(0));
            }
            bool exists = dbs.Any(d => string.Equals(d, Store.Cfg.Database, StringComparison.OrdinalIgnoreCase));
            var missing = Store.MissingTables();
            return new
            {
                ok = true,
                version = ver,
                databaseExists = exists,
                missingTables = missing,
                userCount = Convert.ToInt32(AuditStore.Scalar(cn, "select count(*) from scr_user") ?? 0),
                databases = dbs,
                describe = Store.Describe(),
            };
        }
        catch (Exception ex)
        {
            Store.Cfg = saved; Store.Save();   // 试连失败不落坏配置
            throw new InvalidOperationException(ex.Message);
        }
    }

    /// <summary>首次建立审核库：建表 + 创建固定的初始管理员 admin/admin123（必须原样输入才会执行）。</summary>
    public object Init(string username, string password, string displayName)
    {
        if (!string.Equals(username, "admin", StringComparison.Ordinal) || password != "admin123")
            throw new InvalidOperationException("初始管理员固定为 admin / admin123，请按此输入后再建立（登录后可立即修改口令）");
        Store.EnsureSchema();
        using var cn = Store.Open();
        var o = AuditStore.Scalar(cn, "select count(*) from scr_user");
        bool created = false;
        if (o == null || Convert.ToInt32(o) == 0)
        {
            var u = new UserDto
            {
                Id = AuditStore.NewId("u"),
                Username = "admin",
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "管理员" : displayName,
                Roles = new List<string> { Roles.Admin, Roles.Requester, Roles.Approver, Roles.Executor },
                Enabled = true,
                CreatedAt = Now(),
                CreatedBy = "init",
            };
            InsertUser(cn, u, "admin123", true);
            Audit(cn, "system", "init", "审核库", "初始化审核库并创建管理员 admin（口令 admin123，登录后请修改）");
            created = true;
        }
        return new { initialized = true, adminCreated = created, adminUser = "admin", store = Store.Describe() };
    }

    /* ================= 认证 ================= */

    UserDto? FindUser(System.Data.Common.DbConnection cn, string username)
    {
        var rows = AuditStore.Query(cn, "select * from scr_user where username=@u", ("@u", username));
        return rows.Count == 0 ? null : MapUser(rows[0]);
    }

    static UserDto MapUser(Dictionary<string, object?> r) => new()
    {
        Id = AuditStore.S(r, "id"),
        Username = AuditStore.S(r, "username"),
        DisplayName = AuditStore.S(r, "display_name"),
        Roles = AuditStore.S(r, "roles").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        Enabled = AuditStore.I(r, "enabled") == 1,
        CreatedAt = AuditStore.S(r, "created_at"),
        CreatedBy = AuditStore.S(r, "created_by"),
        HasPassword = !string.IsNullOrEmpty(AuditStore.S(r, "pwd_hash")),
        MustChangePwd = AuditStore.I(r, "must_change_pwd") == 1,
    };

    /// <summary>登录。带了连接信息就先用它落配置（“输入审核库信息 + 自己的账号口令，直接连接”）。</summary>
    public object Login(string username, string password, StoreConfig? conn = null, string? connPassword = null)
    {
        if (conn != null && (conn.Provider == "mysql" ? !string.IsNullOrWhiteSpace(conn.Host) : true))
        {
            try { ApplyConfig(conn, connPassword); }
            catch (Exception ex) { throw new InvalidOperationException("审核库连接信息不完整：" + ex.Message); }
        }
        using var cn = Store.Open();
        var u = FindUser(cn, username) ?? throw new InvalidOperationException("用户名或口令不正确");
        if (!u.Enabled) throw new InvalidOperationException("该账号已被停用");
        var rows = AuditStore.Query(cn, "select pwd_hash from scr_user where id=@id", ("@id", u.Id));
        string hash = rows.Count > 0 ? AuditStore.S(rows[0], "pwd_hash") : "";
        if (!Password.Verify(password, hash)) throw new InvalidOperationException("用户名或口令不正确");
        var s = Sessions.Create(u, Host());
        Audit(cn, u.Username, "login", "会话", "登录审核库（" + Store.Describe() + "）");
        return new { token = s.Token, user = u, store = Store.Describe(), initHint = u.Username == "admin", mustChangePwd = u.MustChangePwd };
    }

    public Session Require(string? token)
    {
        var s = Sessions.Get(token ?? "");
        if (s == null) throw new InvalidOperationException("会话已失效，请重新登录");
        return s;
    }

    public object ChangePassword(Session s, string oldPwd, string newPwd)
    {
        if (string.IsNullOrWhiteSpace(newPwd) || newPwd.Length < 6) throw new InvalidOperationException("新口令至少 6 位");
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select pwd_hash from scr_user where id=@id", ("@id", s.User.Id));
        if (rows.Count == 0) throw new InvalidOperationException("用户不存在");
        if (!Password.Verify(oldPwd, AuditStore.S(rows[0], "pwd_hash"))) throw new InvalidOperationException("原口令不正确");
        AuditStore.Exec(cn, "update scr_user set pwd_hash=@h, must_change_pwd=0 where id=@id", ("@h", Password.Hash(newPwd)), ("@id", s.User.Id));
        s.User.MustChangePwd = false;
        Audit(cn, s.User.Username, "changePassword", s.User.Username, "修改本人登录口令");
        return new { ok = true };
    }

    public void Logout(Session s)
    {
        Sessions.Drop(s.Token);
        try { using var cn = Store.Open(); Audit(cn, s.User.Username, "logout", "会话", ""); } catch { }
    }

    /* ================= 用户管理 ================= */

    public List<UserDto> Users(Session s)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        return AuditStore.Query(cn, "select * from scr_user order by username").Select(MapUser).ToList();
    }

    void InsertUser(System.Data.Common.DbConnection cn, UserDto u, string password, bool mustChange = false)
    {
        AuditStore.Exec(cn,
            @"insert into scr_user (id, username, display_name, pwd_hash, roles, enabled, must_change_pwd, created_at, created_by)
              values (@id, @un, @dn, @ph, @ro, @en, @mc, @ca, @cb)",
            ("@id", u.Id), ("@un", u.Username), ("@dn", u.DisplayName),
            ("@ph", string.IsNullOrWhiteSpace(password) ? "" : Password.Hash(password)),
            ("@ro", string.Join(",", u.Roles)), ("@en", u.Enabled ? 1 : 0), ("@mc", mustChange ? 1 : 0),
            ("@ca", string.IsNullOrWhiteSpace(u.CreatedAt) ? Now() : u.CreatedAt), ("@cb", u.CreatedBy));
    }

    /// <summary>批量新增用户：每行 `用户名,显示名,口令`（也支持 `用户名,口令`；逗号/制表符/分号均可）。</summary>
    public object BatchAddUsers(Session s, string text, List<string> roles, bool mustChange)
    {
        RequireAdmin(s);
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("没有可解析的内容");
        var roleList = (roles == null || roles.Count == 0) ? new List<string> { Roles.Requester } : roles.Where(r => Roles.All.Contains(r)).Distinct().ToList();
        if (roleList.Count == 0) roleList.Add(Roles.Requester);
        var created = new List<object>();
        var skipped = new List<string>();
        var errors = new List<string>();
        using var cn = Store.Open();
        var existing = AuditStore.Query(cn, "select username from scr_user").Select(x => AuditStore.S(x, "username").ToLowerInvariant()).ToHashSet();
        foreach (var rawLine in text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var parts = line.Split(new[] { ',', '，', '\t', ';', '；' }, StringSplitOptions.None).Select(x => x.Trim()).ToArray();
            if (parts.Length < 2) { errors.Add($"无法解析（至少要有用户名和口令）：{line}"); continue; }
            string username = parts[0];
            string display = parts.Length >= 3 ? parts[1] : parts[0];
            string password = parts.Length >= 3 ? parts[2] : parts[1];
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                errors.Add($"用户名或口令为空：{line}"); continue;
            }
            if (existing.Contains(username.ToLowerInvariant())) { skipped.Add(username + "（已存在）"); continue; }
            try
            {
                var u = new UserDto
                {
                    Id = AuditStore.NewId("u"), Username = username, DisplayName = string.IsNullOrWhiteSpace(display) ? username : display,
                    Roles = roleList, Enabled = true, CreatedAt = Now(), CreatedBy = s.User.Username,
                };
                InsertUser(cn, u, password, mustChange);
                existing.Add(username.ToLowerInvariant());
                created.Add(new { u.Username, u.DisplayName, roles = roleList });
            }
            catch (Exception ex) { errors.Add(username + "：" + ex.Message.Split('\n')[0]); }
        }
        Audit(cn, s.User.Username, "userBatchAdd", $"{created.Count} 个用户",
            $"新增 {created.Count}；跳过 {skipped.Count}；失败 {errors.Count}；角色 {string.Join(",", roleList)}；首登须改密 {(mustChange ? "是" : "否")}");
        return new { ok = true, createdCount = created.Count, created, skipped, errors, roles = roleList, mustChangePwd = mustChange };
    }

    public object SaveUser(Session s, UserDto input, string? password)
    {
        RequireAdmin(s);
        if (string.IsNullOrWhiteSpace(input.Username)) throw new InvalidOperationException("用户名不能为空");
        var roles = input.Roles.Where(r => Roles.All.Contains(r)).Distinct().ToList();
        if (roles.Count == 0) roles.Add(Roles.Requester);
        using var cn = Store.Open();
        var exists = AuditStore.Query(cn, "select id from scr_user where username=@u", ("@u", input.Username));
        if (string.IsNullOrEmpty(input.Id))
        {
            if (exists.Count > 0) throw new InvalidOperationException("用户名已存在：" + input.Username);
            if (string.IsNullOrWhiteSpace(password)) throw new InvalidOperationException("新建用户必须设置口令");
            input.Id = AuditStore.NewId("u");
            input.CreatedAt = Now();
            input.CreatedBy = s.User.Username;
            input.Roles = roles;
            InsertUser(cn, input, password!, true);
            Audit(cn, s.User.Username, "userCreate", input.Username, "角色：" + string.Join(",", roles) + "；首次登录须改密码");
        }
        else
        {
            if (exists.Count > 0 && AuditStore.S(exists[0], "id") != input.Id)
                throw new InvalidOperationException("用户名已存在：" + input.Username);
            AuditStore.Exec(cn,
                "update scr_user set username=@un, display_name=@dn, roles=@ro, enabled=@en where id=@id",
                ("@un", input.Username), ("@dn", input.DisplayName), ("@ro", string.Join(",", roles)),
                ("@en", input.Enabled ? 1 : 0), ("@id", input.Id));
            if (!string.IsNullOrWhiteSpace(password))
                AuditStore.Exec(cn, "update scr_user set pwd_hash=@h, must_change_pwd=1 where id=@id", ("@h", Password.Hash(password!)), ("@id", input.Id));
            Audit(cn, s.User.Username, "userUpdate", input.Username,
                "角色：" + string.Join(",", roles) + (input.Enabled ? "" : "；已停用") + (string.IsNullOrWhiteSpace(password) ? "" : "；重置口令"));
        }
        return new { ok = true, id = input.Id };
    }

    public object DeleteUser(Session s, string id)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select username, roles from scr_user where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("用户不存在");
        string name = AuditStore.S(rows[0], "username");
        if (name == s.User.Username) throw new InvalidOperationException("不能删除当前登录账号");
        if (AuditStore.S(rows[0], "roles").Contains(Roles.Admin))
        {
            var admins = AuditStore.Query(cn, "select id from scr_user where roles like '%admin%' and enabled=1");
            if (admins.Count <= 1) throw new InvalidOperationException("至少需要保留一个启用的管理员");
        }
        AuditStore.Exec(cn, "delete from scr_user where id=@id", ("@id", id));
        Audit(cn, s.User.Username, "userDelete", name, "");
        return new { ok = true };
    }

    /* ================= 环境管理 ================= */

    public List<EnvDto> Envs(Session s, bool onlyEnabled)
    {
        using var cn = Store.Open();
        var sql = "select * from scr_env" + (onlyEnabled ? " where enabled=1" : "") + " order by sort_no, code";
        var list = AuditStore.Query(cn, sql).Select(MapEnv).ToList();
        var flows = FlowRows(cn);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        try { foreach (var c in Store.Dbx.Connections()) names.Add(c.Name); } catch { }
        // 一次取全库信息再在内存里分组（原来每个环境查一次 = 环境越多越慢）
        var dbsByEnv = AuditStore.Query(cn, "select env_id, module_code, enabled from scr_env_db")
            .GroupBy(x => AuditStore.S(x, "env_id"))
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var e in list)
        {
            var flow = FindFlow(flows, e.FlowId);
            e.FlowName = flow == null ? "" : $"{flow.Name}（{flow.FlowNo}）";
            if (flow != null) e.RequiredApprovals = flow.RequiredVotes;   // 审批票数由流程决定
            e.ConnectionFound = names.Contains(e.ConnName);
            var dbs = dbsByEnv.TryGetValue(e.Id, out var dl) ? dl : new List<Dictionary<string, object?>>();
            var on = dbs.Where(x => AuditStore.I(x, "enabled") == 1).ToList();
            e.DbCount = on.Count;
            e.Modules = string.Join("、", on.GroupBy(x => AuditStore.S(x, "module_code"))
                .Select(g => $"{g.Key}({g.Count()})"));
            e.ConnPwdEnc = "";   // 密文不出后端：界面只知道“是否已存密码”
        }
        return list;
    }

    /* ================= 环境下的库（模块 × 分片） ================= */

    static EnvDbDto MapEnvDb(Dictionary<string, object?> r) => new()
    {
        Id = AuditStore.S(r, "id"),
        EnvId = AuditStore.S(r, "env_id"),
        EnvCode = AuditStore.S(r, "env_code"),
        ModuleCode = AuditStore.S(r, "module_code"),
        ModuleName = AuditStore.S(r, "module_name"),
        DbName = AuditStore.S(r, "db_name"),
        Shard = AuditStore.I(r, "shard"),
        ConnName = AuditStore.S(r, "conn_name"),
        Host = AuditStore.S(r, "host"),
        Port = AuditStore.I(r, "port"),
        User = AuditStore.S(r, "user"),
        PwdEnc = AuditStore.S(r, "pwd_enc"),
        HasPwd = !string.IsNullOrEmpty(AuditStore.S(r, "pwd_enc")),
        FlowId = AuditStore.S(r, "flow_id"),
        Enabled = AuditStore.I(r, "enabled") == 1,
        SortNo = AuditStore.I(r, "sort_no"),
        Remark = AuditStore.S(r, "remark"),
        CreatedAt = AuditStore.S(r, "created_at"),
        CreatedBy = AuditStore.S(r, "created_by"),
    };

    public List<EnvDbDto> EnvDbs(Session s, string envId, bool onlyEnabled)
    {
        using var cn = Store.Open();
        var sql = "select * from scr_env_db where env_id=@e" + (onlyEnabled ? " and enabled=1" : "") + " order by module_code, shard, db_name";
        var list = AuditStore.Query(cn, sql, ("@e", envId)).Select(MapEnvDb).ToList();
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        try { foreach (var c in Store.Dbx.Connections()) names.Add(c.Name); } catch { }
        foreach (var d in list) d.ConnectionFound = names.Contains(string.IsNullOrWhiteSpace(d.ConnName) ? "" : d.ConnName);
        var flowDict = FlowRows(cn).ToDictionary(f => f.Id, f => f);
        foreach (var d in list)
        {
            d.PwdEnc = "";   // 密文不出后端
            if (!string.IsNullOrWhiteSpace(d.FlowId) && flowDict.TryGetValue(d.FlowId, out var f))
                d.FlowName = $"{f.Name}（{f.FlowNo}）";
        }
        return list;
    }

    public object SaveEnvDb(Session s, EnvDbDto d, string? plainPwd = null, bool clearPwd = false)
    {
        RequireAdmin(s);
        if (string.IsNullOrWhiteSpace(d.DbName)) throw new InvalidOperationException("库名不能为空");
        if (string.IsNullOrWhiteSpace(d.ModuleCode)) throw new InvalidOperationException("模块标识（module_code）不能为空");
        using var cn = Store.Open();
        var env = LoadEnv(cn, d.EnvId);
        if (!string.IsNullOrEmpty(plainPwd))
        {
            d.PwdEnc = Secrets.ProtectShared(plainPwd!);
            if (string.IsNullOrEmpty(d.PwdEnc)) throw new InvalidOperationException("口令加密失败，未保存");
        }
        else if (clearPwd) d.PwdEnc = "";
        else if (!string.IsNullOrEmpty(d.Id))
        {
            var old = AuditStore.Query(cn, "select pwd_enc from scr_env_db where id=@id", ("@id", d.Id));
            if (old.Count > 0) d.PwdEnc = AuditStore.S(old[0], "pwd_enc");
        }
        // 审批流程绑在「模块」上：同环境同模块（含各分片）必须共用一个流程
        if (!string.IsNullOrWhiteSpace(d.FlowId))
        {
            var flow = FindFlow(FlowRows(cn), d.FlowId);
            if (flow == null) throw new InvalidOperationException("关联的审批流程不存在，请重新选择");
            var other = AuditStore.Query(cn, "select flow_id from scr_env_db where env_id=@e and module_code=@m and flow_id<>'' limit 1",
                ("@e", d.EnvId), ("@m", d.ModuleCode));
            if (string.IsNullOrEmpty(d.Id) && other.Count > 0 && AuditStore.S(other[0], "flow_id") != d.FlowId)
            {
                var of = FindFlow(FlowRows(cn), AuditStore.S(other[0], "flow_id"));
                throw new InvalidOperationException(
                    $"同一个环境下的模块「{d.ModuleCode}」只能用一个流程：它现在绑的是「{(of == null ? AuditStore.S(other[0], "flow_id") : of.Name)}」。" +
                    "（分布式下同一模块的各个分片库必须走同一个流程）");
            }
        }
        else
        {
            // 留空 = 跟随该模块已有的流程（避免只改一条分片把模块内弄成两种流程）
            var cur2 = AuditStore.Query(cn, "select flow_id from scr_env_db where env_id=@e and module_code=@m and flow_id<>'' limit 1",
                ("@e", d.EnvId), ("@m", d.ModuleCode));
            if (cur2.Count > 0) d.FlowId = AuditStore.S(cur2[0], "flow_id");
        }

        if (string.IsNullOrEmpty(d.Id))
        {
            var dup = AuditStore.Query(cn, "select id from scr_env_db where env_id=@e and db_name=@d", ("@e", d.EnvId), ("@d", d.DbName));
            if (dup.Count > 0) throw new InvalidOperationException($"该环境里已经有库「{d.DbName}」了");
            d.Id = AuditStore.NewId("d");
            AuditStore.Exec(cn,
                @"insert into scr_env_db (id, env_id, env_code, module_code, module_name, db_name, shard, conn_name,
                    host, port, user, pwd_enc, flow_id, enabled, sort_no, remark, created_at, created_by)
                  values (@id, @e, @ec, @mc, @mn, @db, @sh, @cn2, @ho, @po, @us, @pe, @fl, @en, @so, @rm, @ca, @cb)",
                ("@id", d.Id), ("@e", env.Id), ("@ec", env.Code), ("@mc", d.ModuleCode), ("@mn", d.ModuleName),
                ("@db", d.DbName), ("@sh", d.Shard), ("@cn2", d.ConnName), ("@ho", d.Host), ("@po", d.Port), ("@us", d.User),
                ("@pe", d.PwdEnc), ("@fl", d.FlowId), ("@en", d.Enabled ? 1 : 0), ("@so", d.SortNo), ("@rm", d.Remark),
                ("@ca", Now()), ("@cb", s.User.Username));
            Audit(cn, s.User.Username, "envDbCreate", $"{env.Code}/{d.ModuleCode}",
                $"{d.DbName}（分片 {d.Shard}；目标 {(string.IsNullOrWhiteSpace(d.Host) ? "继承环境 " + env.ConnHost : d.Host)}；口令{(string.IsNullOrEmpty(d.PwdEnc) ? "继承/本机解析" : "已存(加密)")}）");
        }
        else
        {
            AuditStore.Exec(cn,
                @"update scr_env_db set module_code=@mc, module_name=@mn, db_name=@db, shard=@sh, conn_name=@cn2,
                    host=@ho, port=@po, user=@us, pwd_enc=@pe, flow_id=@fl, enabled=@en, sort_no=@so, remark=@rm where id=@id",
                ("@mc", d.ModuleCode), ("@mn", d.ModuleName), ("@db", d.DbName), ("@sh", d.Shard), ("@cn2", d.ConnName),
                ("@ho", d.Host), ("@po", d.Port), ("@us", d.User), ("@pe", d.PwdEnc), ("@fl", d.FlowId), ("@en", d.Enabled ? 1 : 0),
                ("@so", d.SortNo), ("@rm", d.Remark), ("@id", d.Id));
            Audit(cn, s.User.Username, "envDbUpdate", $"{env.Code}/{d.ModuleCode}", $"{d.DbName}（分片 {d.Shard}）");
        }
        // 同环境同模块的所有分片库统一成同一个流程（模块级绑定）
        AuditStore.Exec(cn, "update scr_env_db set flow_id=@fl where env_id=@e and module_code=@m and flow_id<>@fl",
            ("@fl", d.FlowId), ("@e", env.Id), ("@m", d.ModuleCode));
        RefreshLegacyFlowVotes(cn, envId: env.Id);
        return new { ok = true, id = d.Id };
    }

    /// <summary>
    /// 复制环境：策略 / 关联流程 / 默认执行目标（含加密口令）原样复制，可选把库清单（模块 × 分片，含口令）一起复制。
    /// 现场按环境铺 dev→sit→psit→uat→迁移 时，复制比逐项重填快得多。
    /// </summary>
    public object CopyEnv(Session s, string id, string newCode, string newName, bool copyDbs)
    {
        RequireAdmin(s);
        newCode = (newCode ?? "").Trim();
        newName = (newName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(newCode)) throw new InvalidOperationException("新环境标识（code）不能为空");
        using var cn = Store.Open();
        var e = LoadEnv(cn, id);
        if (AuditStore.Query(cn, "select id from scr_env where code=@c", ("@c", newCode)).Count > 0)
            throw new InvalidOperationException("环境标识已存在：" + newCode);
        string nid = AuditStore.NewId("e");
        AuditStore.Exec(cn,
            @"insert into scr_env (id, code, name, level, conn_name, conn_host, conn_port, conn_user, conn_pwd_enc, flow_id, db_name,
                required_approvals, executor_required,
                allow_ddl, allow_dml, forbid_patterns, enabled, sort_no, remark, created_at, created_by)
              values (@id, @code, @name, @level, @cn, @ch, @cp, @cu, @cpe, @fl, @db, @ra, @er, @ad, @am, @fp, @en, @so, @rm, @ca, @cb)",
            ("@id", nid), ("@code", newCode),
            ("@name", string.IsNullOrWhiteSpace(newName) ? (string.IsNullOrWhiteSpace(e.Name) ? e.Code : e.Name) + "-副本" : newName),
            ("@level", e.Level), ("@cn", e.ConnName), ("@ch", e.ConnHost), ("@cp", e.ConnPort <= 0 ? 3306 : e.ConnPort),
            ("@cu", e.ConnUser), ("@cpe", e.ConnPwdEnc), ("@fl", e.FlowId ?? ""), ("@db", e.DbName),
            ("@ra", e.RequiredApprovals), ("@er", e.ExecutorRequired), ("@ad", e.AllowDdl ? 1 : 0), ("@am", e.AllowDml ? 1 : 0),
            ("@fp", e.ForbidPatterns), ("@en", e.Enabled ? 1 : 0), ("@so", e.SortNo), ("@rm", e.Remark),
            ("@ca", Now()), ("@cb", s.User.Username));
        int copied = 0;
        if (copyDbs)
        {
            foreach (var d in AuditStore.Query(cn, "select * from scr_env_db where env_id=@e order by module_code, shard, db_name", ("@e", e.Id)).Select(MapEnvDb))
            {
                AuditStore.Exec(cn,
                    @"insert into scr_env_db (id, env_id, env_code, module_code, module_name, db_name, shard, conn_name,
                        host, port, user, pwd_enc, enabled, sort_no, remark, created_at, created_by)
                      values (@id, @e, @ec, @mc, @mn, @db, @sh, @cn2, @ho, @po, @us, @pe, @en, @so, @rm, @ca, @cb)",
                    ("@id", AuditStore.NewId("d")), ("@e", nid), ("@ec", newCode), ("@mc", d.ModuleCode), ("@mn", d.ModuleName),
                    ("@db", d.DbName), ("@sh", d.Shard), ("@cn2", d.ConnName), ("@ho", d.Host), ("@po", d.Port), ("@us", d.User),
                    ("@pe", d.PwdEnc), ("@en", d.Enabled ? 1 : 0), ("@so", d.SortNo), ("@rm", d.Remark),
                    ("@ca", Now()), ("@cb", s.User.Username));
                copied++;
            }
        }
        Audit(cn, s.User.Username, "envCopy", newCode, $"复制自 {e.Code}；{(copyDbs ? $"含 {copied} 个模块库" : "不含库")}");
        return new { ok = true, id = nid, code = newCode, copiedDbs = copied };
    }

    /// <summary>复制一条库配置（同环境里再加一个模块库/分片：地址/账号/加密口令原样带过来）。</summary>
    public object CopyEnvDb(Session s, string id, string dbName, int shard)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select * from scr_env_db where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("库记录不存在");
        var d = MapEnvDb(rows[0]);
        var env = LoadEnv(cn, d.EnvId);
        string nd = (dbName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(nd)) throw new InvalidOperationException("新库名不能为空");
        if (AuditStore.Query(cn, "select id from scr_env_db where env_id=@e and db_name=@d", ("@e", d.EnvId), ("@d", nd)).Count > 0)
            throw new InvalidOperationException($"该环境里已经有库「{nd}」了");
        string nid = AuditStore.NewId("d");
        AuditStore.Exec(cn,
            @"insert into scr_env_db (id, env_id, env_code, module_code, module_name, db_name, shard, conn_name,
                host, port, user, pwd_enc, enabled, sort_no, remark, created_at, created_by)
              values (@id, @e, @ec, @mc, @mn, @db, @sh, @cn2, @ho, @po, @us, @pe, @en, @so, @rm, @ca, @cb)",
            ("@id", nid), ("@e", d.EnvId), ("@ec", env.Code), ("@mc", d.ModuleCode), ("@mn", d.ModuleName),
            ("@db", nd), ("@sh", shard), ("@cn2", d.ConnName), ("@ho", d.Host), ("@po", d.Port), ("@us", d.User),
            ("@pe", d.PwdEnc), ("@en", d.Enabled ? 1 : 0), ("@so", d.SortNo), ("@rm", d.Remark),
            ("@ca", Now()), ("@cb", s.User.Username));
        Audit(cn, s.User.Username, "envDbCopy", $"{env.Code}/{d.ModuleCode}", $"复制 {d.DbName}(分片{d.Shard}) → {nd}(分片{shard})");
        return new { ok = true, id = nid };
    }

    public object DeleteEnvDb(Session s, string id)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select * from scr_env_db where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("库记录不存在");
        var d = MapEnvDb(rows[0]);

        AuditStore.Exec(cn, "delete from scr_env_db where id=@id", ("@id", id));
        RefreshLegacyFlowVotes(cn, envId: d.EnvId);
        Audit(cn, s.User.Username, "envDbDelete", $"{d.EnvCode}/{d.ModuleCode}", d.DbName);
        return new { ok = true };
    }

    /// <summary>从本机某个 DBX 连接列库，并猜测模块/分片（apsbattest_deptrd1db → dept / 1）。</summary>
    public object DiscoverDbs(Session s, string connName)
    {
        var (ci, pw) = Store.Dbx.ByName(connName);
        var dbs = DbxStore.Databases(ci.Host, ci.Port, ci.Username, pw, ci.UrlParams);
        var list = dbs.Select(x =>
        {
            var (module, shard) = GuessModule(x);
            return new { db = x, module, shard };
        });
        return new
        {
            connection = ci.Name, host = ci.Host, port = ci.Port <= 0 ? 3306 : ci.Port, user = ci.Username,
            hostPort = ci.Host + ":" + ci.Port, databases = list,
        };
    }

    /// <summary>从库名猜模块与分片：apsbattest_deptrd1db → dept / 1；apsbattest_cfctrd3db → cfct / 3。</summary>
    static (string module, int shard) GuessModule(string db)
    {
        string s = db.ToLowerInvariant();
        int us = s.IndexOf('_');
        if (us > 0 && s.StartsWith("aps")) s = s.Substring(us + 1);          // 去掉 apsbattest_ / apsdev_ 之类前缀
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(test)?db\d*$", "");  // 去掉结尾 db / testdb / db1
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^([a-z]+)rd(\d+)$");  // deptrd1 / cfctrd3
        if (m.Success) return (m.Groups[1].Value, int.Parse(m.Groups[2].Value));
        m = System.Text.RegularExpressions.Regex.Match(s, @"^([a-z]+?)(\d*)$");
        if (m.Success && m.Groups[1].Value.Length > 0)
            return (m.Groups[1].Value, int.TryParse(m.Groups[2].Value, out int sh) ? sh : 0);
        return (db, 0);
    }

    /// <summary>所选库里的表清单（并集），供“勾选表”用。读 information_schema，不建连目标库之外的任何东西。</summary>
    public object EnvTables(Session s, string envId, List<string> dbNames)
    {
        using var cn = Store.Open();
        var env = LoadEnv(cn, envId);
        var dbs = dbNames.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (dbs.Count == 0) throw new InvalidOperationException("请先选择目标库");
        var allowed = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e", ("@e", env.Id)).Select(MapEnvDb).ToList();
        foreach (var d in dbs)
        {
            if (!allowed.Any(x => string.Equals(x.DbName, d, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"库「{d}」不在环境 {env.Code} 的库清单里，请管理员先到「环境管理」里添加");
        }
        var tables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var perDb = new List<object>();
        foreach (var d in dbs)
        {
            var edb = allowed.FirstOrDefault(x => string.Equals(x.DbName, d, StringComparison.OrdinalIgnoreCase));
            var (ci, pw, _) = ResolveTarget(env, edb);
            var names = new List<string>();
            using (var target = DbxStore.Open(ci, pw, null))
            using (var cmd = target.CreateCommand())
            {
                cmd.CommandText = "select table_name from information_schema.tables where table_schema=@d and table_type='BASE TABLE' order by table_name";
                var pr = cmd.CreateParameter(); pr.ParameterName = "@d"; pr.Value = d; cmd.Parameters.Add(pr);
                using var r = cmd.ExecuteReader();
                while (r.Read()) names.Add(r.GetString(0));
            }
            foreach (var n in names) tables.Add(n);
            perDb.Add(new { db = d, count = names.Count, tables = names });
        }
        return new { env = env.Code, tables = tables.ToList(), perDb };
    }

    static EnvDto MapEnv(Dictionary<string, object?> r) => new()
    {
        Id = AuditStore.S(r, "id"),
        Code = AuditStore.S(r, "code"),
        Name = AuditStore.S(r, "name"),
        Level = AuditStore.S(r, "level"),
        ConnName = AuditStore.S(r, "conn_name"),
        ConnHost = AuditStore.S(r, "conn_host"),
        ConnPort = AuditStore.I(r, "conn_port"),
        ConnUser = AuditStore.S(r, "conn_user"),
        ConnPwdEnc = AuditStore.S(r, "conn_pwd_enc"),
        HasConnPwd = !string.IsNullOrEmpty(AuditStore.S(r, "conn_pwd_enc")),
        FlowId = AuditStore.S(r, "flow_id"),
        DbName = AuditStore.S(r, "db_name"),
        RequiredApprovals = AuditStore.I(r, "required_approvals"),
        ExecutorRequired = AuditStore.I(r, "executor_required"),
        AllowDdl = AuditStore.I(r, "allow_ddl") == 1,
        AllowDml = AuditStore.I(r, "allow_dml") == 1,
        ForbidPatterns = AuditStore.S(r, "forbid_patterns"),
        Enabled = AuditStore.I(r, "enabled") == 1,
        SortNo = AuditStore.I(r, "sort_no"),
        Remark = AuditStore.S(r, "remark"),
        CreatedAt = AuditStore.S(r, "created_at"),
        CreatedBy = AuditStore.S(r, "created_by"),
    };

    EnvDto LoadEnv(System.Data.Common.DbConnection cn, string id)
    {
        var rows = AuditStore.Query(cn, "select * from scr_env where id=@id", ("@id", id));
        // 兼容传「环境代码」的调用（批量执行分析曾按 envCode 分组传进来，会报"环境不存在 pet2"）
        if (rows.Count == 0 && !string.IsNullOrWhiteSpace(id))
            rows = AuditStore.Query(cn, "select * from scr_env where code=@c", ("@c", id));
        if (rows.Count == 0) throw new InvalidOperationException("环境不存在：" + id);
        return MapEnv(rows[0]);
    }

    public object SaveEnv(Session s, EnvDto e, string? plainPwd = null, bool clearPwd = false)
    {
        RequireAdmin(s);
        if (string.IsNullOrWhiteSpace(e.Code)) throw new InvalidOperationException("环境标识（code）不能为空");
        // 执行目标**允许留空**：一个环境可能有多个数据源（多个模块各自一个库），目标配在「库信息」里更准确。
        // 只做"成对"约束：填了地址就要有账号，反之亦然。
        if (!string.IsNullOrWhiteSpace(e.ConnHost) && string.IsNullOrWhiteSpace(e.ConnUser))
            throw new InvalidOperationException("填了数据库地址就要填账号");
        if (string.IsNullOrWhiteSpace(e.ConnHost) && !string.IsNullOrWhiteSpace(e.ConnUser))
            throw new InvalidOperationException("填了账号就要填数据库地址（否则这个目标没法解析）");
        using var cn = Store.Open();
        // 口令处理：传了明文就加密存；勾了清除就清空；否则保留原值（编辑时不回传密文也不会被清掉）
        if (!string.IsNullOrEmpty(plainPwd))
        {
            if (string.IsNullOrWhiteSpace(e.ConnHost) || string.IsNullOrWhiteSpace(e.ConnUser))
                throw new InvalidOperationException("要保存口令就必须同时填数据库地址与账号");
            e.ConnPwdEnc = Secrets.ProtectShared(plainPwd!);
            if (string.IsNullOrEmpty(e.ConnPwdEnc)) throw new InvalidOperationException("口令加密失败，未保存");
        }
        else if (clearPwd) e.ConnPwdEnc = "";
        else if (!string.IsNullOrEmpty(e.Id))
        {
            var old = AuditStore.Query(cn, "select conn_pwd_enc from scr_env where id=@id", ("@id", e.Id));
            if (old.Count > 0) e.ConnPwdEnc = AuditStore.S(old[0], "conn_pwd_enc");
        }

        // 审批人数由「关联的审批流程」决定（未关联流程 = 免审批）
        var flow = FindFlow(FlowRows(cn), e.FlowId);
        if (!string.IsNullOrWhiteSpace(e.FlowId) && flow == null)
            throw new InvalidOperationException("关联的审批流程不存在，请重新选择");
        e.RequiredApprovals = flow == null ? 0 : flow.RequiredVotes;
        if (string.IsNullOrEmpty(e.Id))
        {
            var dup = AuditStore.Query(cn, "select id from scr_env where code=@c", ("@c", e.Code));
            if (dup.Count > 0) throw new InvalidOperationException("环境标识已存在：" + e.Code);
            e.Id = AuditStore.NewId("e");
            AuditStore.Exec(cn,
                @"insert into scr_env (id, code, name, level, conn_name, conn_host, conn_port, conn_user, conn_pwd_enc, flow_id, db_name,
                    required_approvals, executor_required,
                    allow_ddl, allow_dml, forbid_patterns, enabled, sort_no, remark, created_at, created_by)
                  values (@id, @code, @name, @level, @cn, @ch, @cp, @cu, @cpe, @fl, @db, @ra, @er, @ad, @am, @fp, @en, @so, @rm, @ca, @cb)",
                ("@id", e.Id), ("@code", e.Code), ("@name", e.Name), ("@level", e.Level), ("@cn", e.ConnName),
                ("@ch", e.ConnHost), ("@cp", e.ConnPort <= 0 ? 3306 : e.ConnPort), ("@cu", e.ConnUser), ("@cpe", e.ConnPwdEnc),
                ("@fl", e.FlowId ?? ""), ("@db", e.DbName),
                ("@ra", e.RequiredApprovals), ("@er", e.ExecutorRequired), ("@ad", e.AllowDdl ? 1 : 0), ("@am", e.AllowDml ? 1 : 0),
                ("@fp", e.ForbidPatterns), ("@en", e.Enabled ? 1 : 0), ("@so", e.SortNo), ("@rm", e.Remark),
                ("@ca", Now()), ("@cb", s.User.Username));
            Audit(cn, s.User.Username, "envCreate", e.Code,
                $"{e.Name} → 目标 {e.ConnHost}:{(e.ConnPort <= 0 ? 3306 : e.ConnPort)}/{e.ConnUser}" +
                $"（口令{(string.IsNullOrEmpty(e.ConnPwdEnc) ? "未存，按本机连接解析" : "已存入审核库(加密)")}）；审批 {e.RequiredApprovals} 人；执行人 {(e.ExecutorRequired == 1 ? "必须" : "可选")}");
        }
        else
        {
            AuditStore.Exec(cn,
                @"update scr_env set code=@code, name=@name, level=@level, conn_name=@cn, conn_host=@ch, conn_port=@cp,
                    conn_user=@cu, conn_pwd_enc=@cpe, flow_id=@fl, db_name=@db,
                    required_approvals=@ra, executor_required=@er, allow_ddl=@ad, allow_dml=@am,
                    forbid_patterns=@fp, enabled=@en, sort_no=@so, remark=@rm where id=@id",
                ("@code", e.Code), ("@name", e.Name), ("@level", e.Level), ("@cn", e.ConnName),
                ("@ch", e.ConnHost), ("@cp", e.ConnPort <= 0 ? 3306 : e.ConnPort), ("@cu", e.ConnUser), ("@cpe", e.ConnPwdEnc),
                ("@fl", e.FlowId ?? ""), ("@db", e.DbName),
                ("@ra", e.RequiredApprovals), ("@er", e.ExecutorRequired), ("@ad", e.AllowDdl ? 1 : 0), ("@am", e.AllowDml ? 1 : 0),
                ("@fp", e.ForbidPatterns), ("@en", e.Enabled ? 1 : 0), ("@so", e.SortNo), ("@rm", e.Remark), ("@id", e.Id));
            Audit(cn, s.User.Username, "envUpdate", e.Code,
                $"{e.Name} → 目标 {e.ConnHost}:{(e.ConnPort <= 0 ? 3306 : e.ConnPort)}/{e.ConnUser}" +
                $"（口令{(string.IsNullOrEmpty(e.ConnPwdEnc) ? "未存" : "已存(加密)")}）");
        }
        RefreshLegacyFlowVotes(cn, envId: e.Id);
        return new { ok = true, id = e.Id };
    }

    public object DeleteEnv(Session s, string id)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        var e = LoadEnv(cn, id);
        var used = AuditStore.Scalar(cn, "select count(*) from scr_request where env_id=@id", ("@id", id));
        if (used != null && Convert.ToInt32(used) > 0)
        {
            // 有历史申请时不删除，改为停用，保证审计链完整
            AuditStore.Exec(cn, "update scr_env set enabled=0 where id=@id", ("@id", id));
            Audit(cn, s.User.Username, "envDisable", e.Code, "已存在历史申请，改为停用而非删除");
            return new { ok = true, disabled = true };
        }
        AuditStore.Exec(cn, "delete from scr_env where id=@id", ("@id", id));
        Audit(cn, s.User.Username, "envDelete", e.Code, "");
        return new { ok = true, disabled = false };
    }

    /// <summary>测试执行目标。优先用环境里保存的口令（跨机可用），其次按本机连接解析；也支持表单里现打的口令。</summary>
    public object TestEnv(Session s, string envId, string host, int port, string user, string hintName, string? plainPwd)
    {
        DbxStore.ConnectionInfo ci;
        string pw, how;
        if (!string.IsNullOrWhiteSpace(envId))
        {
            using var cn0 = Store.Open();
            var env = LoadEnv(cn0, envId);
            (ci, pw, how) = ResolveTarget(env, null);
        }
        else if (!string.IsNullOrWhiteSpace(host) && !string.IsNullOrEmpty(plainPwd))
        {
            (ci, pw, how) = Store.Dbx.Direct(host, port, user, plainPwd!);
        }
        else if (!string.IsNullOrWhiteSpace(host))
        {
            (ci, pw, how) = Store.Dbx.Resolve(host, port, user, hintName, Store.Cfg.ConnAliases);
        }
        else
        {
            var (c2, p2) = Store.Dbx.ByName(hintName);
            (ci, pw, how) = (c2, p2, "按连接名 " + hintName);
        }
        using var cn = DbxStore.Open(ci, pw, null);
        var ver = AuditStore.Scalar(cn, "select version()")?.ToString() ?? "";
        var dbs = new List<string>();
        using (var cmd = cn.CreateCommand())
        {
            cmd.CommandText = "select schema_name from information_schema.schemata where schema_name not in ('information_schema','mysql','performance_schema','sys') order by schema_name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) dbs.Add(r.GetString(0));
        }
        return new { ok = true, host = ci.Host + ":" + ci.Port, user = ci.Username, version = ver, databases = dbs, resolvedBy = how, connection = ci.Name };
    }

    /* ================= 申请 ================= */

    string NextReqNo(System.Data.Common.DbConnection cn)
    {
        string day = DateTime.Now.ToString("yyyyMMdd");
        var o = AuditStore.Scalar(cn, "select count(*) from scr_request where req_no like @p", ("@p", "SCR-" + day + "-%"));
        int n = o == null ? 0 : Convert.ToInt32(o);
        return $"SCR-{day}-{(n + 1):000}";
    }

    /// <summary>语法错误（error 级）：申请/提交两处都拦，避免"提交了跑不了"。</summary>
    static void RequireSyntax(SqlAnalysis a)
    {
        var errs = a.Issues.Where(i => i.Level == "error").ToList();
        if (errs.Count > 0)
            throw new InvalidOperationException("SQL 语法检核未通过：" + string.Join("；", errs.Select(e => e.Message).Take(4))
                + (errs.Count > 4 ? $"...（共 {errs.Count} 条）" : ""));
    }

    public object Check(Session s, string envId, string sql, string moduleCode = "", List<string>? dbNames = null, bool dryRun = false,
                        string requestId = "", int parallel = 0)
    {
        var a = SqlScript.Analyze(sql);
        List<string> block = new();
        EnvDto? env = null;
        int required = 0;
        string flowName = "";
        List<object> dry = new();
        using var cn = Store.Open();
        string flowIdOut = "", flowFrom = "";
        if (!string.IsNullOrWhiteSpace(envId))
        {
            env = LoadEnv(cn, envId);
            block = SqlScript.CheckPolicy(a, env.AllowDdl, env.AllowDml, env.ForbidPatterns);
            try
            {
                FlowSnapshot? preview = null;
                FlowDto? ef;
                if (!string.IsNullOrWhiteSpace(requestId))
                {
                    var existing = LoadRequest(cn, requestId);
                    preview = ReadSnapshot(existing);
                    ef = RequestFlow(cn, existing, env);
                }
                else
                {
                    preview = CaptureFlow(cn, env, moduleCode, dbNames);
                    ef = SnapshotFlow(preview);
                }
                required = preview?.RequiredVotes ?? ef?.RequiredVotes ?? env.RequiredApprovals;
                flowName = ef == null ? "" : $"{ef.Name}（{ef.FlowNo}）";
                flowIdOut = ef?.Id ?? "";
                flowFrom = preview?.Source ?? "legacy";
            }
            catch (InvalidOperationException ex) { block.Add(ex.Message); flowFrom = "invalid"; }
        }

        var targets = new List<string>();
        if (env != null)
        {
            // 预执行/规则要按"实际会打到的库"来算：指定了模块就取该模块的库，否则用传入的库名
            if (!string.IsNullOrWhiteSpace(moduleCode))
            {
                targets = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and module_code=@m and enabled=1",
                        ("@e", env.Id), ("@m", moduleCode))
                    .Select(MapEnvDb).Select(x => x.DbName).Distinct().ToList();
            }
            else if (dbNames != null && dbNames.Count > 0) targets = dbNames;
            else targets = ResolveDbs(cn, env, null);
        }

        if (dryRun && env != null && targets.Count > 0)
        {
            if (a.Statements.Count == 0) block.Add("没有可执行语句");
            else if (a.Issues.Any(i => i.Level == "error")) block.Add("语法检核未通过，先修语法再预执行");
            else dry = DryRunDbs(cn, s, env, targets, a.Statements, parallel);
            // 预执行的报错必须算进检核结论：否则"检核已完成"是绿的，审批人以为都验证过了
            // （实测过：预演明明写了"会失败"，审批还是能过、执行才炸）。
            foreach (var row in dry.OfType<DryRowOut>())
            {
                int shown = 0;
                foreach (var d in row.statements.Where(x => x.Status == "error"))
                {
                    a.Issues.Add(new SqlIssue(d.Seq, "error",
                        $"预执行：{row.db} 第 {d.Seq} 条在真库上跑不通 —— {d.Error}"));
                    shown++;
                }
                if (shown == 0 && row.status == "error")
                    a.Issues.Add(new SqlIssue(0, "error", $"预执行：库 {row.db} 连不上或跑不动 —— {row.error}"));
                // 因“用到本脚本新增字段”而被跳过的 DML：必须让用户在检核结论里看到，否则会疑惑“为什么没验到”
                foreach (var note in row.statements.Where(x => x.Status == "skipped" && (x.Error ?? "").Contains("新增/改名"))
                             .Select(x => x.Error).Distinct().Take(3))
                    if (!a.Issues.Any(i => i.Message == note)) a.Issues.Add(new SqlIssue(0, "warn", note));
            }
            if (dry.OfType<DryRowOut>().Any(x => x.errCount > 0 || x.status == "error"))
                block.Add("预执行（在真库上真跑后回滚）发现语句会失败，见下方红色明细 —— 修好再提交/批准");
        }

        // 对某张单子做检核时留痕：审批前必须做过（服务端在 Approve 里强制）
        bool recorded = false;
        string recNote = "";
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            var rq = LoadRequest(cn, requestId);
            string curHash = SqlScript.Sha256(sql);
            if (AuditStore.S(rq, "sql_hash") != curHash)
                throw new InvalidOperationException("你检核的脚本与这张单子当前的脚本不一致（可能已被改动）。请刷新页面后重新检核。");
            bool hasErr = a.Issues.Any(i => i.Level == "error");
            string kind = dryRun ? "预执行" : "语法";
            int dryErrs = dry.OfType<DryRowOut>().Sum(x => x.errCount);
            recNote = dryRun
                ? $"SQL 检核：语法错误 {a.Issues.Count(i => i.Level == "error") - dryErrs} 个；预执行 {dry.Count} 个库（预执行发现错误 {dryErrs} 条）"
                : $"检查语法：语法错误 {a.Issues.Count(i => i.Level == "error")} 个";
            AddAction(cn, requestId, "check", s, recNote, $"{recNote}（{kind}）", curHash);
            Audit(cn, s.User.Username, "requestCheck", AuditStore.S(rq, "req_no"), recNote);
            recorded = true;
        }

        return new
        {
            changeType = a.ChangeType,
            risk = a.Risk,
            statementCount = a.StatementCount,
            statements = a.Statements.Select(x => new { seq = x.Seq, type = x.Type, kind = x.Kind, target = x.Target, preview = x.Preview, flags = x.Flags }),
            warnings = a.Warnings,
            issues = a.Issues.Select(i => new { seq = i.Seq, level = i.Level, message = i.Message }),
            errorCount = a.Issues.Count(i => i.Level == "error"),
            warnCount = a.Issues.Count(i => i.Level == "warn"),
            blocked = block,
            targetDbs = targets,
            dryRun = dry,
            dryRunRan = dry.Count > 0,
            recorded, recordNote = recNote,
            flowId = flowIdOut, flowFrom,
            env = env == null ? null : new { env.Id, env.Code, env.Name, required, flowName, env.ExecutorRequired, env.AllowDdl, env.AllowDml },
        };
    }

    /// <summary>
    /// 对每个目标库做一次"预执行"：事务里跑 DML/DQL 再回滚（DDL/DCL 明确跳过——MySQL 的 DDL 会隐式提交，回滚不掉，
    /// 所以这里绝不假装"DDL 也预演过了"）。返回逐库结果，供申请人先知道"能不能跑成功"。
    /// </summary>
    List<object> DryRunDbs(System.Data.Common.DbConnection cn, Session s, EnvDto env, List<string> targets, List<SqlStatement> stmts, int parallel = 0)
    {
        int degree = Math.Max(1, Math.Min(16, parallel <= 0 ? 1 : parallel));
        var dbCfg = EnvDbsByNames(cn, env, targets);   // 一次查回（原来每库一次审核库往返）
        using var conns = new DbConnCache(degree <= 1 && !SessionStateRisk(new SqlAnalysis { Statements = stmts }));
        var rows = RunPerDb(targets, degree, stopOnError: false, work: (db) =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long connectMs = 0;
            string? connKey = null;
            string err = "", status = "ok";
            int ran = 0, skipped = 0, errCount = 0;
            var details = new List<DryStmtRow>();
            try
            {
                dbCfg.TryGetValue(db, out var edb);
                var (ci, pw, how) = ResolveTarget(env, edb);
                var target = conns.Get(ci, pw, db, out connectMs, out connKey);
                var results = Executor.Run(target, db, stmts, dryRun: true, stopOnError: true);
                foreach (var r in results)
                {
                    if (r.Status == "skipped") skipped++; else if (r.Status == "ok") ran++;
                    details.Add(new DryStmtRow { Seq = r.Seq, Type = r.Type, Status = r.Status, Error = r.Error, Ms = r.DurationMs });
                }
                var firstErr = results.FirstOrDefault(x => x.Status == "error");
                if (firstErr != null) { status = "error"; err = firstErr.Error; }
                errCount = results.Count(x => x.Status == "error");
            }
            catch (Exception ex)
            {
                conns.Evict(connKey);
                status = "error";
                err = ex.Message.Split('\n')[0];
            }
            sw.Stop();
            return new DryDbRow
            {
                Db = db, Status = status, Error = err, Ran = ran, Skipped = skipped, ErrCount = errCount,
                Ms = sw.ElapsedMilliseconds, ConnectMs = connectMs, Details = details,
            };
        }, isFailure: r => r.Status != "ok");

        var outRows = new List<object>();
        int okDbs = 0, badDbs = 0;
        foreach (var r in rows)
        {
            if (r.Status == "ok") okDbs++; else badDbs++;
            outRows.Add(new DryRowOut
            {
                db = r.Db, status = r.Status, error = r.Error, ran = r.Ran, skipped = r.Skipped, errCount = r.ErrCount,
                ms = r.Ms, connectMs = r.ConnectMs,
                note = "预执行在事务里真跑 DML/DQL 并回滚；DDL/DCL 不真执行（隐式提交回滚不掉），改用 PREPARE 让 MySQL 校验语法",
                statements = r.Details,
            });
        }
        Audit(cn, s.User.Username, "requestDryRun", $"{env.Code}/{string.Join(",", targets)}",
            $"预执行 {targets.Count} 个库（并发 {degree}）：成功 {okDbs}，失败 {badDbs}");
        return outRows;
    }

    /// <summary>预执行逐库结果（并行的中间载体）。</summary>
    sealed class DryDbRow
    {
        public string Db = "";
        public string Status = "ok";
        public string Error = "";
        public int Ran, Skipped;
        public int ErrCount;              // 本库预演报错的语句条数（DDL 的 PREPARE 校验也算）
        public long Ms, ConnectMs;
        public List<DryStmtRow> Details = new();
    }

    /// <summary>预执行返回给前端的每库一行。必须是**命名类型**：匿名类型没法 OfType<> 取回来，
    /// 检核结论里就算不上预执行的错误（之前就是这样漏掉的）。</summary>
    sealed class DryRowOut
    {
        public string db = "", status = "ok", error = "";
        public int ran, skipped, errCount;
        public long ms, connectMs;
        public string note = "";
        public List<DryStmtRow> statements = new();
    }

    sealed class DryStmtRow
    {
        public int Seq;
        public string Type = "", Status = "", Error = "";
        public long Ms;
    }

    /// <summary>变更范围校验：脚本涉及的表必须都在“已勾选的表”里（勾选为空表示不限定范围）。</summary>
    static List<string> ScopeViolations(SqlAnalysis a, List<string>? tables)
    {
        var bad = new List<string>();
        if (tables == null || tables.Count == 0) return bad;
        var set = new HashSet<string>(tables.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
        foreach (var st in a.Statements)
        {
            string t = (st.Target ?? "").Trim('`', '"', ' ');
            if (t.Length == 0) continue;
            string bare = t.Contains('.') ? t.Split('.').Last() : t;
            if (!set.Contains(bare) && !set.Contains(t)) bad.Add($"第 {st.Seq} 条（{st.Type}）涉及 {bare}");
        }
        return bad.Distinct().ToList();
    }

    public object CreateRequest(Session s, string title, string envId, List<string> dbNames, string moduleCode,
                                List<string> tables, string sql, string rollbackSql, string reason, bool submit)
    {
        if (!HasRole(s, Roles.Requester) && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("当前账号没有「申请人」角色");
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("变更任务名称不能为空：请写清因为什么原因要修改数据库（需求号/缺陷号 + 一句话原因，例如：R-2026-118 新增备注字段）");
        title = title.Trim();
        if (string.IsNullOrWhiteSpace(sql)) throw new InvalidOperationException("SQL 脚本为空");
        RequireScriptSize(sql, rollbackSql);
        var a = SqlScript.Analyze(sql);
        using var cn = Store.Open();
        var env = LoadEnv(cn, envId);
        if (!env.Enabled) throw new InvalidOperationException("环境已停用：" + env.Code);
        var dbs = ResolveDbs(cn, env, dbNames);
        // 单次申请允许跨模块选库：模块串以「所选库实际所属模块」为准；
        // 前端传来的模块只用于校验有没有勾到不属于所选库的模块（也兼容界面历史用「、」拼接的写法）。
        var dbModuleMap = EnvDbsByNames(cn, env, dbs);
        var actualMods = dbModuleMap.Values.Select(x => x.ModuleCode)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var declaredMods = SplitModules(moduleCode);
        var unknownMods = declaredMods.Where(m => !actualMods.Contains(m, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknownMods.Count > 0)
            throw new InvalidOperationException("所选模块与目标库不一致：模块 " + string.Join("、", unknownMods) +
                " 下没有勾选任何库。请补选这些模块的库，或去掉该模块。");
        if (actualMods.Count > 0) moduleCode = string.Join(",", actualMods);
        var block = SqlScript.CheckPolicy(a, env.AllowDdl, env.AllowDml, env.ForbidPatterns);
        if (block.Count > 0) throw new InvalidOperationException("脚本不符合该环境规则：" + string.Join("；", block));
        RequireSyntax(a);
        var scope = ScopeViolations(a, tables);
        if (scope.Count > 0)
            throw new InvalidOperationException("脚本超出了勾选的变更范围：" + string.Join("；", scope) + "。请勾上这些表，或清空勾选表示不限定范围");

        var flow = EffectiveFlow(cn, FlowRows(cn), env, moduleCode, dbs);
        int need = flow != null ? flow.RequiredVotes : env.RequiredApprovals;
        var st = InsertRequest(cn, s, env, dbs, moduleCode, flow, need, tables, title, sql, rollbackSql, reason, submit, a, "", 0);
        Audit(cn, s.User.Username, submit ? "requestSubmit" : "requestDraft", st.ReqNo,
            $"{env.Code}/{moduleCode}/{string.Join(",", dbs)}；范围：{(tables.Count == 0 ? "未限定" : tables.Count + " 张表")}；{st.ChangeType}；风险 {st.Risk}");
        return new { ok = true, id = st.Id, reqNo = st.ReqNo, status = st.Status, risk = st.Risk, changeType = st.ChangeType, warnings = a.Warnings, dbNames = dbs };
    }

    /// <summary>
    /// 审核库的 sql_text / rollback_sql 是 text 列：MySQL 的 text 上限是 65535 **字节**（按字节不按字符，中文 1 字 3 字节），
    /// 超了在严格模式下 insert 直接 1406 报错。所以提交前就拦住，并告诉用户怎么处理，别等写库时才炸。
    /// </summary>
    void RequireScriptSize(string sql, string rollbackSql)
    {
        int max = Store.IsMySql ? 60000 : 900000;   // 留一点余量：其它列也在同一行里
        string why = Store.IsMySql
            ? "审核库（MySQL）的 sql_text 是 text 列，上限 65535 字节（中文按 3 字节/字）"
            : "本地审核库字段上限";
        foreach (var pair in new[] { ("SQL 脚本", sql), ("回滚/应对措施", rollbackSql) })
        {
            int n = SqlScript.Utf8Bytes(pair.Item2);
            if (n > max)
                throw new InvalidOperationException(
                    $"{pair.Item1}太大：{n} 字节，上限 {max} 字节（{why}）。" +
                    (Store.IsMySql ? "请把脚本拆成多张申请单分批提交。" : "请精简脚本内容。"));
        }
    }

    /// <summary>目标库必须属于该环境（在环境管理里配置的库清单内）。</summary>
    List<string> ResolveDbs(System.Data.Common.DbConnection cn, EnvDto env, List<string> requested)
    {
        var allowed = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", env.Id)).Select(MapEnvDb).ToList();
        var want = (requested ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (want.Count == 0)
        {
            if (allowed.Count == 0) throw new InvalidOperationException($"环境 {env.Code} 还没有配置任何库，请管理员先到「环境管理」里添加（模块 + 库名）");
            throw new InvalidOperationException("请选择目标库（可多选同一模块的分片）");
        }
        var bad = want.Where(d => !allowed.Any(x => string.Equals(x.DbName, d, StringComparison.OrdinalIgnoreCase))).ToList();
        if (bad.Count > 0)
            throw new InvalidOperationException($"库 {string.Join("、", bad)} 不在环境 {env.Code} 的库清单里；该环境可选库：" +
                string.Join("、", allowed.Select(x => x.DbName).Take(30)));
        return want;
    }

    /// <summary>落一条申请（单环境申请与批量申请的每个环境子单都走这里）。</summary>
    RequestRow InsertRequest(System.Data.Common.DbConnection cn, Session s, EnvDto env, List<string> dbNames, string moduleCode,
                             List<string> tables, string title, string sql, string? rollbackSql, string? reason, bool submit,
                             SqlAnalysis a, string rolloutId, int rolloutSeq)
        => InsertRequest(cn, s, env, dbNames, moduleCode, null, env.RequiredApprovals, tables, title, sql, rollbackSql, reason, submit, a, rolloutId, rolloutSeq);

    /// <summary>落一条申请；flow 为空时用环境默认票数（老调用/老行为）。</summary>
    RequestRow InsertRequest(System.Data.Common.DbConnection cn, Session s, EnvDto env, List<string> dbNames, string moduleCode,
                             FlowDto? flow, int requiredApprovals, List<string> tables, string title, string sql, string? rollbackSql,
                             string? reason, bool submit, SqlAnalysis a, string rolloutId, int rolloutSeq, FlowSnapshot? captured = null)
    {
        var frozen = captured ?? CaptureFlow(cn, env, moduleCode, dbNames);
        flow = SnapshotFlow(frozen);
        requiredApprovals = frozen.RequiredVotes;
        var st = new RequestRow
        {
            Id = AuditStore.NewId("r"),
            ReqNo = NextReqNo(cn),
            Title = title,
            EnvId = env.Id,
            EnvCode = env.Code,
            DbName = dbNames.FirstOrDefault() ?? "",
            ModuleCode = moduleCode ?? "",
            DbNames = dbNames,
            Tables = tables ?? new List<string>(),
            ChangeType = a.ChangeType,
            Risk = a.Risk,
            Applicant = s.User.Username,
            Status = submit ? (requiredApprovals <= 0 ? "approved" : "pending") : "draft",
            FlowId = flow?.Id ?? "",
            RequiredApprovals = requiredApprovals,
            StatementCount = a.StatementCount,
            Reason = reason,
            RolloutId = rolloutId,
            RolloutSeq = rolloutSeq,
        };
        AuditStore.Exec(cn,
            @"insert into scr_request (id, req_no, title, env_id, env_code, db_name, change_type, risk, sql_text, rollback_sql,
                reason, applicant, status, sql_hash, approvals, stmt_count, created_at, updated_at, rollout_id, rollout_seq,
                module_code, db_names, tables_json, flow_id, required_approvals, flow_snapshot)
              values (@id, @no, @ti, @ei, @ec, @db, @ct, @rk, @sql, @rb, @rs, @ap, @st, @h, 0, @sc, @ca, @ca, @ri, @rq, @mc, @dbs, @tbs, @fl, @ra, @fs)",
            ("@id", st.Id), ("@no", st.ReqNo), ("@ti", st.Title), ("@ei", st.EnvId), ("@ec", st.EnvCode), ("@db", st.DbName),
            ("@ct", st.ChangeType), ("@rk", st.Risk), ("@sql", sql), ("@rb", rollbackSql ?? ""), ("@rs", reason ?? ""),
            ("@ap", st.Applicant), ("@st", st.Status), ("@h", SqlScript.Sha256(sql)), ("@sc", st.StatementCount), ("@ca", Now()),
            ("@ri", rolloutId ?? ""), ("@rq", rolloutSeq), ("@mc", st.ModuleCode), ("@dbs", JsonList(dbNames)), ("@tbs", JsonList(st.Tables)),
            ("@fl", st.FlowId), ("@ra", st.RequiredApprovals), ("@fs", System.Text.Json.JsonSerializer.Serialize(frozen, SnapshotJson)));
        AddAction(cn, st.Id, submit ? "submit" : "draft", s, "", submit ? "提交申请" : "保存草稿");
        return st;
    }

    /// <summary>旧签名（单库 + 无模块）保留给兼容调用。</summary>
    RequestRow InsertRequest(System.Data.Common.DbConnection cn, Session s, EnvDto env, string db, string title, string sql,
                             string? rollbackSql, string? reason, bool submit, SqlAnalysis a, string rolloutId, int rolloutSeq)
        => InsertRequest(cn, s, env, new List<string> { db }, "", new List<string>(), title, sql,
                         rollbackSql, reason, submit, a, rolloutId, rolloutSeq);

    static string FirstLine(SqlAnalysis a)
    {
        if (a.Statements.Count == 0) return "SQL 变更";
        string p = a.Statements[0].Preview;
        return p.Length > 80 ? p.Substring(0, 80) : p;
    }

    public object UpdateDraft(Session s, string id, string title, List<string> dbNames, string moduleCode, List<string> tables,
                              string sql, string rollbackSql, string reason, bool submit)
    {
        RequireScriptSize(sql, rollbackSql);
        var a = SqlScript.Analyze(sql);
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        string curSt = AuditStore.S(r, "status");
        if (curSt != "draft" && curSt != "rejected") throw new InvalidOperationException("只有草稿或已退回的申请可以修改");
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("变更任务名称不能为空：请写清因为什么原因要修改数据库");
        title = title.Trim();
        if (AuditStore.S(r, "applicant") != s.User.Username && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("只能修改自己的申请");
        var env = LoadEnv(cn, AuditStore.S(r, "env_id"));
        var dbs = ResolveDbs(cn, env, dbNames);
        var block = SqlScript.CheckPolicy(a, env.AllowDdl, env.AllowDml, env.ForbidPatterns);
        if (block.Count > 0) throw new InvalidOperationException("脚本不符合该环境规则：" + string.Join("；", block));
        RequireSyntax(a);
        var scope = ScopeViolations(a, tables);
        if (scope.Count > 0) throw new InvalidOperationException("脚本超出了勾选的变更范围：" + string.Join("；", scope));
        var frozenU = ReadSnapshot(r);
        if (frozenU != null && (moduleCode != AuditStore.S(r, "module_code") || !dbs.OrderBy(x => x).SequenceEqual(ParseList(AuditStore.S(r, "db_names")).OrderBy(x => x))))
            throw new InvalidOperationException("已冻结规则的申请不能更换模块或目标库，请新建申请");
        var flowU = RequestFlow(cn, r, env);
        int needU = frozenU?.RequiredVotes ?? (flowU != null ? flowU.RequiredVotes : env.RequiredApprovals);
        string status = submit ? (needU <= 0 ? "approved" : "pending") : "draft";
        AuditStore.Exec(cn,
            @"update scr_request set title=@ti, db_name=@db, db_names=@dbs, module_code=@mc, tables_json=@tbs,
                sql_text=@sql, rollback_sql=@rb, reason=@rs, change_type=@ct, risk=@rk, sql_hash=@h, stmt_count=@sc,
                status=@st, updated_at=@ua, flow_id=@fl, required_approvals=@ra where id=@id",
            ("@ti", string.IsNullOrWhiteSpace(title) ? FirstLine(a) : title), ("@db", dbs.FirstOrDefault() ?? ""),
            ("@dbs", JsonList(dbs)), ("@mc", moduleCode ?? ""), ("@tbs", JsonList(tables ?? new List<string>())),
            ("@sql", sql), ("@rb", rollbackSql ?? ""), ("@rs", reason ?? ""), ("@ct", a.ChangeType), ("@rk", a.Risk),
            ("@h", SqlScript.Sha256(sql)), ("@sc", a.StatementCount), ("@st", status), ("@ua", Now()), ("@id", id),
            ("@fl", flowU?.Id ?? ""), ("@ra", needU));
        if (submit) AddAction(cn, id, "submit", s, "", "提交申请");
        Audit(cn, s.User.Username, "requestUpdate", AuditStore.S(r, "req_no"), submit ? "草稿提交" : "草稿更新");
        return new { ok = true, status, warnings = a.Warnings };
    }

    /// <summary>逗号分隔的多选值 → 列表（去重去空）。状态/环境都支持多选。</summary>
    static List<string> SplitSel(string s)
        => string.IsNullOrWhiteSpace(s) ? new List<string>()
           : s.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();

    /// <summary>值列表展开成 @p0,@p1… 并按序收进参数表。</summary>
    static string InParams(List<string> xs, string pref, List<(string, object?)> ps)
    {
        var names = new List<string>();
        for (int i = 0; i < xs.Count; i++) { string n = pref + i; names.Add(n); ps.Add((n, xs[i])); }
        return string.Join(",", names);
    }

    /// <summary>列表筛选条件（分页与计数共用同一套 where，避免"总数和列表口径不一致"）。</summary>
    (string Where, List<(string, object?)> Ps) RequestFilter(Session s, string scope, string status, string envId, string keyword)
    {
        var sb = new System.Text.StringBuilder("1=1");
        var ps = new List<(string, object?)>();
        bool privileged = HasRole(s, Roles.Admin) || HasRole(s, Roles.Approver) || HasRole(s, Roles.Executor);
        switch (scope)
        {
            case "mine": sb.Append(" and applicant=@me"); ps.Add(("@me", s.User.Username)); break;
            case "todo_approve": sb.Append(" and status='pending' and applicant<>@me"); ps.Add(("@me", s.User.Username)); break;
            case "todo_execute": sb.Append(" and status='approved'"); break;
            case "exec_issues":
                // 执行异常 = 执行中（在跑/可能卡住）+ 执行失败（要人处理）
                sb.Append(" and status in ('running','failed')");
                if (!privileged) { sb.Append(" and applicant=@me"); ps.Add(("@me", s.User.Username)); }
                break;
            default:
                if (!privileged) { sb.Append(" and applicant=@me"); ps.Add(("@me", s.User.Username)); }
                break;
        }
        var sts = SplitSel(status);
        if (sts.Count > 0) sb.Append(" and status in (").Append(InParams(sts, "@st", ps)).Append(")");
        var ens = SplitSel(envId);
        if (ens.Count > 0) sb.Append(" and env_id in (").Append(InParams(ens, "@ei", ps)).Append(")");
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            // 关键字也匹配“链路单号”（批量申请 SCRB-… 的主单），否则在待审批/待执行里搜链路单号查不到子单
            sb.Append(" and (title like @kw or req_no like @kw or applicant like @kw or db_name like @kw or env_code like @kw" +
                      " or exists (select 1 from scr_rollout ro where ro.id = rollout_id and ro.rollout_no like @kw)" +
                      ")");
            ps.Add(("@kw", "%" + keyword + "%"));
        }
        return (sb.ToString(), ps);
    }

    /// <summary>申请列表（服务端分页）。total 是"符合筛选条件的总条数"，不是本页条数。</summary>
    (List<RequestRow> Rows, int Total, int Page, int Size, int Pages) RequestQuery(
        Session s, string scope, string status, string envId, string keyword, int limit, int page, int pageSize,
        string sortBy = "created", string sortDir = "desc")
    {
        using var cn = Store.Open();
        var (w, ps) = RequestFilter(s, scope, status, envId, keyword);
        if (scope == "todo_approve" || scope == "todo_execute") w += TodoRuleFilter(cn, s, scope, ps);
        int size = Math.Clamp(pageSize > 0 ? pageSize : (limit > 0 ? limit : 100), 10, 1000);
        // count(*) 在窄链路上是一次往返：同样的筛选条件 20 秒内复用（翻页/来回切页不再重复数）
        string ck = w + "|" + string.Join(",", ps.Select(x => x.Item1 + "=" + x.Item2));
        int total;
        lock (CountCache)
        {
            if (CountCache.TryGetValue(ck, out var cv) && (DateTime.Now - cv.At).TotalSeconds < 20) total = cv.N;
            else
            {
                total = Conv(AuditStore.Scalar(cn, "select count(*) from scr_request where " + w, ps.ToArray()));
                CountCache[ck] = (total, DateTime.Now);
                if (CountCache.Count > 200) foreach (var k in CountCache.Where(x => (DateTime.Now - x.Value.At).TotalSeconds > 60).Select(x => x.Key).ToList()) CountCache.Remove(k);
            }
        }
        int pages = total <= 0 ? 1 : (total + size - 1) / size;
        int pg = Math.Clamp(page <= 0 ? 1 : page, 1, pages);
        // 排序：申请时间 / 执行时间（白名单，dir 只允许 asc/desc）。
        // 执行时间为空的单子必须排在最后（不管升降序），否则"未执行"的会把已执行的挤下去。
        string dir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "asc" : "desc";
        string orderBy = string.Equals(sortBy, "exec", StringComparison.OrdinalIgnoreCase)
            ? "(exec_at is null or exec_at='') asc, exec_at " + dir
            : "created_at " + dir;
        var list = AuditStore.Query(cn, "select * from scr_request where " + w + " order by " + orderBy
            + AuditStore.Limit(size, (pg - 1) * size), ps.ToArray()).Select(MapRequest).ToList();
        // 显示名一次批量取（窄链路上"为映射名字全表捞一次"是秒级开销，不能 N+1）
        // 批量申请父单（SCRB-…）不在 scr_request 里，列表里单独合成一行，
        // 并且插在它第一个子单之前 —— 这样"父单 + 链1/链2…"是相邻的。
        var rollIds = list.Where(x => !string.IsNullOrWhiteSpace(x.RolloutId)).Select(x => x.RolloutId).Distinct().ToList();
        var outRows = new List<RequestRow>();
        if (rollIds.Count > 0)
        {
            var ros = new Dictionary<string, (string No, string Title, string Applicant, string Created, string Progress, int Count, string Status, string Source)>();
            var rps2 = new List<(string, object?)>();
            var rn = new List<string>();
            for (int i = 0; i < rollIds.Count; i++) { rn.Add("@rb" + i); rps2.Add(("@rb" + i, rollIds[i])); }
            var kidsByRoll = new Dictionary<string, List<RequestRow>>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in AuditStore.Query(cn, "select * from scr_request where rollout_id in (" + string.Join(",", rn)
                        + ") order by rollout_seq", rps2.ToArray()).Select(MapRequest))
            {
                if (!kidsByRoll.TryGetValue(k.RolloutId, out var lst)) kidsByRoll[k.RolloutId] = lst = new List<RequestRow>();
                lst.Add(k);
            }
            foreach (var rr in AuditStore.Query(cn, "select * from scr_rollout where id in (" + string.Join(",", rn) + ")", rps2.ToArray()))
            {
                var ro = MapRollout(rr);
                if (string.IsNullOrWhiteSpace(ro.Id)) continue;
                var kids = kidsByRoll.TryGetValue(ro.Id, out var k2) ? k2 : new List<RequestRow>();
                ros[ro.Id] = (ro.RolloutNo, ro.Title, ro.Applicant, ro.CreatedAt, ProgressOf(kids),
                              kids.Count, DerivedStatus(ro, kids), AuditStore.S(rr, "source"));
            }
            // 同一批量的子单要按 链1→链2… 紧跟在父单后面（created_at 相同，不能靠排序保证）
            var byRoll = list.Where(x => !string.IsNullOrWhiteSpace(x.RolloutId))
                             .GroupBy(x => x.RolloutId)
                             .ToDictionary(g => g.Key, g => g.OrderBy(x => x.RolloutSeq).ToList());
            var emitted = new HashSet<string>();
            foreach (var r in list)
            {
                if (string.IsNullOrWhiteSpace(r.RolloutId)) { outRows.Add(r); continue; }
                if (!emitted.Add(r.RolloutId)) continue;          // 这个链的子单在第一次已经整组输出
                if (ros.TryGetValue(r.RolloutId, out var ro2))
                {
                    outRows.Add(new RequestRow
                    {
                        Id = r.RolloutId, ReqNo = ro2.No, Title = ro2.Title, Applicant = ro2.Applicant,
                        Status = ro2.Status, CreatedAt = ro2.Created, StatementCount = ro2.Count,
                        EnvCode = "批量申请", ChangeType = "rollout", Risk = "low",
                        IsRollout = true, RolloutProgress = ro2.Progress, RolloutChildCount = ro2.Count,
                        RequestType = ro2.Source == "pipeline" ? "流程批量" : "批量",
                        EnvId = "", DbName = r.DbName, DbNames = r.DbNames,
                    });
                }
                if (byRoll.TryGetValue(r.RolloutId, out var group)) outRows.AddRange(group);
            }
            // 子单的"申请类型"跟着所属批量单走（ros 在这个块里，必须写在块内）
            foreach (var r0 in outRows)
            {
                if (r0.IsRollout) continue;
                if (!string.IsNullOrWhiteSpace(r0.RolloutId) && ros.TryGetValue(r0.RolloutId, out var rt0))
                    r0.RequestType = rt0.Source == "pipeline" ? "流程批量" : "批量";
                if (string.IsNullOrWhiteSpace(r0.RequestType)) r0.RequestType = "单次";
            }
        }
        if (outRows.Count > 0) list = outRows;
        var labels = LabelsOfNames(cn, list.Select(x => x.Applicant).Concat(list.Select(x => x.ExecBy)));
        foreach (var r in list)
        {
            r.ApplicantLabel = labels.TryGetValue(r.Applicant, out var al) ? al : r.Applicant;
            r.ExecByLabel = string.IsNullOrWhiteSpace(r.ExecBy) ? "" : (labels.TryGetValue(r.ExecBy, out var el) ? el : r.ExecBy);
        }
        return (list, total, pg, size, pages);
    }

    static readonly Dictionary<string, (int N, DateTime At)> CountCache = new();

    public object RequestPage(Session s, string scope, string status, string envId, string keyword, int limit, int page, int pageSize,
                              string sortBy = "created", string sortDir = "desc")
    {
        var q = RequestQuery(s, scope, status, envId, keyword, limit, page, pageSize, sortBy, sortDir);
        return new { requests = q.Rows, total = q.Total, page = q.Page, pageSize = q.Size, pages = q.Pages };
    }

    /// <summary>兼容旧调用（只要行，不要分页信息）。</summary>
    public List<RequestRow> ListRequests(Session s, string scope, string status, string envId, string keyword, int limit)
        => RequestQuery(s, scope, status, envId, keyword, limit, 1, limit > 0 ? limit : 100).Rows;
    static RequestRow MapRequest(Dictionary<string, object?> r) => new()
    {
        Id = AuditStore.S(r, "id"),
        ReqNo = AuditStore.S(r, "req_no"),
        Title = AuditStore.S(r, "title"),
        EnvId = AuditStore.S(r, "env_id"),
        EnvCode = AuditStore.S(r, "env_code"),
        DbName = AuditStore.S(r, "db_name"),
        ChangeType = AuditStore.S(r, "change_type"),
        Risk = AuditStore.S(r, "risk"),
        Applicant = AuditStore.S(r, "applicant"),
        Status = AuditStore.S(r, "status"),
        Approvals = AuditStore.I(r, "approvals"),
        CreatedAt = AuditStore.S(r, "created_at"),
        UpdatedAt = AuditStore.S(r, "updated_at"),
        ExecAt = AuditStore.S(r, "exec_at"),
        ExecBy = AuditStore.S(r, "exec_by"),
        StatementCount = AuditStore.I(r, "stmt_count"),
        Reason = AuditStore.S(r, "reason"),
        RolloutId = AuditStore.S(r, "rollout_id"),
        RolloutSeq = AuditStore.I(r, "rollout_seq"),
        FlowId = AuditStore.S(r, "flow_id"),
        RequiredApprovals = AuditStore.I(r, "required_approvals"),
        ModuleCode = AuditStore.S(r, "module_code"),
        DbNames = ParseList(AuditStore.S(r, "db_names")),
        Tables = ParseList(AuditStore.S(r, "tables_json")),
    };

    static string JsonList(List<string> xs) => System.Text.Json.JsonSerializer.Serialize(xs ?? new List<string>());

    static List<string> ParseList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();
        try { return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json!) ?? new List<string>(); }
        catch { return new List<string>(); }
    }

    Dictionary<string, object?> LoadRequest(System.Data.Common.DbConnection cn, string id)
    {
        var rows = AuditStore.Query(cn, "select * from scr_request where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("申请不存在：" + id);
        return rows[0];
    }

    public object GetRequest(Session s, string id)
    {
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        string applicant = AuditStore.S(r, "applicant");
        if (applicant != s.User.Username && !HasRole(s, Roles.Approver) && !HasRole(s, Roles.Executor) && !HasRole(s, Roles.Admin))
            throw new InvalidOperationException("无权查看该申请");
        string sql = AuditStore.S(r, "sql_text");
        var a = SqlScript.Analyze(sql);
        var actionRows = AuditStore.Query(cn, "select * from scr_action where request_id=@id order by at", ("@id", id))
            .Select(x => new ActionRow
            {
                Action = AuditStore.S(x, "action"), Actor = AuditStore.S(x, "actor"), Role = AuditStore.S(x, "role"),
                Comment = AuditStore.S(x, "comment"), At = AuditStore.S(x, "at"),
            }).ToList();
        var actorLabels = LabelsOfNames(cn, actionRows.Select(a => a.Actor));
        foreach (var ar in actionRows)
            ar.ActorLabel = actorLabels.TryGetValue(ar.Actor, out var al2) ? al2 : ar.Actor;
        var actions = actionRows;
        var logs = AuditStore.Query(cn, "select * from scr_exec_log where request_id=@id order by db_name, seq_no", ("@id", id))
            .Select(x => new ExecLogRow
            {
                SeqNo = AuditStore.I(x, "seq_no"), DbName = AuditStore.S(x, "db_name"),
                StatementText = AuditStore.S(x, "statement_text"),
                StmtType = AuditStore.S(x, "stmt_type"), Status = AuditStore.S(x, "status"),
                Affected = AuditStore.L(x, "affected"), DurationMs = AuditStore.L(x, "duration_ms"),
                ConnectMs = AuditStore.L(x, "connect_ms"),
                Error = AuditStore.S(x, "error"), At = AuditStore.S(x, "at"),
            }).ToList();
        EnvDto? env = null;
        try { env = LoadEnv(cn, AuditStore.S(r, "env_id")); } catch { }
        var flowRows = FlowRows(cn);
        // 申请单上记的流程优先（提交那一刻定下的），没有才按 库(模块)→环境 解析（兼容老数据）
        var frozen = ReadSnapshot(r);
        var flow = RequestFlow(cn, r, env);
        int required = AuditStore.I(r, "required_approvals");
        if (frozen != null) required = frozen.RequiredVotes;
        else if (required <= 0) required = flow != null ? flow.RequiredVotes : (env?.RequiredApprovals ?? 1);
        var approvers = AuditStore.Query(cn, "select distinct actor from scr_action where request_id=@id and action='approve'", ("@id", id))
            .Select(x => AuditStore.S(x, "actor")).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        var labels = LabelsOfNames(cn, approvers.Append(applicant));
        string status = AuditStore.S(r, "status");
        // 批量申请（环境链）上下文
        object? rolloutInfo = null;
        string rolloutId = AuditStore.S(r, "rollout_id");
        if (!string.IsNullOrEmpty(rolloutId))
        {
            var children = RolloutChildren(cn, rolloutId);
            var roRows = AuditStore.Query(cn, "select * from scr_rollout where id=@id", ("@id", rolloutId));
            rolloutInfo = new
            {
                id = rolloutId,
                rolloutNo = roRows.Count > 0 ? AuditStore.S(roRows[0], "rollout_no") : "",
                title = roRows.Count > 0 ? AuditStore.S(roRows[0], "title") : "",
                seq = AuditStore.I(r, "rollout_seq"),
                total = children.Count,
                progress = ProgressOf(children),
                children = children.Select(c => new { id = c.Id, reqNo = c.ReqNo, envCode = c.EnvCode, status = c.Status, seq = c.RolloutSeq }),
            };
        }
        var modNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var mr in AuditStore.Query(cn, "select code, name from scr_module"))
            {
                var mc0 = AuditStore.S(mr, "code"); if (mc0.Length > 0) modNames[mc0] = AuditStore.S(mr, "name");
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[detail] modules: " + ex.Message.Replace("\n", " ")); }
        bool canApprove = status == "pending" && (HasRole(s, Roles.Approver) || HasRole(s, Roles.Admin))
            && applicant != s.User.Username
            && (flow == null || flow.ApproverIds.Contains(s.User.Id) || HasRole(s, Roles.Admin));
        bool canExecute = (status == "approved" || status == "failed") && CanExecuteRule(s, r, env, flow);
        return new
        {
            request = MapRequest(r),
            sqlText = sql,
            rollbackSql = AuditStore.S(r, "rollback_sql"),
            sqlHash = AuditStore.S(r, "sql_hash"),
            execResult = AuditStore.S(r, "exec_result"),
            execAffected = AuditStore.L(r, "exec_affected"),
            analysis = new
            {
                changeType = a.ChangeType, risk = a.Risk, statementCount = a.StatementCount, warnings = a.Warnings,
                statements = a.Statements.Select(x => new { seq = x.Seq, type = x.Type, kind = x.Kind, target = x.Target, preview = x.Preview, flags = x.Flags }),
            },
            env = env,
            // 模块字典：aggr,dept → 聚合（aggr）、存款（dept）
            moduleLabels = (AuditStore.S(r, "module_code") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0)
                .Select(code => modNames.TryGetValue(code, out var mn) && !string.IsNullOrWhiteSpace(mn) ? $"{mn}（{code}）" : code)
                .ToList(),
            flow = flow == null ? null : new
            {
                flow.Id, flow.FlowNo, flow.Name, flow.ApproverNames, flow.ApproverIds, flow.ExecutorName, flow.ExecutorId,
                flow.RequiredVotes, flow.Rule, flow.ExecutorIds, flow.ExecutorNames,
            },
            flowSnapshot = frozen,
            flowSource = frozen?.Source ?? "legacy",
            requiredApprovals = required,
            approvers = approvers.Select(x => labels.TryGetValue(x, out var lb2) ? lb2 : x).ToList(),
            applicantLabel = labels.TryGetValue(applicant, out var al) ? al : applicant,
            execByLabel = string.IsNullOrWhiteSpace(AuditStore.S(r, "exec_by")) ? ""
                : (labels.TryGetValue(AuditStore.S(r, "exec_by"), out var ebl) ? ebl : AuditStore.S(r, "exec_by")),
            actions,
            execLogs = logs,
            canApprove,
            canExecute,
            canCancel = (applicant == s.User.Username || HasRole(s, Roles.Admin))
                        && status != "executed" && status != "cancelled" && status != "running",
            // 撤回（回到草稿）只对"待审批"的单子开放；退回后的修改走 canEdit
            canWithdraw = (applicant == s.User.Username || HasRole(s, Roles.Admin)) && status == "pending",
            canEdit = applicant == s.User.Username && (status == "draft" || status == "rejected"),
            canResubmit = applicant == s.User.Username && status == "rejected",
            sqlChanged = AuditStore.S(r, "sql_hash") != SqlScript.Sha256(sql),
            // 上次执行停在哪（侧车重启/超时中断后，界面靠这个说清"断在哪个库第几条"）
            lastProgress = ProgressOf(cn, id),
            myChecks = MyCheckState(cn, AuditStore.S(r, "sql_hash"), id, s),
            rollout = rolloutInfo,
            execBlock = ExecutionBlock(cn, r),
            isAdmin = HasRole(s, Roles.Admin),
            scopeViolations = ScopeViolations(a, ParseList(AuditStore.S(r, "tables_json"))),
        };
    }

    int CountApprovals(System.Data.Common.DbConnection cn, string id, string applicant)
    {
        // 不能自审的规则在 Approve() 里已经拦住（管理员自审除外），因此这里按“去重后的审批人”计票。
        var rows = AuditStore.Query(cn, "select distinct actor from scr_action where request_id=@id and action='approve'", ("@id", id));
        return rows.Select(x => AuditStore.S(x, "actor")).Count(x => !string.IsNullOrWhiteSpace(x));
    }

    public object Approve(Session s, string id, string comment)
    {
        if (!HasRole(s, Roles.Approver) && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("当前账号没有「审批人」角色");
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        if (AuditStore.S(r, "status") != "pending") throw new InvalidOperationException("该申请当前状态为 " + AuditStore.S(r, "status") + "，不能审批");
        string applicant = AuditStore.S(r, "applicant");
        bool self = applicant == s.User.Username;
        if (self && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("不能审批自己提交的申请");
        var env = LoadEnv(cn, AuditStore.S(r, "env_id"));
        var flow = RequestFlow(cn, r, env);
        if (flow != null)
        {
            if (!flow.ApproverIds.Contains(s.User.Id) && !HasRole(s, Roles.Admin))
                throw new InvalidOperationException(
                    $"该环境的审批流程「{flow.Name}」只允许指定审批人审批：{string.Join("、", flow.ApproverNames)}（管理员可代审）");
        }
        else if (env.RequiredApprovals <= 0)
        {
            throw new InvalidOperationException("该环境未关联审批流程（免审批），无需审批");
        }
        int need = AuditStore.I(r, "required_approvals");
        if (ReadSnapshot(r) is { } frozenA) need = frozenA.RequiredVotes;
        else if (need <= 0) need = flow != null ? flow.RequiredVotes : env.RequiredApprovals;
        RequireMyChecks(cn, id, AuditStore.S(r, "sql_hash"), s);
        var already = AuditStore.Query(cn, "select id from scr_action where request_id=@id and action='approve' and actor=@a",
            ("@id", id), ("@a", s.User.Username));
        bool repeat = already.Count > 0;
        if (!repeat)
            AddAction(cn, id, "approve", s, self ? "（管理员自审）" + (comment ?? "") : (comment ?? ""));
        int n = CountApprovals(cn, id, applicant);
        bool pass = n >= Math.Max(0, need);
        AuditStore.Exec(cn, "update scr_request set approvals=@n, status=@st, updated_at=@ua where id=@id",
            ("@n", n), ("@st", pass ? "approved" : "pending"), ("@ua", Now()), ("@id", id));
        Audit(cn, s.User.Username, repeat ? "approveRepeat" : "approve", AuditStore.S(r, "req_no"),
            $"[{(flow == null ? "默认规则" : "流程 " + flow.FlowNo)}] 第 {n}/{need} 票{(pass ? "，审批通过" : "")}。{comment}");
        if (repeat) return new { ok = true, repeated = true, approvals = n, required = need, status = pass ? "approved" : "pending" };
        return new { ok = true, approvals = n, required = need, status = pass ? "approved" : "pending" };
    }

    public object Reject(Session s, string id, string comment)
    {
        if (!HasRole(s, Roles.Approver) && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("当前账号没有「审批人」角色");
        if (string.IsNullOrWhiteSpace(comment)) throw new InvalidOperationException("驳回必须填写原因");
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        if (AuditStore.S(r, "status") != "pending") throw new InvalidOperationException("只有待审批的申请可以驳回");
        if (AuditStore.S(r, "applicant") == s.User.Username && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("不能驳回自己提交的申请");
        var rejectFlow = RequestFlow(cn, r, LoadEnv(cn, AuditStore.S(r, "env_id")));
        if (ReadSnapshot(r) != null && rejectFlow != null && !rejectFlow.ApproverIds.Contains(s.User.Id) && !HasRole(s, Roles.Admin))
            throw new InvalidOperationException("不在冻结审批人名单中，不能驳回");
        AddAction(cn, id, "reject", s, comment!);
        AuditStore.Exec(cn, "update scr_request set status='rejected', updated_at=@ua where id=@id", ("@ua", Now()), ("@id", id));
        Audit(cn, s.User.Username, "reject", AuditStore.S(r, "req_no"), comment!);
        return new { ok = true, status = "rejected" };
    }

    public object SubmitDraft(Session s, string id)
    {
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        string stSub = AuditStore.S(r, "status");
        if (stSub != "draft" && stSub != "rejected") throw new InvalidOperationException("只有草稿或已退回的申请可以提交");
        if (AuditStore.S(r, "applicant") != s.User.Username && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("只能提交自己的申请");
        var env = LoadEnv(cn, AuditStore.S(r, "env_id"));
        string st = (ReadSnapshot(r)?.RequiredVotes ?? env.RequiredApprovals) <= 0 ? "approved" : "pending";
        AuditStore.Exec(cn, "update scr_request set status=@st, updated_at=@ua where id=@id", ("@st", st), ("@ua", Now()), ("@id", id));
        AddAction(cn, id, "submit", s, "", "提交申请");
        Audit(cn, s.User.Username, "requestSubmit", AuditStore.S(r, "req_no"), "草稿提交");
        return new { ok = true, status = st };
    }

    /// <summary>
    /// 撤回：申请人把自己**待审批**的单子收回来，回到草稿（可改脚本、可再提交）。
    /// 注意：撤回 ≠ 废弃。废弃是 Cancel（终态 cancelled），两者必须分开，否则"撤回"会把单子作废掉。
    /// </summary>
    public object Withdraw(Session s, string id, string comment)
    {
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        string st = AuditStore.S(r, "status");
        if (AuditStore.S(r, "applicant") != s.User.Username && !HasRole(s, Roles.Admin))
            throw new InvalidOperationException("只能撤回自己提交的申请");
        if (st == "draft") throw new InvalidOperationException("这单已经是草稿");
        if (st != "pending") throw new InvalidOperationException($"只有「待审批」的申请可以撤回（当前：{StatusCn(st)}）；审批通过后请用「废弃」");
        AuditStore.Exec(cn, "update scr_request set status='draft', approvals=0, updated_at=@ua where id=@id and status='pending'",
            ("@ua", Now()), ("@id", id));
        AddAction(cn, id, "withdraw", s, "", string.IsNullOrWhiteSpace(comment) ? "撤回申请（回到草稿，可修改后重新提交）" : comment!);
        Audit(cn, s.User.Username, "requestWithdraw", AuditStore.S(r, "req_no"), comment ?? "");
        return new { ok = true, status = "draft" };
    }

    public object Cancel(Session s, string id, string comment)
    {
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        if (AuditStore.S(r, "applicant") != s.User.Username && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("只能废弃自己的申请");
        string st = AuditStore.S(r, "status");
        if (st == "executed") throw new InvalidOperationException("已执行成功的申请不能废弃（如需回滚请提交新的变更申请）");
        if (st == "running") throw new InvalidOperationException("正在执行的申请不能废弃，先等它结束（或管理员重置）");
        if (st == "cancelled") throw new InvalidOperationException("该申请已废弃");
        string action = (st == "failed" || st == "rejected") ? "rollback" : "cancel";
        AuditStore.Exec(cn, "update scr_request set status='cancelled', updated_at=@ua where id=@id", ("@ua", Now()), ("@id", id));
        AddAction(cn, id, action, s, "", comment ?? (action == "rollback" ? "执行失败/退回后废弃，可重新提交" : "废弃申请（不再使用）"));
        Audit(cn, s.User.Username, action == "rollback" ? "requestRollback" : "requestCancel", AuditStore.S(r, "req_no"), comment ?? "");
        return new { ok = true, status = "cancelled" };
    }

    /* ================= 执行 ================= */

    /// <summary>
    /// 执行进度落库（覆盖写，10 秒一次）：进度只在侧车内存里，DBX 一重启就没了 ——
    /// 落库后详情页能说清"上次执行断在哪个库、第几条、跑了多久"。
    /// </summary>
    void SaveProgress(System.Data.Common.DbConnection cn, string id, string db, int dbIndex, int dbTotal,
                      int seq, int stmtTotal, int elapsedSec)
    {
        try
        {
            var ps = new (string, object?)[]
            {
                ("@id", id), ("@db", db ?? ""), ("@di", dbIndex), ("@dt", dbTotal),
                ("@sq", seq), ("@st", stmtTotal), ("@el", elapsedSec), ("@h", Host()), ("@at", Now()),
            };
            if (Store.IsMySql)
                AuditStore.Exec(cn,
                    @"insert into scr_exec_progress (request_id, db_name, db_index, db_total, seq, stmt_total, elapsed_sec, host, at)
                      values (@id, @db, @di, @dt, @sq, @st, @el, @h, @at)
                      on duplicate key update db_name=values(db_name), db_index=values(db_index), db_total=values(db_total),
                        seq=values(seq), stmt_total=values(stmt_total), elapsed_sec=values(elapsed_sec), host=values(host), at=values(at)",
                    ps);
            else
                AuditStore.Exec(cn,
                    @"insert or replace into scr_exec_progress (request_id, db_name, db_index, db_total, seq, stmt_total, elapsed_sec, host, at)
                      values (@id, @db, @di, @dt, @sq, @st, @el, @h, @at)",
                    ps);
        }
        catch (Exception ex) { Console.Error.WriteLine("[exec] progress: " + ex.Message.Split('\n')[0]); }
    }

    /// <summary>上次执行停在哪（没有进度记录 = null）。</summary>
    object? ProgressOf(System.Data.Common.DbConnection cn, string id)
    {
        try
        {
            var rows = AuditStore.Query(cn, "select * from scr_exec_progress where request_id=@id", ("@id", id));
            if (rows.Count == 0) return null;
            var x = rows[0];
            return new
            {
                db = AuditStore.S(x, "db_name"), dbIndex = AuditStore.I(x, "db_index"), dbTotal = AuditStore.I(x, "db_total"),
                seq = AuditStore.I(x, "seq"), stmtTotal = AuditStore.I(x, "stmt_total"),
                elapsedSec = AuditStore.I(x, "elapsed_sec"), host = AuditStore.S(x, "host"), at = AuditStore.S(x, "at"),
            };
        }
        catch { return null; }
    }

    /// <summary>详情页轮询用的轻量进度接口：只回状态 + 内存进度 + 落库进度，避免每 3 秒拉整张单据。</summary>
    public object ProgressInfo(Session s, string id)
    {
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select status from scr_request where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("找不到该申请");
        string stt = AuditStore.S(rows[0], "status");
        ExecJobs.TryGetValue(id ?? "", out var pg);
        return new
        {
            running = stt == "running",
            status = stt,
            live = pg != null && pg.Running,
            db = pg?.Db ?? "", dbIndex = pg?.DbIndex ?? 0, dbTotal = pg?.DbTotal ?? 0,
            seq = pg?.Seq ?? 0, stmtTotal = pg?.StmtTotal ?? 0,
            elapsedSec = pg == null ? 0 : (int)(DateTime.Now - pg.Start).TotalSeconds,
            last = pg?.Last ?? "",
            progress = ProgressOf(cn, id),
        };
    }

    public object Execute(Session s, string id, bool dryRun, bool stopOnError, int parallel = 0)
    {
        using var cn = Store.Open();
        var r = LoadRequest(cn, id);
        string status = AuditStore.S(r, "status");
        if (dryRun)
        {
            if (status != "approved" && status != "pending" && status != "draft")
                throw new InvalidOperationException("当前状态不能预演：" + status);
        }
        else if (status != "approved" && status != "failed")
        {
            throw new InvalidOperationException("只有审批通过（或上次执行失败可重试）的申请才能执行，当前状态：" + status);
        }
        var env = LoadEnv(cn, AuditStore.S(r, "env_id"));
        string applicant = AuditStore.S(r, "applicant");
        bool isExecutor = HasRole(s, Roles.Executor) || HasRole(s, Roles.Admin);
        int executorRequired = ReadSnapshot(r)?.ExecutorRequired ?? env.ExecutorRequired;
        if (!dryRun && executorRequired == 1 && !isExecutor)
            throw new InvalidOperationException("该环境要求由「执行人」执行，当前账号没有执行权限");
        if (!dryRun && executorRequired != 1 && !isExecutor && applicant != s.User.Username)
            throw new InvalidOperationException("无权执行该申请");
        var flowEx = RequestFlow(cn, r, env);
        var allowedExec = flowEx == null ? new List<string>() : (flowEx.ExecutorIds ?? new List<string>());
        if (!dryRun && flowEx != null && allowedExec.Count > 0
            && !allowedExec.Contains(s.User.Id) && !HasRole(s, Roles.Admin))
            throw new InvalidOperationException($"该执行的执行人由流程「{flowEx.Name}」指定：{string.Join("、", flowEx.ExecutorNames)}（名单内任一人均可执行，管理员可代执行）");

        string reqNo = AuditStore.S(r, "req_no");
        var req = MapRequest(r);
        var dbs = req.DbNames.Count > 0 ? req.DbNames
                  : (string.IsNullOrWhiteSpace(req.DbName) ? new List<string>() : new List<string> { req.DbName });

        // Acquire across sidecar processes before any failure path can write request state/logs.
        if (!dryRun)
        {
            var gate = ExecutionBlock(cn, r);
            if (gate != null) throw new InvalidOperationException(gate);
            ClaimExecution(cn, id);
        }
        // 统一失败出口：任何执行尝试（含预检、连接失败）都要留痕，并且不允许流程卡死
        void Fail(string msg, bool keepExecutable, long connectMs = 0)
        {
            if (dryRun) throw new InvalidOperationException(msg);
            try
            {
                string at = Now();
                string dbMsg = Clip(msg);
                foreach (var db in dbs.Count > 0 ? dbs : new List<string> { "" })
                {
                    InsertExecLog(cn, null, id, db, 0, "", "CONNECT", "error", 0, 0, connectMs, dbMsg, at);
                }
                AuditStore.Exec(cn,
                    @"update scr_request set status=@st, exec_at=@ea, exec_by=@eb, exec_result=@er, updated_at=@ua where id=@id",
                    ("@st", keepExecutable ? "approved" : "failed"), ("@ea", at), ("@eb", s.User.Username),
                    ("@er", Clip((keepExecutable ? "执行尝试失败（可重试）：" : "执行失败：") + msg)), ("@ua", at), ("@id", id));
                AddAction(cn, id, keepExecutable ? "execute_error" : "execute_failed", s, "", Clip(msg));
                Audit(cn, s.User.Username, "executeError", reqNo, Clip(msg));
            }
            catch (Exception ex2) { Console.Error.WriteLine("[exec] record failure failed: " + ex2.Message.Split('\n')[0]); }
            throw new InvalidOperationException(msg);
        }

        string sql = AuditStore.S(r, "sql_text");
        if (AuditStore.S(r, "sql_hash") != SqlScript.Sha256(sql))
            Fail("脚本内容与提交时不一致（哈希不匹配），已拒绝执行", true);
        var analysis = SqlScript.Analyze(sql);
        var block = SqlScript.CheckPolicy(analysis, env.AllowDdl, env.AllowDml, env.ForbidPatterns);
        if (block.Count > 0) Fail("脚本不符合环境规则：" + string.Join("；", block), true);
        if (dbs.Count == 0) Fail("该申请没有目标库，请作废后重新提交", false);
        var scope = ScopeViolations(analysis, req.Tables);
        if (scope.Count > 0) Fail("脚本超出该申请勾选的变更范围：" + string.Join("；", scope), true);

        // 执行看门狗：一条语句长时间没有进展就自动中止 + 标记失败，
        // 绝不能永远显示「执行中」（现场看到的现象：报错了、状态还停在执行中，谁都不敢动）。
        int execTimeoutSec = EnvInt("SCR_EXEC_TIMEOUT_SECONDS", 600);
        // 重建类 DDL（drop/create/alter）本身就可能跑十几分钟：给更宽的阈值，
        // 否则会把"正在重建大表"当成"卡住"直接 KILL（KILL 掉的重建还得自己收拾）。
        bool hasDdl = analysis.Statements.Any(x => string.Equals(x.Kind, "ddl", StringComparison.OrdinalIgnoreCase));
        if (hasDdl) execTimeoutSec = Math.Max(execTimeoutSec, EnvInt("SCR_EXEC_DDL_TIMEOUT_SECONDS", 1800));
        Program.Log($"[exec] {id} 超时阈值 {execTimeoutSec}s（" + (hasDdl ? "含 DDL，按重建类放宽" : "仅 DML/DQL") + "）");
        var activeConnIds = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();
        DbxStore.ConnectionInfo? killCi = null;
        string killPw = "", killDb = dbs.FirstOrDefault() ?? "";
        var hbCn = dryRun ? null : Store.Open();
        var hbLock = new object();
        DateTime lastBeatAt = DateTime.MinValue;
        void Heartbeat()
        {
            // 只有 running 才刷：被人工重置/作废之后不能再把时间戳改回去
            lock (hbLock)
            {
                try { AuditStore.Exec(hbCn!, "update scr_request set updated_at=@ua where id=@id and status='running'", ("@ua", Now()), ("@id", id)); }
                catch (Exception ex) { Console.Error.WriteLine("[hb] " + ex.Message.Split('\n')[0]); }
            }
        }

        // 抢占执行权，避免重复执行 / 允许失败后重试
        var abort = new CancellationTokenSource();
        if (!dryRun)
        {
            lastBeatAt = DateTime.Now;
            ExecAborts[id] = abort;
            // 本次执行重新记录明细：边跑边写，中途卡住也能看出跑到哪个库了
            // （原来只在整次结束才 delete+insert，卡住时库里留的是上一次的记录）
            AuditStore.Exec(cn, "delete from scr_exec_log where request_id=@id", ("@id", id));
            Task.Run(() => WatchExec(id, execTimeoutSec, activeConnIds, () => (killCi, killPw, killDb), abort));
        }

        // 明细增量落库：work 在多个线程里跑，审核库连接不能并发用，统一加锁写
        object logLock = new object();
        var writtenDbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var logCn = dryRun ? null : Store.Open();
        void WriteDbRows(string db, string err, long connectMs, List<StmtResult> res)
        {
            lock (logLock)
            {
                try
                {
                    if (!string.IsNullOrEmpty(err))
                    {
                        InsertExecLog(logCn!, null, id, db, 0, "", "CONNECT", "error", 0, 0, connectMs, err, Now());
                    }
                    else
                    {
                        InsertExecLogMany(logCn!, id, db, res, connectMs, Now());
                    }
                    writtenDbs.Add(db);
                }
                catch (Exception ex) { Console.Error.WriteLine("[exec] write log " + db + ": " + ex.Message.Split('\n')[0]); }
            }
        }

        // 进度落库 + 心跳：每 10 秒写一次"当前库/第几条/已耗时"（并刷新 updated_at，
        // 否则一条慢语句跑 20 分钟时会被自愈扫成"卡住"）。
        using var progressTimer = dryRun ? null : new System.Threading.Timer(_ =>
        {
            if (abort.IsCancellationRequested) return;
            lock (hbLock)
            {
                try
                {
                    AuditStore.Exec(hbCn!, "update scr_request set updated_at=@ua where id=@id and status='running'",
                        ("@ua", Now()), ("@id", id));
                    ExecJobs.TryGetValue(id, out var pgp);
                    int el = pgp == null ? 0 : (int)(DateTime.Now - pgp.Start).TotalSeconds;
                    SaveProgress(hbCn!, id, pgp?.Db ?? "", pgp?.DbIndex ?? 0, pgp?.DbTotal ?? dbs.Count,
                                 pgp?.Seq ?? 0, pgp?.StmtTotal ?? 0, el);
                }
                catch (Exception ex) { Console.Error.WriteLine("[hb] " + ex.Message.Split('\n')[0]); }
            }
        }, null, 3000, 10000);

        // 逐库执行：同一实例（host:port:user+口令）上的多个库复用同一条连接，库用 use 切换，
        // 省掉每库一次 TCP+认证握手（实测 0.6-1.7s/次）；脚本里含 set/事务/锁/临时表时自动退回“每库新建连接”。
        // 逐库执行：库与库之间可并行（parallel，默认 4，UI 可选；1 = 串行），库内语句严格按顺序。
        // 串行时同一实例（host:port:user+口令）上的多个库复用一条连接（库用 use 切），
        // 省掉每库一次 TCP+认证握手（实测 0.6-1.7s/次）；并行时每库独立连接（一条连接不能并发跑命令），
        // 建连本身是并发的，墙钟时间约等于一次握手。
        int degree = Math.Max(1, Math.Min(16, parallel <= 0 ? 1 : parallel));
        if (ExecJobs.TryGetValue(id, out var pgT)) pgT.DbTotal = dbs.Count;
        var dbCfg = EnvDbsByNames(cn, env, dbs);       // 一次查回所有库的配置（原来每库查一次审核库）
        var reuseConns = !SessionStateRisk(analysis);
        using var conns = new DbConnCache(reuseConns && degree <= 1);
        // 表结构变更日志（原型）：并发执行时先收集，跑完统一落库
        var tableChanges = new System.Collections.Concurrent.ConcurrentBag<TableChangeRow>();
        var perDbRows = RunPerDb(dbs, degree, stopOnError: !dryRun && stopOnError, work: (db) =>
        {
            long connectMs = 0;
            string? connKey = null;
            try
            {
                if (abort.IsCancellationRequested)
                    return (Db: db, Conn: "", Results: new List<StmtResult>(),
                            Error: "执行已中止（超时/重置），本库未执行", ConnectMs: 0L, Bad: true);
                // 一开始就把"当前在哪个库"写进进度对象，别等第一条语句跑完（大表重建一条语句就要十几分钟）
                if (ExecJobs.TryGetValue(id, out var pgs))
                {
                    pgs.Db = db; pgs.DbIndex = Math.Max(1, dbs.IndexOf(db) + 1); pgs.DbTotal = dbs.Count;
                    pgs.LastProgressAt = DateTime.Now;
                }
                dbCfg.TryGetValue(db, out var edb);
                var (ci, pw, how) = ResolveTarget(env, edb);
                var target = conns.Get(ci, pw, db, out connectMs, out connKey);
                if (killCi == null) { killCi = ci; killPw = pw; }   // 只给看门狗 KILL 用，不落库
                // 表结构变更日志（原型）：DDL 执行前后各拍一次目标表结构
                var ddlTables = analysis.Statements.Where(x => x.IsDdl && !string.IsNullOrWhiteSpace(x.Target))
                    .Select(x => x.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var snapBefore = dryRun || ddlTables.Count == 0 ? null : SnapTableCols(target, db, ddlTables);
                var res = Executor.Run(target, db, analysis.Statements, dryRun, stopOnError,
                    (seq, r) =>
                    {
                        // 心跳按 10 秒节流：每完成一条语句都写库在窄链路上太贵
                        if ((DateTime.Now - lastBeatAt).TotalSeconds >= 10) { lastBeatAt = DateTime.Now; Heartbeat(); }
                        if (ExecJobs.TryGetValue(id, out var pg0))
                        {
                            pg0.Db = db; pg0.DbIndex = Math.Max(1, dbs.IndexOf(db) + 1); pg0.Seq = seq; pg0.StmtTotal = analysis.Statements.Count;
                            pg0.LastProgressAt = DateTime.Now;   // 看门狗只认这个时间
                            pg0.Last = r.Type + " #" + r.Seq + " " + (r.Status == "ok" ? "成功" : r.Status);
                        }
                    },
                    cid => activeConnIds[cid] = db,
                    aborted: () => abort.IsCancellationRequested,
                    commandTimeoutSec: execTimeoutSec);
                WriteDbRows(db, "", connectMs, res);
                if (snapBefore != null)
                {
                    try
                    {
                        var snapAfter = SnapTableCols(target, db, ddlTables);
                        foreach (var kv0 in snapBefore)
                        {
                            snapAfter.TryGetValue(kv0.Key, out var cols1);
                            cols1 ??= new Dictionary<string, string>();
                            var diff = DiffCols(kv0.Value, cols1);
                            if (diff == "") continue;              // 结构没变不记
                            var stmts = analysis.Statements.Where(x => x.IsDdl
                                && string.Equals(x.Target, kv0.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                            tableChanges.Add(new TableChangeRow
                            {
                                EnvCode = env.Code ?? "", Db = db, Table = kv0.Key,
                                Op = stmts.Count > 0 ? stmts[0].Type : "",
                                Ddl = string.Join("\n", stmts.Select(x => x.Text)),
                                Before = ColsToText(kv0.Value), After = ColsToText(cols1), Diff = diff,
                            });
                        }
                    }
                    catch (Exception ex0) { Console.Error.WriteLine("[tablechange] snapshot failed: " + ex0.Message.Split('\n')[0]); }
                }
                if (res.Any(x => x.Status == "error" && IsConnLevelError(x.Error)))
                    conns.Evict(connKey);   // 超时/连接类错误：这条连接可能已坏，别让后面的库接着用
                return (Db: db, Conn: string.IsNullOrWhiteSpace(ci.Name) ? ci.Id : ci.Name, Results: res, Error: "",
                        ConnectMs: connectMs, Bad: (!dryRun && stopOnError && res.Any(x => x.Status == "error")));
            }
            catch (Exception ex)
            {
                conns.Evict(connKey);   // 连接可能已经坏了：剔除缓存，后续库重新建连
                WriteDbRows(db, ex.Message, connectMs, new List<StmtResult>());
                return (Db: db, Conn: "", Results: new List<StmtResult>(), Error: ex.Message, ConnectMs: connectMs, Bad: true);
            }
        }, isFailure: r => r.Bad || r.Error != "");
        var perDb = perDbRows.Select(x => (x.Db, x.Conn, x.Results, x.Error, x.ConnectMs)).ToList();

        // 表结构变更日志（原型）：只记真正发生变化的表
        if (!dryRun && !tableChanges.IsEmpty)
        {
            try
            {
                using var cnTc = Store.Open();
                foreach (var c in tableChanges)
                    AuditStore.Exec(cnTc,
                        "insert into scr_table_change (id, request_id, req_no, env_code, db_name, table_name, op, ddl, cols_before, cols_after, diff, exec_by, exec_at) " +
                        "values (@id,@rid,@rno,@env,@db,@tb,@op,@ddl,@b,@a,@d,@by,@at)",
                        ("@id", AuditStore.NewId("tc")), ("@rid", id), ("@rno", reqNo), ("@env", c.EnvCode), ("@db", c.Db),
                        ("@tb", c.Table), ("@op", c.Op), ("@ddl", Clip(c.Ddl, 4000)), ("@b", Clip(c.Before, 20000)),
                        ("@a", Clip(c.After, 20000)), ("@d", Clip(c.Diff, 4000)), ("@by", s.User.Username), ("@at", Now()));
            }
            catch (Exception ex1) { Console.Error.WriteLine("[tablechange] write failed: " + ex1.Message.Split('\n')[0]); }
        }

        // 中止（stopOnError）后**没跑到的库**也要留痕：否则界面上只看到跑过的那 1 个库，
        // 看起来像"卡住了"，也看不出还有几个库没执行。
        var ranDbs = new HashSet<string>(perDb.Select(x => x.Db), StringComparer.OrdinalIgnoreCase);
        var notRunDbs = dbs.Where(d => !ranDbs.Contains(d)).ToList();
        if (notRunDbs.Count > 0)
        {
            perDb.AddRange(notRunDbs.Select(db => (
                Db: db, Conn: "",
                Results: analysis.Statements.Select(st2 => new StmtResult
                {
                    Seq = st2.Seq, StatementText = st2.Text, Type = st2.Type,
                    Status = "skipped", Error = "前序库失败已中止，本库未执行（可重试）",
                }).ToList(),
                Error: "", ConnectMs: 0L)));
        }

        // 所有库都没连上/都失败：写清原因后保持可重试，不让单据卡在 running
        if (!dryRun && perDb.Count > 0 && perDb.All(x => x.Error != ""))
            Fail($"{perDb[0].Db} 等 {perDb.Count} 个库执行失败：{perDb[0].Error}", true, perDb[0].ConnectMs);

        var allResults = perDb.SelectMany(x => x.Results).ToList();
        long affected = allResults.Where(x => x.Status == "ok").Sum(x => x.Affected);
        int okCount = allResults.Count(x => x.Status == "ok");
        int errCount = allResults.Count(x => x.Status == "error") + perDb.Count(x => x.Error != "");
        int skipCount = allResults.Count(x => x.Status == "skipped");
        string dbSummary = string.Join("；", perDb.Select(x =>
        {
            if (x.Error != "") return $"{x.Db} 连接失败({x.Error})";
            int okN = x.Results.Count(y => y.Status == "ok");
            int errN = x.Results.Count(y => y.Status == "error");
            if (errN == 0 && okN == 0) return $"{x.Db}：未执行";
            StmtResult? firstErr = x.Results.FirstOrDefault(y => y.Status == "error");
            string detail = firstErr == null ? "" : $"（第 {firstErr.Seq} 条：{Preview(ExplainMySqlError(firstErr.Error))}）";
            return $"{x.Db}：{okN} 成功/{errN} 失败{detail}";
        }));
        // 中止时把"跑到哪、还剩几个库"写进摘要，一眼看懂不是卡住
        if (!dryRun && notRunDbs.Count > 0)
        {
            var firstBad = perDb.FirstOrDefault(x => x.Results.Any(y => y.Status == "error"));
            dbSummary = $"已中止：{(firstBad.Db ?? "首个库")} 执行报错，其余 {notRunDbs.Count} 个库未执行"
                      + $"（{string.Join("、", notRunDbs)}）；修好后在详情页点「重试执行」｜" + dbSummary;
        }
        string summary = dryRun
            ? $"预演完成（{perDb.Count}/{dbs.Count} 个库）：{okCount} 条成功 / {errCount} 条失败 / {skipCount} 条跳过（DDL 不预演）；事务已回滚，DML 未生效｜{dbSummary}"
            : $"{string.Join("、", perDb.Select(x => x.Db))}：{okCount} 条成功 / {errCount} 条失败" + (skipCount > 0 ? $"/ {skipCount} 条跳过" : "") + $"，影响行数 {affected}｜{dbSummary}";
        long connTotal = perDb.Where(x => x.ConnectMs > 0).Sum(x => x.ConnectMs);
        summary = Clip(summary + (degree > 1 ? $"｜并发 {degree}" : "")
            + (connTotal > 0 ? (degree > 1 ? $"｜建连合计 {connTotal}ms" : $"｜建连合计 {connTotal}ms（同实例多库已复用连接）")
                             : (degree > 1 ? $"｜建连并行（{perDb.Count} 个库）" : "｜同实例多库复用连接（未额外建连）")));

        if (!dryRun)
        {
            // 明细已经边跑边写（见 WriteDbRows）；这里只补“没跑到/连接失败”的库，不能再整表 delete，
            // 否则会把本次已记录的明细冲掉。
            foreach (var (db, _, res, err, cm) in perDb)
            {
                if (writtenDbs.Contains(db)) continue;
                if (err != "")
                {
                    InsertExecLog(cn, null, id, db, 0, "", "CONNECT", "error", 0, 0, cm, err, Now());
                    continue;
                }
                InsertExecLogMany(cn, id, db, res, cm, Now());
            }
            string newStatus = errCount > 0 && stopOnError ? "failed" : "executed";
            // and status='running'：看门狗已把它标失败、或管理员已重置时，不能被这次收尾覆盖回去
            AuditStore.Exec(cn,
                @"update scr_request set status=@st, exec_at=@ea, exec_by=@eb, exec_result=@er, exec_affected=@af, updated_at=@ua where id=@id and status='running'",
                ("@st", newStatus), ("@ea", Now()), ("@eb", s.User.Username), ("@er", summary), ("@af", affected), ("@ua", Now()), ("@id", id));
            // 正常跑完就把进度记录清掉；失败/超时保留，供界面显示"上次断在哪"
            if (newStatus == "executed")
                AuditStore.Exec(cn, "delete from scr_exec_progress where request_id=@id", ("@id", id));
            // 看门狗可能已经把它标成 failed（执行超时）—— 收尾要按库里的真实状态返回，
            // 否则界面会弹"执行成功"，而单据其实是失败的（KILL 之后 SLEEP 会返回 1，看起来像成功）
            var stRows = AuditStore.Query(cn, "select status from scr_request where id=@id", ("@id", id));
            string actualSt = stRows.Count > 0 ? AuditStore.S(stRows[0], "status") : "";
            bool watchdogClosed = actualSt == "failed" && newStatus == "executed";
            if (watchdogClosed) newStatus = "failed";
            AddAction(cn, id, watchdogClosed ? "execute_error" : (newStatus == "executed" ? "execute" : "execute_failed"), s, "",
                watchdogClosed ? (summary + "｜（本次执行已被看门狗按超时中止，见上一条系统流转）") : summary);
            Audit(cn, s.User.Username, "execute", AuditStore.S(r, "req_no"), $"环境 {env.Code}：{summary}");
            status = newStatus;
        }
        else
        {
            Audit(cn, s.User.Username, "dryRun", AuditStore.S(r, "req_no"), summary);
        }

        logCn?.Dispose();
        ExecAborts.TryRemove(id, out _);
        hbCn?.Dispose();
        return new
        {
            // ok 要跟最终状态走：看门狗按超时把单据标 failed 时，不能还回 ok=true（界面会弹执行成功）
            ok = dryRun ? errCount == 0 : (status == "executed" && errCount == 0),
            dryRun,
            status,
            summary,
            affected,
            dbNames = dbs,
            targets = perDb.Select(x => new { database = x.Db, connection = x.Conn, error = x.Error, connectMs = x.ConnectMs }),
            results = perDb.SelectMany(x => x.Results.Select(y => new
            {
                db = x.Db, seq = y.Seq, type = y.Type, status = y.Status, affected = y.Affected,
                durationMs = y.DurationMs, connectMs = x.ConnectMs, error = ExplainMySqlError(y.Error), preview = Preview(y.StatementText),
            })),
        };
    }

    static int EnvInt(string name, int def)
    {
        int v;
        return int.TryParse(Environment.GetEnvironmentVariable(name), out v) && v > 0 ? v : def;
    }

    /// <summary>连接类/超时错误：这条连接可能已经不可用，要从缓存里剔除。</summary>
    static bool IsConnLevelError(string e)
    {
        if (string.IsNullOrEmpty(e)) return false;
        var s = e.ToLowerInvariant();
        return s.Contains("timeout") || s.Contains("gone away") || s.Contains("connection")
               || s.Contains("broken") || s.Contains("fatal") || s.Contains("lost");
    }

    /// <summary>把 MySQL 原始报错翻译成"下一步该查什么"。只加提示，不改原文。</summary>
    static string ExplainMySqlError(string msg)
    {
        if (string.IsNullOrWhiteSpace(msg)) return msg;
        if (msg.IndexOf("Column count doesn't match", StringComparison.OrdinalIgnoreCase) >= 0)
            return msg + "｜提示：INSERT 的列数与值个数不一致。常见三种：①列名列表与 VALUES 个数不相等；②没写列名（insert into t values(...)）而目标库同名表列数不同——"
                     + "尤其脚本里 create table if not exists 时，表已存在就不会重建；③insert into A select * from B 两边列数不同。"
                     + "可在目标库执行 select count(*) from information_schema.columns where table_schema=database() and table_name='表名' 核对。";
        if (msg.IndexOf("Lock wait timeout", StringComparison.OrdinalIgnoreCase) >= 0
            || msg.IndexOf("Metadata lock", StringComparison.OrdinalIgnoreCase) >= 0)
            return msg + "｜提示：等锁超时。有别的会话（长事务/未提交的 DML/正在跑的同表 DDL）占着这张表，先在目标库查 information_schema.innodb_trx 再重试。";
        if (msg.IndexOf("Duplicate column", StringComparison.OrdinalIgnoreCase) >= 0)
            return msg + "｜提示：列已存在，说明该库这张表的结构与脚本预期不同（可能之前已经执行过一部分）。";
        return msg;
    }

    /// <summary>
    /// 执行看门狗：running 单据超过 timeout 秒没有任何进展 → KILL 服务端查询 + 标记失败。
    /// 光标记不改状态是没用的：服务端语句还在跑、锁还在，用户重试还是卡。
    /// </summary>
    void WatchExec(string id, int timeoutSec,
                   System.Collections.Concurrent.ConcurrentDictionary<int, string> connIds,
                   Func<(DbxStore.ConnectionInfo? Ci, string Pw, string Db)> target,
                   CancellationTokenSource abort)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSec + 180)
        {
            Thread.Sleep(5000);
            try
            {
                using var cn = Store.Open();
                var rows = AuditStore.Query(cn, "select status, updated_at, exec_at from scr_request where id=@id", ("@id", id));
                if (rows.Count == 0) return;
                if (AuditStore.S(rows[0], "status") != "running") return;      // 正常结束/被重置
                string at = AuditStore.S(rows[0], "updated_at");
                if (string.IsNullOrWhiteSpace(at)) at = AuditStore.S(rows[0], "exec_at");
                DateTime last;
                if (ExecJobs.TryGetValue(id, out var pgw)) last = pgw.LastProgressAt;   // 进程内：只认真正的进展
                else if (!DateTime.TryParse(at, out last)) last = DateTime.Now;
                if ((DateTime.Now - last).TotalSeconds < timeoutSec) continue;

                // 先打"已中止"标记，再 KILL：顺序反过来的话，KILL 让语句立刻返回、
                // 执行线程会抢在 Cancel() 之前把这条记成 ok（sleep 被 KILL 时返回 1）。
                try { abort.Cancel(); } catch { }
                // ① 再杀服务端查询：这一步不做的话，标记失败只是"界面不显示执行中"，服务端还在跑
                int killed = 0;
                var (ci, pw, db) = target();
                if (ci != null)
                {
                    using var cache = new DbConnCache(false);
                    foreach (var kv in connIds)
                    {
                        try
                        {
                            var kc = cache.Get(ci, pw, kv.Value, out _, out _);
                            using var cmd = kc.CreateCommand();
                            cmd.CommandText = "kill query " + kv.Key;
                            cmd.ExecuteNonQuery();
                            killed++;
                        }
                        catch (Exception ex) { Console.Error.WriteLine("[watchdog] kill " + kv.Key + " 失败: " + ex.Message.Split('\n')[0]); }
                    }
                }
                string span = timeoutSec >= 120 ? $"{timeoutSec / 60} 分钟" : $"{timeoutSec} 秒";
                string note = $"执行超时：超过 {span}没有任何进展（最后活动 {at}），已自动中止"
                            + (killed > 0 ? $"并杀掉 {killed} 个服务端查询" : "（未能连上目标库 KILL，请让 DBA 检查该连接）")
                            + "。已执行成功的语句不会回滚，核对后可在详情页「重试执行」。";
                string now = Now();
                AuditStore.Exec(cn, "update scr_request set status='failed', exec_result=@er, updated_at=@ua where id=@id and status='running'",
                    ("@er", Clip(note)), ("@ua", now), ("@id", id));
                AuditStore.Exec(cn,
                    @"insert into scr_action (id, request_id, action, actor, role, comment, at, host, sql_hash)
                      values (@id, @rid, 'execute_error', 'system', 'system', @cm, @at, '', '')",
                    ("@id", AuditStore.NewId("a")), ("@rid", id), ("@cm", Clip(note)), ("@at", now));
                Console.Error.WriteLine($"[watchdog] {id} 超时 {timeoutSec}s → failed（killed={killed}）");
                return;
            }
            catch (Exception ex) { Console.Error.WriteLine("[watchdog] " + ex.Message.Split('\n')[0]); }
        }
    }

    /// <summary>
    /// 把卡在「执行中」的单据放回可重试状态。侧车被关掉 / DBX 重启 / 机器断电会让 status 永远停在
    /// running —— 执行人看到"执行中"、链路后序环境一直被挡着，谁都推不动。启动时扫一遍自动自愈，
    /// 管理员也可以在详情页手动重置（minutes=0 表示不看时间，立刻重置）。
    /// </summary>
    public int HealStuckRunning(int minutes = 30)
    {
        int n = 0;
        try
        {
            using var cn = Store.Open();
            var rows = AuditStore.Query(cn, "select id, req_no, exec_at, updated_at from scr_request where status='running'");
            foreach (var r in rows)
            {
                string id = AuditStore.S(r, "id");
                string at = AuditStore.S(r, "exec_at");
                if (string.IsNullOrWhiteSpace(at)) at = AuditStore.S(r, "updated_at");
                DateTime t;
                if (DateTime.TryParse(at, out t) && (DateTime.Now - t).TotalMinutes < minutes) continue;
                string now = Now();
                string note = $"上次执行中断（自 {at} 起无进展" + (minutes > 0 ? $"，超过 {minutes} 分钟）" : "）")
                            + "，已标记执行失败；核对已执行的语句后可重试";
                AuditStore.Exec(cn, "update scr_request set status='failed', exec_result=@er, updated_at=@ua where id=@id and status='running'",
                    ("@er", Clip(note)), ("@ua", now), ("@id", id));
                AuditStore.Exec(cn,
                    @"insert into scr_action (id, request_id, action, actor, role, comment, at, host, sql_hash)
                      values (@id, @rid, 'execute_error', 'system', 'system', @cm, @at, '', '')",
                    ("@id", AuditStore.NewId("a")), ("@rid", id), ("@cm", Clip(note)), ("@at", now));
                n++;
            }
            if (n > 0) Console.Error.WriteLine($"[heal] reset {n} stuck running request(s)");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[heal] failed: " + ex.Message.Split('\n')[0]);
        }
        return n;
    }

    /// <summary>管理员手动重置卡住的执行（详情页按钮）。</summary>
    public object ResetStuck(Session s)
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("只有管理员可以重置卡住的执行");
        int n = HealStuckRunning(0);
        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "resetStuck", "", $"重置卡在执行中的单据 {n} 张");
        }
        catch (Exception ex) { Console.Error.WriteLine("[resetStuck] " + ex.Message.Split('\n')[0]); }
        return new { reset = n };
    }

    /// <summary>
    /// 一次把多个库的配置查回来（逐库查 = 每库一次审核库往返；16 个库就是 16 次，窄链路上每次 ~40ms+）。
    /// 用 in(...) 让服务端匹配，语义与逐库查一致（含 MySQL 默认的库名不区分大小写）。
    /// </summary>
    Dictionary<string, EnvDbDto> EnvDbsByNames(System.Data.Common.DbConnection cn, EnvDto env, IEnumerable<string> dbs)
    {
        var map = new Dictionary<string, EnvDbDto>(StringComparer.OrdinalIgnoreCase);
        var names = dbs.Where(x => !string.IsNullOrWhiteSpace(x))
                       .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) return map;
        var ps = names.Select((x, i) => ("@d" + i, (object?)x)).ToArray();
        var rows = AuditStore.Query(cn,
            "select * from scr_env_db where env_id=@e and db_name in (" +
            string.Join(",", names.Select((_, i) => "@d" + i)) + ")",
            ps.Concat(new[] { ("@e", (object?)env.Id) }).ToArray());
        foreach (var r in rows)
        {
            var d = MapEnvDb(r);
            // 与改造前逐库查的语义对齐：同一个库名有多行脏数据时取**先返回的那行**（旧写法 rows[0]）
            if (!string.IsNullOrWhiteSpace(d.DbName) && !map.ContainsKey(d.DbName)) map[d.DbName] = d;
        }
        return map;
    }

    /// <summary>
    /// 脚本里是否有会改变「会话状态」的语句（set / use / begin / 事务 / 锁 / 临时表 / 预编译）。
    /// 有 → 不能跨库复用同一条连接，否则第 1 个库设的会话状态会被带到后面所有库；此时退回「每库一条新连接」，
    /// 语义与改造前完全一致。没有这类语句时复用是安全的（只剩库名不同，靠 use 切换）。
    /// </summary>
    static bool SessionStateRisk(SqlAnalysis a)
    {
        foreach (var s in a.Statements)
        {
            string t = s.Text.TrimStart().ToLowerInvariant();
            if (s.Kind == "tcl") return true;   // set / use / begin / start / commit / rollback / savepoint
            if (t.StartsWith("lock ") || t.StartsWith("unlock ") || t.StartsWith("prepare ") ||
                t.StartsWith("execute ") || t.StartsWith("deallocate ") || t.StartsWith("call ") ||
                t.StartsWith("do ") || t.Contains("temporary table")) return true;
        }
        return false;
    }

    /// <summary>
    /// 审核库里 exec_result / scr_action.comment / scr_audit.detail 都是 varchar(1000)：
    /// 严格模式（生产审核库 sql_mode 含 STRICT_TRANS_TABLES）下超长会报 1406，
    /// 那时 DDL 已经全部跑完、状态却写不进去（单据卡在 running）。所有写这些列的字符串都要先裁。
    /// </summary>
    static string Clip(string s, int max = 1000)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    /// <summary>
    /// 目标库连接缓存：同一实例（host:port:user+口令）上的多个库复用一条连接（库用 use 切），
    /// 省掉每库一次 TCP+认证握手（实测 0.6-1.7s/次）。口令只以哈希参与 key，不留明文。
    /// </summary>
    /// <summary>
    /// 多库并发跑：库与库之间并行（默认 4，上限 16），库内语句仍严格串行（由 Executor 保证）；
    /// 结果按传入的库顺序返回，日志与汇总顺序稳定。stopOnError=true 时一旦有库失败就不再开新库
    /// （已在跑的让它跑完，避免留下说不清状态）。
    /// </summary>
    static List<T> RunPerDb<T>(IReadOnlyList<string> dbs, int parallel, bool stopOnError,
                              Func<string, T> work, Func<T, bool> isFailure)
    {
        var results = new List<T>();
        if (dbs.Count == 0) return results;
        int degree = Math.Max(1, Math.Min(16, parallel <= 0 ? 1 : parallel));
        if (degree == 1 || dbs.Count == 1)
        {
            foreach (var d in dbs)
            {
                T r = work(d);
                results.Add(r);
                if (stopOnError && isFailure(r)) break;
            }
            return results;
        }
        var slots = new T[dbs.Count];
        var done = new bool[dbs.Count];
        int failed = 0;
        using var gate = new SemaphoreSlim(degree, degree);
        var tasks = new Task[dbs.Count];
        for (int i = 0; i < dbs.Count; i++)
        {
            int idx = i;
            tasks[idx] = Task.Run(() =>
            {
                gate.Wait();
                try
                {
                    if (stopOnError && Volatile.Read(ref failed) > 0) return;
                    T r = work(dbs[idx]);
                    slots[idx] = r; done[idx] = true;
                    if (isFailure(r)) Interlocked.Increment(ref failed);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    Console.Error.WriteLine("[parallel] " + dbs[idx] + " failed: " + ex.Message.Split('\n')[0]);
                }
                finally { gate.Release(); }
            });
        }
        try { Task.WaitAll(tasks); }
        catch (AggregateException ex) { Console.Error.WriteLine("[parallel] " + ex.Message.Split('\n')[0]); }
        for (int i = 0; i < dbs.Count; i++) if (done[i]) results.Add(slots[i]);
        return results;
    }

    sealed class DbConnCache : IDisposable
    {
        readonly Dictionary<string, MySqlConnection> _cache = new(StringComparer.Ordinal);
        readonly object _lock = new();
        public readonly bool Enabled;
        public DbConnCache(bool enabled) => Enabled = enabled;

        public MySqlConnection Get(DbxStore.ConnectionInfo ci, string pw, string db, out long connectMs, out string key)
        {
            connectMs = -1;
            key = Enabled ? Key(ci, pw) : null;
            if (key != null)
            {
                lock (_lock)
                {
                    if (_cache.TryGetValue(key, out var cached) && cached.State == System.Data.ConnectionState.Open)
                        return cached;                       // 复用：connectMs = -1（界面上显示“复用”）
                }
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var fresh = DbxStore.Open(ci, pw, db);
            sw.Stop();
            connectMs = sw.ElapsedMilliseconds;
            if (key != null) { lock (_lock) _cache[key] = fresh; }
            return fresh;
        }

        /// <summary>连接坏了（网络/被 kill）时剔除，后续库重新建连。</summary>
        public void Evict(string? key)
        {
            if (string.IsNullOrEmpty(key)) return;
            MySqlConnection? bad = null;
            lock (_lock) { if (_cache.Remove(key!, out var b)) bad = b; }
            if (bad != null) { try { bad.Dispose(); } catch { } }
        }

        static string Key(DbxStore.ConnectionInfo ci, string pw)
        {
            string fp = "";
            try
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                fp = Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(pw ?? "")))[..12];
            }
            catch { fp = (pw ?? "").Length.ToString(); }
            return $"{ci.Host}|{(ci.Port <= 0 ? 3306 : ci.Port)}|{ci.Username}|{fp}";
        }

        public void Dispose()
        {
            List<MySqlConnection> all;
            lock (_lock) { all = _cache.Values.ToList(); _cache.Clear(); }
            foreach (var c in all) { try { c.Dispose(); } catch { } }
        }
    }

    /// <summary>执行目标身份 + 可选口令（口令存了就直接用，不依赖本机连接；没存则按本机解析）。</summary>
    (string host, int port, string user, string hint, string pwd) EnvTarget(EnvDto env, EnvDbDto? db)
    {
        string host = !string.IsNullOrWhiteSpace(db?.Host) ? db!.Host : env.ConnHost;
        int port = db != null && db.Port > 0 ? db.Port : (env.ConnPort > 0 ? env.ConnPort : 3306);
        string user = !string.IsNullOrWhiteSpace(db?.User) ? db!.User : env.ConnUser;
        string hint = !string.IsNullOrWhiteSpace(db?.ConnName) ? db!.ConnName : env.ConnName;
        string enc = !string.IsNullOrWhiteSpace(db?.PwdEnc) ? db!.PwdEnc : env.ConnPwdEnc;
        string pwd = string.IsNullOrWhiteSpace(enc) ? "" : Secrets.UnprotectShared(enc);
        if (pwd.Length == 0 && !string.IsNullOrWhiteSpace(enc)) pwd = Secrets.Unprotect(enc);   // 兼容旧版用 DPAPI 存的环境口令
        return (host, port, user, hint, pwd);
    }

    /// <summary>当前用户对这张单子（当前脚本版本）的检核状态：界面用它决定“批准”是否可点。</summary>
    object MyCheckState(System.Data.Common.DbConnection cn, string curHash, string requestId, Session s)
    {
        bool syntax = false, dry = false, byOther = false, hashMismatch = false;
        string syntaxMsg = "", dryMsg = "", lastAt = "", lastBy = "";
        try
        {
            // 检核是“对脚本”的：同一份 hash 的检核，谁做的都算数（现场最常见的就是
            // “检核的是同事或管理员，审批的是我”）。这里把“谁做的、最后什么时候做的”一并回给界面。
            var rows = AuditStore.Query(cn,
                "select comment, at, actor, sql_hash from scr_action where request_id=@id and action='check' order by at desc",
                ("@id", requestId));
            foreach (var row in rows)
            {
                string h = AuditStore.S(row, "sql_hash");
                if (!string.Equals(h, curHash ?? "", StringComparison.Ordinal))
                {
                    hashMismatch = true;
                    if (lastAt.Length == 0) { lastAt = AuditStore.S(row, "at"); lastBy = AuditStore.S(row, "actor"); }
                    continue;
                }
                string cm = AuditStore.S(row, "comment");
                if (cm.Contains("检查语法") && !syntax) { syntax = true; syntaxMsg = cm; }
                if (cm.Contains("预执行") && !dry) { dry = true; dryMsg = cm; }
                if (!string.Equals(AuditStore.S(row, "actor"), s.User.Username, StringComparison.OrdinalIgnoreCase)) byOther = true;
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[checkstate] " + ex.Message.Split('\n')[0]); }
        bool syntaxErr = System.Text.RegularExpressions.Regex.IsMatch(syntaxMsg, @"语法错误\s*(?!0\s*个)\d+");
        return new
        {
            syntax, dryRun = dry, syntaxMsg, dryMsg, syntaxError = syntaxErr,
            required = !HasRole(s, Roles.Admin),
            byOther, hashMismatch, lastCheckAt = lastAt, lastCheckBy = lastBy,
        };
    }

    /// <summary>首页流程图要用的三个计数（都走索引，3 条 count 很便宜）。</summary>
    public object Counts(Session s)
    {
        using var cn = Store.Open();
        var approvePs = new List<(string, object?)> { ("@me", s.User.Username) };
        var executePs = new List<(string, object?)>();
        int todoApprove = Conv(AuditStore.Scalar(cn, "select count(*) from scr_request where status='pending' and applicant<>@me" + TodoRuleFilter(cn, s, "todo_approve", approvePs), approvePs.ToArray()));
        int todoExecute = Conv(AuditStore.Scalar(cn, "select count(*) from scr_request where status='approved'" + TodoRuleFilter(cn, s, "todo_execute", executePs), executePs.ToArray()));
        int mine = Conv(AuditStore.Scalar(cn, "select count(*) from scr_request where applicant=@me", ("@me", s.User.Username)));
        int all = Conv(AuditStore.Scalar(cn, "select count(*) from scr_request"));
        // 执行异常页 = 执行中 + 执行失败（执行人员/管理员最关心的一屏）
        int execIssues = Conv(AuditStore.Scalar(cn, "select count(*) from scr_request where status in ('running','failed')"));
        return new { todoApprove, todoExecute, mine, all, execIssues };
    }

    static int Conv(object? o) => o == null ? 0 : Convert.ToInt32(o);

    /// <summary>
    /// 该环境某个模块绑定的流程（模块级；同一个环境下的同一模块含各分片共用一个）。
    /// 空 = 该模块没绑，走环境的流程。
    /// </summary>
    /// <summary>模块串拆分：兼容 "dept,card" / "dept、card" / "dept；card" 等写法（界面历史上用「、」拼过）。</summary>
    static List<string> SplitModules(string? modules)
        => (modules ?? "").Split(new[] { ',', ';', '，', '、', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    static string ModuleFlowId(System.Data.Common.DbConnection cn, string envId, string moduleCode)
    {
        if (string.IsNullOrWhiteSpace(envId)) return "";
        var mods = SplitModules(moduleCode);
        if (mods.Count > 0)
        {
            // 多模块（跨模块选库）：所有模块库绑定的流程必须一致，否则返回空、交给 CaptureFlow 报不一致
            var found = new List<string>();
            foreach (var m in mods)
            {
                var rows = AuditStore.Query(cn, "select flow_id from scr_env_db where env_id=@e and module_code=@m and flow_id<>'' limit 1",
                    ("@e", envId), ("@m", m));
                if (rows.Count > 0) found.Add(AuditStore.S(rows[0], "flow_id"));
            }
            if (found.Distinct().Count() == 1) return found[0];
            return "";
        }
        // 没给模块：看这次涉及到的库各自绑了什么（多个库绑了不同流程属于配置不合法，取第一个并留给调用方校验）
        return "";
    }

    /// <summary>申请用的流程：**库（模块）绑了就用库的，没绑才用环境的**。</summary>
    static FlowDto? EffectiveFlow(System.Data.Common.DbConnection cn, List<FlowDto> flows, EnvDto env, string moduleCode, List<string>? dbNames = null)
    {
        string fid = ModuleFlowId(cn, env.Id, moduleCode);
        if (string.IsNullOrWhiteSpace(fid) && (dbNames != null && dbNames.Count > 0))
        {
            // 单库申请没带模块时，按选中的库反查模块，再用模块的流程
            var names = dbNames.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (names.Count > 0)
            {
                var ps = names.Select((x, i) => ("@d" + i, (object?)x)).ToArray();
                var rows = AuditStore.Query(cn, "select module_code, flow_id from scr_env_db where env_id=@e and db_name in (" +
                            string.Join(",", names.Select((_, i) => "@d" + i)) + ")", ps.Concat(new[] { ("@e", (object?)env.Id) }).ToArray());
                foreach (var r in rows) if (!string.IsNullOrWhiteSpace(AuditStore.S(r, "flow_id"))) { fid = AuditStore.S(r, "flow_id"); break; }
            }
        }
        if (!string.IsNullOrWhiteSpace(fid))
        {
            var f = FindFlow(flows, fid);
            if (f != null) return f;
        }
        return FindFlow(flows, env.FlowId);
    }

    /// <summary>解析成本机可用的连接：① 环境/库里存了口令 → 直接用；② 否则按本机 DBX 连接解析。</summary>
    (DbxStore.ConnectionInfo info, string password, string how) ResolveTarget(EnvDto env, EnvDbDto? db)
    {
        var (host, port, user, hint, pwd) = EnvTarget(env, db);
        if (!string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrEmpty(pwd))
            return Store.Dbx.Direct(host, port, user, pwd);
        if (string.IsNullOrWhiteSpace(host))
        {
            string what = db == null ? $"环境 {env.Code}" : $"环境 {env.Code} 下的库 {db.DbName}（模块 {db.ModuleCode}）";
            throw new InvalidOperationException(
                $"{what} 没有执行目标：请管理员到「环境管理 → 库信息」里给这个模块库填 数据库地址 + 端口 + 账号（一个环境可以有多个数据源，各模块库单独配），" +
                "或在「环境管理 → 环境信息」里配一套环境默认目标让库继承。");
        }
        return Store.Dbx.Resolve(host, port, user, hint, Store.Cfg.ConnAliases);
    }

    /// <summary>
    /// 供界面用的「本机连接映射」视图：以**环境下的模块库**为单位（一个环境可能有多个数据源/模块，
    /// 每个模块自己的库要能单独指定本机连接），另外附一行环境默认目标（若环境上配了）。
    /// </summary>
    public object LocalConnMap(Session s)
    {
        using var cn = Store.Open();
        var rows = new List<object>();
        var localConns = Store.Dbx.Connections();
        foreach (var env in AuditStore.Query(cn, "select * from scr_env order by sort_no, code").Select(MapEnv))
        {
            var dbs = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e order by module_code, shard, db_name", ("@e", env.Id))
                .Select(MapEnvDb).ToList();

            object MakeRow(string scope, string moduleCode, string moduleName, string dbName, int shard,
                           string host, int port, string user, string hint, bool pwd)
            {
                string key = $"{host}:{port}" + (string.IsNullOrWhiteSpace(user) ? "" : ":" + user);
                string mapped = Store.Cfg.ConnAliases.TryGetValue(key, out var m1) ? m1
                                : (Store.Cfg.ConnAliases.TryGetValue($"{host}:{port}", out var m2) ? m2 : "");
                string how = "", resolved = "", err = "";
                if (string.IsNullOrWhiteSpace(host))
                {
                    err = "该模块库还没配执行目标（地址/账号）";
                }
                else if (pwd)
                {
                    resolved = "(环境/库里保存的口令)"; how = "已存口令，任何机器都能直接执行，不依赖本机连接";
                }
                else
                {
                    try
                    {
                        var r = Store.Dbx.Resolve(host, port, user, hint, Store.Cfg.ConnAliases);
                        resolved = string.IsNullOrWhiteSpace(r.info.Name) ? r.info.Id : r.info.Name;
                        how = r.how;
                    }
                    catch (Exception ex) { err = ex.Message; }
                }
                return new
                {
                    envCode = env.Code, envName = env.Name, level = env.Level, flowName = env.FlowName,
                    scope, moduleCode, moduleName, dbName, shard, host, port, user, key,
                    alias = mapped, resolvedConnection = resolved, how, ok = err == "", error = err, storedPwd = pwd,
                    ownTarget = !string.IsNullOrWhiteSpace(host) && !string.Equals(host, env.ConnHost, StringComparison.OrdinalIgnoreCase),
                };
            }

            // ① 先列这个环境下面的**所有模块库**（不管有没有单独配目标，一个库一行，单独关联）
            foreach (var d in dbs)
            {
                bool own = !string.IsNullOrWhiteSpace(d.Host) || d.Port > 0 || !string.IsNullOrWhiteSpace(d.User);
                string host = !string.IsNullOrWhiteSpace(d.Host) ? d.Host : env.ConnHost;
                int port = d.Port > 0 ? d.Port : (env.ConnPort <= 0 ? 3306 : env.ConnPort);
                string user = !string.IsNullOrWhiteSpace(d.User) ? d.User : env.ConnUser;
                string hint = own ? d.ConnName : env.ConnName;
                bool pwd = !string.IsNullOrEmpty(d.PwdEnc) || !string.IsNullOrEmpty(env.ConnPwdEnc);
                rows.Add(MakeRow(own ? "库单独指定" : "继承环境", d.ModuleCode, d.ModuleName, d.DbName, d.Shard,
                    host, port, user, hint, pwd));
            }
            // ② 环境默认目标（只在该环境确实配了的时候出现；它是上面"继承环境"那句的来源）
            if (!string.IsNullOrWhiteSpace(env.ConnHost) || !string.IsNullOrWhiteSpace(env.ConnUser))
                rows.Add(MakeRow("环境默认", "", "", "", 0, env.ConnHost,
                    env.ConnPort <= 0 ? 3306 : env.ConnPort, env.ConnUser, env.ConnName,
                    !string.IsNullOrEmpty(env.ConnPwdEnc)));
        }
        return new
        {
            targets = rows,
            localConnections = localConns.Select(c => new { c.Name, c.Host, c.Port, c.Username, c.DbType }).ToList(),
        };
    }

    /// <summary>设置/清除本机映射：目标身份 → 本机 DBX 连接名（只写本机 config.json）。</summary>
    public object SetLocalAlias(Session s, string key, string connName)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("缺少目标标识（host:port[:user]）");
        if (string.IsNullOrWhiteSpace(connName)) Store.Cfg.ConnAliases.Remove(key);
        else Store.Cfg.ConnAliases[key] = connName.Trim();
        Store.Save();
        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "localAlias", key, string.IsNullOrWhiteSpace(connName) ? "清除本机映射" : "→ " + connName);
        }
        catch (Exception ex) { Console.Error.WriteLine("[localAlias] audit failed: " + ex.Message.Split('\n')[0]); }
        return new { ok = true, aliases = Store.Cfg.ConnAliases };
    }

    static string Preview(string s)
    {
        string flat = string.Join(" ", s.Split('\n', '\r', '\t').Select(x => x.Trim()).Where(x => x.Length > 0));
        return flat.Length > 200 ? flat.Substring(0, 200) + " …" : flat;
    }

    /* ================= 工具：GLS 法人/分片查询 ================= */

    /// <summary>按客户号在某个环境的 gls 库里查 tp_gls_mapping_info，返回原始行 + 命中的目标库。</summary>
    public object GlsQuery(Session s, string envId, string value)
    {
        if (string.IsNullOrWhiteSpace(envId)) throw new InvalidOperationException("请先选择环境");
        value = (value ?? "").Trim();
        if (value.Length == 0) throw new InvalidOperationException("请输入客户号（route_elements_value）");
        using var cn = Store.Open();
        var env = LoadEnv(cn, envId);
        var dbs = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", env.Id))
            .ToList().Select(MapEnvDb).ToList();
        var gls = dbs.FirstOrDefault(d => (d.DbName ?? "").IndexOf("gls", StringComparison.OrdinalIgnoreCase) >= 0)
               ?? dbs.FirstOrDefault(d => (d.ModuleCode ?? "").IndexOf("gls", StringComparison.OrdinalIgnoreCase) >= 0);
        if (gls == null)
            return new
            {
                ok = false,
                error = $"环境「{env.Code}」里没有配置 gls 库（库名或模块名里带 gls 的库）",
                candidates = dbs.Select(d => new { db = d.DbName, module = d.ModuleCode }).ToList(),
            };
        var (ci, pw, how) = ResolveTarget(env, gls);
        var rows = new List<Dictionary<string, object?>>();
        long connectMs = 0; string? connKey = null;
        using var cache = new DbConnCache(false);
        var target = cache.Get(ci, pw, gls.DbName, out connectMs, out connKey);
        try
        {
            using var cmd = target.CreateCommand();
            cmd.CommandText = "select * from tp_gls_mapping_info where route_elements_value = @v "
                            + "order by data_group_id, route_elements_type limit 100";
            cmd.Parameters.AddWithValue("@v", value);
            cmd.CommandTimeout = 60;
            using var rd2 = cmd.ExecuteReader();
            while (rd2.Read())
            {
                var o = new Dictionary<string, object?>();
                for (int i = 0; i < rd2.FieldCount; i++)
                    o[rd2.GetName(i)] = rd2.IsDBNull(i) ? null : (rd2.GetValue(i)?.ToString() ?? "");
                rows.Add(o);
            }
        }
        catch (Exception ex)
        {
            return new { ok = false, error = "查询失败：" + ex.Message.Split('\n')[0],
                         target = new { db = gls.DbName, module = gls.ModuleCode, host = ci.Host, port = ci.Port } };
        }
        Audit(cn, s.User.Username, "glsQuery", env.Code + "/" + gls.DbName, value + " → " + rows.Count + " 行");
        return new
        {
            ok = true,
            value,
            columns = rows.Count > 0 ? rows[0].Keys.ToList() : new List<string>(),
            rows,
            target = new { db = gls.DbName, module = gls.ModuleCode, host = ci.Host, port = ci.Port, how, connectMs },
        };
    }

    /* ================= 工具：账户信息查询（遍历该环境所有 dept 库） ================= */

    static List<Dictionary<string, object?>> ReadRows(System.Data.Common.DbConnection cn, string sql,
                                                     params (string Name, object? Value)[] ps)
    {
        var list = new List<Dictionary<string, object?>>();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) { var p = cmd.CreateParameter(); p.ParameterName = n; p.Value = v ?? DBNull.Value; cmd.Parameters.Add(p); }
        cmd.CommandTimeout = 60;
        using var rd2 = cmd.ExecuteReader();
        while (rd2.Read())
        {
            var o = new Dictionary<string, object?>();
            for (int i = 0; i < rd2.FieldCount; i++)
                o[rd2.GetName(i)] = rd2.IsDBNull(i) ? null : (rd2.GetValue(i)?.ToString() ?? "");
            list.Add(o);
        }
        return list;
    }

    /// <summary>按环境查账户信息：把该环境下**所有 dept 库**都查一遍（分片/多库都覆盖），
    /// 返回每个库的命中行与错误，不因某个库连不上而整体失败。</summary>
    public object AccountQuery(Session s, string envId, string keyword)
    {
        if (string.IsNullOrWhiteSpace(envId)) throw new InvalidOperationException("请先选择环境");
        keyword = (keyword ?? "").Trim();
        if (keyword.Length == 0) throw new InvalidOperationException("请输入客户号或账号");
        using var cn = Store.Open();
        var env = LoadEnv(cn, envId);
        var dbs = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", env.Id))
            .ToList().Select(MapEnvDb)
            .Where(d => (d.ModuleCode ?? "").IndexOf("dept", StringComparison.OrdinalIgnoreCase) >= 0
                     || (d.DbName ?? "").IndexOf("dept", StringComparison.OrdinalIgnoreCase) >= 0)
            .ToList();
        if (dbs.Count == 0)
            return new { ok = false, error = $"环境「{env.Code}」里没有 dept 模块的库（模块名或库名里带 dept）" };
        var bag = new System.Collections.Concurrent.ConcurrentBag<object>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Parallel.ForEach(dbs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, edb =>
        {
            var one = new Dictionary<string, object?>();
            try
            {
                var (ci, pw, how) = ResolveTarget(env, edb);
                using var cache = new DbConnCache(false);
                var target = cache.Get(ci, pw, edb.DbName, out _, out _);
                // 只查这张表真实存在的列（各环境 DDL 可能不同）
                var cols = AuditStore.ColumnsOf(target, "kdpa_acct_info", Store.Cfg.Provider == "mysql", edb.DbName);
                var whereCols = new[] { "cust_num", "cust_acct_num", "lblty_acct_num" }
                    .Where(c => cols.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                var rows = new List<Dictionary<string, object?>>();
                if (cols.Count > 0 && whereCols.Count > 0)
                {
                    string where = string.Join(" or ", whereCols.Select(c => "`" + c + "`=@v"));
                    rows = ReadRows(target, "select * from kdpa_acct_info where " + where + " limit 50", ("@v", keyword));
                }
                bag.Add(new
                {
                    db = edb.DbName, module = edb.ModuleCode, shard = edb.Shard,
                    host = ci.Host, port = ci.Port, how,
                    count = rows.Count, columns = rows.Count > 0 ? rows[0].Keys.ToList() : new List<string>(), rows,
                    error = cols.Count == 0 ? "该库没有 kdpa_acct_info 表" : "",
                });
            }
            catch (Exception ex)
            {
                bag.Add(new { db = edb.DbName, module = edb.ModuleCode, shard = edb.Shard, host = "", port = 0, how = "",
                              count = 0, columns = new List<string>(), rows = new List<Dictionary<string, object?>>(),
                              error = ex.Message.Split('\n')[0] });
            }
        });
        var list = bag.ToList();
        int hit = list.Count(x => (int)(x.GetType().GetProperty("count")?.GetValue(x) ?? 0) > 0);
        Audit(cn, s.User.Username, "accountQuery", env.Code, keyword + $" → {hit}/{list.Count} 个库命中");
        return new { ok = true, keyword, envCode = env.Code, dbCount = list.Count, hitDbs = hit,
                     elapsedMs = sw.ElapsedMilliseconds, results = list };
    }

    /* ================= 工具：账户全景查询（原「账户全景查询」插件，backend-src/panorama） ================= */

    /// <summary>该环境的库算不算 dept 库（模块名或库名里带 dept）。</summary>
    static bool IsDeptDb(EnvDbDto d)
        => (d.ModuleCode ?? "").IndexOf("dept", StringComparison.OrdinalIgnoreCase) >= 0
        || (d.DbName ?? "").IndexOf("dept", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>环境模式下某个「地址+账号」目标的查询结果块（字段名与原插件一致，前端直接复用渲染）。</summary>
    sealed class PanoBlockOut
    {
        public string Id = "", Label = "", Host = "", User = "", How = "", Error = "";
        public int Port;
        public List<string> Dbs = new();
        public bool Ok;
        public object? Result;
    }

    /// <summary>
    /// 账户全景查询：把该环境下所有 dept 库（没有 dept 库则退回该环境全部库）按「地址+端口+账号」分组，
    /// 每组用 ResolveTarget 解析出 host/port/user/password 交给全景引擎各查一遍。
    /// 返回结构与原插件 query/panorama 完全一致：ok / env / blocks / elapsedMs，
    /// block 里是 id/label/host/port/user/how/dbs/ok/result/error，result 内是 resolved/accounts/corp/groups/totals/timings。
    /// 某个目标失败不影响其他目标（失败原因放在该块的 error 里）。
    /// </summary>
    public object PanoramaQuery(Session s, string envId, string key, string keyType, List<string> layers,
                                bool corp, int maxRows, bool includeEmpty)
    {
        if (string.IsNullOrWhiteSpace(envId)) throw new InvalidOperationException("请先选择环境");
        key = (key ?? "").Trim();
        if (key.Length == 0) throw new InvalidOperationException("请输入客户号或账号");
        keyType = string.IsNullOrWhiteSpace(keyType) ? "auto" : keyType.Trim();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        EnvDto env;
        List<EnvDbDto> allDbs;
        using (var cn0 = Store.Open())
        {
            env = LoadEnv(cn0, envId);
            allDbs = AuditStore.Query(cn0, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", env.Id))
                .ToList().Select(MapEnvDb).Where(d => !string.IsNullOrWhiteSpace(d.DbName)).ToList();
        }
        if (allDbs.Count == 0)
            throw new InvalidOperationException($"环境「{env.Code}」下没有启用中的库：请到「环境管理 → 库信息」配置");

        var dept = allDbs.Where(IsDeptDb).ToList();
        var useDbs = dept.Count > 0 ? dept : allDbs;       // 一个 dept 库都没有 → 退回该环境全部库

        // 分组键 = 地址|端口|账号|是否自带口令（与原插件一致：口令密文每次加密都不同，不能进分组键）
        var groups = useDbs
            .GroupBy(d =>
            {
                var (h, p, u, _, _) = EnvTarget(env, d);
                string enc = !string.IsNullOrWhiteSpace(d.PwdEnc) ? d.PwdEnc : env.ConnPwdEnc;
                return $"{h}|{p}|{u}|{(enc.Length > 0 ? "pwd" : "none")}";
            })
            .Select(g => g.ToList())
            .OrderBy(g => g.First().Shard)
            .ThenBy(g => g.First().ModuleCode)
            .ThenBy(g => g.First().DbName)
            .ToList();

        var blocks = new List<PanoBlockOut>();
        foreach (var g in groups)
        {
            var first = g[0];
            var dbs = g.Select(x => x.DbName).Distinct().ToList();
            var (host, port, user, _, _) = EnvTarget(env, first);
            var b = new PanoBlockOut
            {
                Id = $"{env.Code}|{host}:{port}|{string.Join(",", dbs)}",
                Label = $"{host}:{port} · {string.Join("、", dbs)}",
                Host = host, Port = port, User = user, Dbs = dbs,
            };
            try
            {
                var (ci, pw, how) = ResolveTarget(env, first);
                b.How = how;
                var t = new Panorama.PanoTarget
                {
                    Host = ci.Host, Port = ci.Port, User = ci.Username, Password = pw,
                    How = how, Label = b.Label, Dbs = dbs,
                };
                b.Result = Panorama.PanoramaRunner.Once(t, key, keyType, layers ?? new List<string>(),
                                                        corp, maxRows, includeEmpty, false);
                b.Ok = true;
            }
            catch (Exception ex)
            {
                b.Ok = false;
                b.Error = ex.Message.Split('\n')[0].Trim();
                Console.Error.WriteLine($"[panorama] {env.Code} {b.Label} 查询失败：{ex.Message.Split('\n')[0]}");
            }
            blocks.Add(b);
        }

        string modules = string.Join("、", allDbs.GroupBy(d => d.ModuleCode)
            .Where(x => x.Key.Length > 0).Select(x => $"{x.Key}({x.Count()})"));
        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "panorama", env.Code,
                key + $" → {blocks.Count(x => x.Ok)}/{blocks.Count} 个目标查询完成");
        }
        catch (Exception ex) { Console.Error.WriteLine("[panorama] audit failed: " + ex.Message.Split('\n')[0]); }

        sw.Stop();
        return new
        {
            ok = blocks.Any(x => x.Ok),
            env = new { code = env.Code, name = env.Name, level = env.Level, modules },
            blocks,
            elapsedMs = sw.ElapsedMilliseconds,
        };
    }

    /// <summary>全景结果里点「查看明细」：按表名回到同一个目标再拉一次明细（等价原插件的 query/table）。</summary>
    public object PanoramaTable(Session s, string envId, string key, string keyType, string table,
                                List<string> dbNames, int limit)
    {
        if (string.IsNullOrWhiteSpace(envId)) throw new InvalidOperationException("请先选择环境");
        table = (table ?? "").Trim();
        if (table.Length == 0) throw new InvalidOperationException("缺少 table 参数");
        key = (key ?? "").Trim();
        if (key.Length == 0) throw new InvalidOperationException("缺少客户号/账号（明细必须按客户号或账号展开）");
        keyType = string.IsNullOrWhiteSpace(keyType) ? "auto" : keyType.Trim();
        if (limit <= 0) limit = 50;

        EnvDto env;
        List<EnvDbDto> allDbs;
        using (var cn0 = Store.Open())
        {
            env = LoadEnv(cn0, envId);
            allDbs = AuditStore.Query(cn0, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", env.Id))
                .ToList().Select(MapEnvDb).Where(d => !string.IsNullOrWhiteSpace(d.DbName)).ToList();
        }
        var want = new HashSet<string>(dbNames ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var pick = allDbs.Where(d => want.Contains(d.DbName)).ToList();
        if (pick.Count == 0)
        {
            var dept = allDbs.Where(IsDeptDb).ToList();
            pick = dept.Count > 0 ? dept : allDbs;
        }
        if (pick.Count == 0) throw new InvalidOperationException($"环境「{env.Code}」下没有可用的库");

        var first = pick[0];
        var (ci, pw, how) = ResolveTarget(env, first);
        var t = new Panorama.PanoTarget
        {
            Host = ci.Host, Port = ci.Port, User = ci.Username, Password = pw, How = how,
            Label = $"{ci.Host}:{ci.Port}", Dbs = pick.Select(x => x.DbName).Distinct().ToList(),
        };
        var d = Panorama.PanoramaRunner.Detail(t, key, keyType, table, limit);
        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "panoramaTable", env.Code + "/" + table, key);
        }
        catch (Exception ex) { Console.Error.WriteLine("[panorama] audit failed: " + ex.Message.Split('\n')[0]); }
        return d;
    }

    /* ================= 工具：交易 trace 查询（原「txn-trace」插件，backend-src/tracetools） ================= */

    /// <summary>环境模式下某个「地址+账号」目标的 trace 结果块。</summary>
    sealed class TraceBlockOut
    {
        public string Id = "", Label = "", Host = "", User = "", How = "", Error = "";
        public int Port;
        public List<string> Dbs = new();
        public bool Ok, Found;
    }

    /// <summary>
    /// 交易 trace 查询：按 sqlcr 的环境解析出 dept 库（没有 dept 库则全部库）目标，
    /// 逐个目标调用搬过来的 trace 引擎（Analyzer），找到即停。
    /// 返回：analysis 与原插件 analyze/run 的形状完全一致（步骤链 / 接入日志 / 配置 / 代码 / 落账），
    /// 外加 env / targetsTried / errors / report（includeReport 时带 HTML 报告与落盘路径）。
    /// 目标全部连不上不抛异常：ok=false + errors 里逐条给原因（前端按「没找到」渲染）。
    /// 目标连上了但流水号查不到：ok=true + found=false + 空 analysis（前端按「空结果、不报错」渲染）。
    /// sourceRoots：界面唯一保留的「源码根目录」，非空时覆盖 trace-config.json 里的配置（不落盘）。
    /// </summary>
    public object TraceQuery(Session s, string envId, string key, string keyType, bool includeReport,
                             List<string> dbNames, List<string> sourceRoots, bool? traceCode, int maxSteps)
    {
        if (string.IsNullOrWhiteSpace(envId)) throw new InvalidOperationException("请先选择环境");
        key = (key ?? "").Trim();
        if (key.Length == 0) throw new InvalidOperationException("请输入交易流水号（交易跟踪号或业务流水号）");
        keyType = string.IsNullOrWhiteSpace(keyType) ? "auto" : keyType.Trim();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        EnvDto env;
        List<EnvDbDto> allDbs;
        using (var cn0 = Store.Open())
        {
            env = LoadEnv(cn0, envId);
            allDbs = AuditStore.Query(cn0, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", env.Id))
                .ToList().Select(MapEnvDb).Where(d => !string.IsNullOrWhiteSpace(d.DbName)).ToList();
        }
        if (allDbs.Count == 0)
            throw new InvalidOperationException($"环境「{env.Code}」下没有启用中的库：请到「环境管理 → 库信息」配置");

        // 库范围：界面按「环境 → 模块」自动带上该模块下的全部库；没传 → 该环境的 dept 库；一个 dept 库都没有 → 该环境全部库
        var want = new HashSet<string>(dbNames ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var useDbs = want.Count > 0 ? allDbs.Where(d => want.Contains(d.DbName)).ToList() : allDbs.Where(IsDeptDb).ToList();
        if (useDbs.Count == 0) useDbs = allDbs;

        // 分组键 = 地址|端口|账号|是否自带口令（口令密文每次加密都不同，不能进分组键）
        var groups = useDbs
            .GroupBy(d =>
            {
                var (h, p, u, _, _) = EnvTarget(env, d);
                string enc = !string.IsNullOrWhiteSpace(d.PwdEnc) ? d.PwdEnc : env.ConnPwdEnc;
                return $"{h}|{p}|{u}|{(enc.Length > 0 ? "pwd" : "none")}";
            })
            .Select(g => g.ToList())
            .OrderBy(g => g.First().Shard)
            .ThenBy(g => g.First().ModuleCode)
            .ThenBy(g => g.First().DbName)
            .ToList();

        var plan = useDbs.Select(x => x.DbName).Distinct().ToList();
        var tried = new List<string>();
        var errors = new List<string>();
        var blocks = new List<TraceBlockOut>();
        object? analysis = null;
        object? hit = null;
        bool found = false;

        foreach (var g in groups)
        {
            var first = g[0];
            var dbs = g.Select(x => x.DbName).Distinct().ToList();
            var (host, port, user, _, _) = EnvTarget(env, first);
            var b = new TraceBlockOut
            {
                Id = $"{env.Code}|{host}:{port}|{string.Join(",", dbs)}",
                Label = $"{host}:{port} · {string.Join("、", dbs)}",
                Host = host, Port = port, User = user, Dbs = dbs,
            };
            try
            {
                var (ci, pw, how) = ResolveTarget(env, first);
                b.How = how;
                var t = new TraceTools.TraceTarget
                {
                    Host = ci.Host, Port = ci.Port, User = ci.Username, Password = pw,
                    How = how, Label = b.Label, Dbs = dbs,
                };
                var a = TraceTools.TraceRunner.Once(Store.PluginDir, t, key, traceCode ?? true, maxSteps, sourceRoots);
                tried.Add($"{b.Label}（{dbs.Count} 个库）");
                b.Ok = true;
                b.Found = a.Found;
                analysis = a;
                if (a.Found) { hit = a; found = true; b.Found = true; blocks.Add(b); break; }
            }
            catch (Exception ex)
            {
                b.Ok = false;
                b.Error = ex.Message.Split('\n')[0].Trim();
                errors.Add($"{b.Label}：{b.Error}");
                Console.Error.WriteLine($"[trace] {env.Code} {b.Label} 查询失败：{b.Error}");
            }
            blocks.Add(b);
        }

        if (found) analysis = hit;

        // 报告：includeReport=true 时返回 HTML 并落盘到插件数据目录（原插件 report/html 的行为）
        object? report = null;
        if (includeReport && analysis != null)
        {
            try
            {
                var a = (TraceTools.Analysis)analysis;
                string path = TraceTools.TraceRunner.SaveReport(Store.PluginDir, a, "");
                report = new { html = TraceTools.TraceRunner.ReportHtml(a), path, length = new FileInfo(path).Length };
            }
            catch (Exception ex) { Console.Error.WriteLine("[trace] report failed: " + ex.Message.Split('\n')[0]); }
        }

        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "trace", env.Code,
                key + $" → {(found ? "已定位" : "未找到")}，查了 {tried.Count} 个目标" + (errors.Count > 0 ? $"，{errors.Count} 个目标失败" : ""));
        }
        catch (Exception ex) { Console.Error.WriteLine("[trace] audit failed: " + ex.Message.Split('\n')[0]); }

        sw.Stop();
        return new
        {
            ok = analysis != null,
            found,
            env = new { code = env.Code, name = env.Name, level = env.Level },
            key = key,
            keyType = keyType,
            analysis,
            report,
            blocks,
            targetsTried = tried,
            errors,
            databases = plan,
            elapsedMs = sw.ElapsedMilliseconds,
            message = analysis == null
                ? (errors.Count > 0 ? "该环境下的目标都连不上：" + string.Join("；", errors) : "没有可查询的目标")
                : "",
        };
    }

    /// <summary>读 trace 配置（表名角色 / 源码根目录 / 报告目录 / 上限）。数据存 &lt;插件数据目录&gt;/trace-config.json。</summary>
    public object TraceCfgGet(Session s)
    {
        var cfg = TraceTools.TraceConfig.Load(Store.PluginDir);
        return new
        {
            ok = true,
            settings = cfg,
            roles = TraceTools.TraceConfig.RoleList(),
            indexNote = TraceTools.TraceRunner.IndexNote(Store.PluginDir),
            configPath = TraceTools.TraceConfig.PathOf(Store.PluginDir),
            dataDir = Store.PluginDir,
            note = "配置文件在 sqlcr 插件自己的数据目录里（<dbx-data>/plugin-data/zhanght.database-change/trace-config.json）；" +
                   "环境、库、地址与口令由 sqlcr「环境管理」提供，不在这里配。",
        };
    }

    /// <summary>保存 trace 配置。json 可以是 settings 本身，也可以是 {"settings":{...}}。</summary>
    public object TraceCfgSave(Session s, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("缺少配置内容");
        TraceTools.Settings incoming;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("settings", out var inner)
                && inner.ValueKind == System.Text.Json.JsonValueKind.Object)
                root = inner;
            incoming = System.Text.Json.JsonSerializer.Deserialize<TraceTools.Settings>(root.GetRawText(),
                new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    PropertyNameCaseInsensitive = true,
                    IncludeFields = true,
                }) ?? new TraceTools.Settings();
        }
        catch (Exception ex) { throw new InvalidOperationException("配置不是合法的 JSON：" + ex.Message.Split('\n')[0]); }

        var saved = TraceTools.TraceConfig.Save(Store.PluginDir, incoming);
        return new { ok = true, settings = saved, configPath = TraceTools.TraceConfig.PathOf(Store.PluginDir), roles = TraceTools.TraceConfig.RoleList() };
    }

    /// <summary>
    /// 报告：把前端带回的 analysis 渲染成 HTML（等价原插件 report/html + report/save）。
    /// path 留空 → 落到插件数据目录的 trace-reports/；给了绝对路径就写那里（只允许 .html）。
    /// </summary>
    public object TraceReport(Session s, string analysisJson, string path, bool withHtml)
    {
        var a = TraceTools.TraceRunner.Parse(analysisJson) ?? throw new InvalidOperationException("缺少 analysis 参数");
        string written = TraceTools.TraceRunner.SaveReport(Store.PluginDir, a, path ?? "");
        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "traceReport", a.TransTrackNo, written);
        }
        catch (Exception ex) { Console.Error.WriteLine("[trace] audit failed: " + ex.Message.Split('\n')[0]); }
        return new
        {
            written,
            length = new FileInfo(written).Length,
            html = withHtml ? TraceTools.TraceRunner.ReportHtml(a) : null,
        };
    }

    /// <summary>重建源码索引（配置里那些源码根目录）。codeTrace 的第一次分析也会自动建。</summary>
    public object TraceReindex(Session s, List<string> roots)
        => TraceTools.TraceRunner.Reindex(Store.PluginDir, roots);

    /* ================= 工具：聚合查询（在指定库执行只读 SQL） ================= */

    // 聚合查询只允许 select（含 with … select）：不允许 show/desc/explain，更不允许任何写库/改结构语句
    static readonly string[] QueryAllowed = { "select", "with" };

    /// <summary>在一个指定库上执行只读 SQL，返回列与行（最多 500 行），并带上命中的环境/库/地址。</summary>
    public object AggQuery(Session s, string envId, string dbName, string sql)
    {
        if (string.IsNullOrWhiteSpace(envId)) throw new InvalidOperationException("请先选择环境");
        if (string.IsNullOrWhiteSpace(dbName)) throw new InvalidOperationException("请选择要执行的库");
        string text = (sql ?? "").Trim().TrimEnd(';').Trim();
        if (text.Length == 0) throw new InvalidOperationException("请输入 SQL");
        if (text.Contains(";")) throw new InvalidOperationException("一次只能执行一条 SQL（不要带分号或多条语句）");
        string head = System.Text.RegularExpressions.Regex.Replace(text, @"^(\s|--[^\n]*\n|/\*.*?\*/)*", "").ToLowerInvariant();
        string kw = new string(head.TakeWhile(char.IsLetter).ToArray());
        // with 后面必须跟 select（挡 with ... insert/update/delete）
        if (kw == "with" && !System.Text.RegularExpressions.Regex.IsMatch(head,
                @"\binsert\b|\bupdate\b|\bdelete\b|\breplace\b", System.Text.RegularExpressions.RegexOptions.None) == false)
            throw new InvalidOperationException("聚合查询只支持 with … select，不允许 with … insert/update/delete");
        if (Array.IndexOf(QueryAllowed, kw) < 0)
            throw new InvalidOperationException("聚合查询只支持 select 查询（可用 with … select），禁止任何写库或改结构的语句："
                + (kw.Length > 0 ? kw.ToUpperInvariant() : "该语句"));
        // 即使是 select，也要挡住"写文件/加锁"这类有副作用的写法
        string low = text.ToLowerInvariant();
        foreach (var bad in new[] { "into outfile", "into dumpfile", "for update", "lock in share mode" })
            if (low.Contains(bad))
                throw new InvalidOperationException("聚合查询是只读的，不能使用 " + bad.ToUpperInvariant() + "（会写文件或加锁）");
        using var cn = Store.Open();
        var env = LoadEnv(cn, envId);
        var edb = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and db_name=@d", ("@e", env.Id), ("@d", dbName))
            .Select(MapEnvDb).FirstOrDefault();
        if (edb == null) throw new InvalidOperationException($"库「{dbName}」不在环境「{env.Code}」的配置里");
        var (ci, pw, how) = ResolveTarget(env, edb);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cache = new DbConnCache(false);
        var target = cache.Get(ci, pw, edb.DbName, out var connectMs, out var connKey);
        var rows = new List<Dictionary<string, object?>>();
        var cols = new List<string>();
        bool truncated = false;
        try
        {
            using var cmd = target.CreateCommand();
            cmd.CommandText = text;
            cmd.CommandTimeout = 120;
            using var rd2 = cmd.ExecuteReader();
            for (int i = 0; i < rd2.FieldCount; i++) cols.Add(rd2.GetName(i));
            while (rd2.Read())
            {
                if (rows.Count >= 500) { truncated = true; break; }
                var o = new Dictionary<string, object?>();
                for (int i = 0; i < rd2.FieldCount; i++)
                    o[cols[i]] = rd2.IsDBNull(i) ? null : (rd2.GetValue(i)?.ToString() ?? "");
                rows.Add(o);
            }
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message.Split('\n')[0],
                         target = new { env = env.Code, db = edb.DbName, host = ci.Host, port = ci.Port, how, connectMs } };
        }
        sw.Stop();
        // 取该库所有列的中文注释，供表头显示（列名 → 注释；同名取第一条非空）
        var comments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Store.Cfg.Provider == "mysql")
                foreach (var c in AuditStore.Query(target,
                    "select column_name, column_comment from information_schema.columns where table_schema=@d and column_comment<>''",
                    ("@d", edb.DbName)))
                {
                    string cname = AuditStore.S(c, "column_name"), ccmt = AuditStore.S(c, "column_comment");
                    if (cname.Length > 0 && ccmt.Length > 0 && !comments.ContainsKey(cname)) comments[cname] = ccmt;
                }
        }
        catch (Exception ex) { Console.Error.WriteLine("[agg] comments: " + ex.Message.Split('\n')[0]); }
        Audit(cn, s.User.Username, "aggQuery", env.Code + "/" + edb.DbName, text.Length > 200 ? text.Substring(0, 200) : text);
        return new
        {
            ok = true, columns = cols, comments, rows, rowCount = rows.Count, truncated,
            elapsedMs = sw.ElapsedMilliseconds, sql = text,
            target = new { env = env.Code, envName = env.Name, db = edb.DbName, module = edb.ModuleCode,
                           shard = edb.Shard, host = ci.Host, port = ci.Port, how, connectMs },
        };
    }

    /* ================= 版本更新（latest.json：git / HTTP / 共享目录都可以） ================= */

    /// <summary>内置默认更新地址：本机没配也能检查/安装（任何账号、未登录都能用）。</summary>
    const string DefaultUpdateUrl = "http://db.example.com/jrbank/sqlcr/-/raw/master/updates/latest.json";

    string UpdateUrlFile => Path.Combine(Store.DataDir, "update-url.txt");
    string UpdateTokenFile => Path.Combine(Store.DataDir, "update-token.txt");

    string UpdateUrl()
    {
        string u = Environment.GetEnvironmentVariable("SCR_UPDATE_URL") ?? "";
        try { if (string.IsNullOrWhiteSpace(u) && File.Exists(UpdateUrlFile)) u = File.ReadAllText(UpdateUrlFile).Trim(); } catch { }
        return string.IsNullOrWhiteSpace(u) ? DefaultUpdateUrl : u;
    }

    /// <summary>私有 GitLab 的只读令牌（read_repository）。按当前 Windows 用户 DPAPI 加密存本机，不写库、不写日志。</summary>
    string UpdateToken()
    {
        string t = Environment.GetEnvironmentVariable("SCR_UPDATE_TOKEN") ?? "";
        try { if (string.IsNullOrWhiteSpace(t) && File.Exists(UpdateTokenFile)) t = Secrets.Unprotect(File.ReadAllText(UpdateTokenFile).Trim()); } catch { }
        return t ?? "";
    }

    /// <summary>界面用：当前生效的更新地址、是否内置默认、是否已存令牌、当前版本。不需要登录。</summary>
    public object UpdateInfo()
    {
        string u = UpdateUrl(), env = Environment.GetEnvironmentVariable("SCR_UPDATE_URL") ?? "";
        bool fromFile = false;
        try { fromFile = File.Exists(UpdateUrlFile) && !string.IsNullOrWhiteSpace(File.ReadAllText(UpdateUrlFile)); } catch { }
        return new
        {
            ok = true, url = u, current = AuditStore.PluginVersionText,
            isDefault = string.IsNullOrWhiteSpace(env) && !fromFile,
            hasToken = UpdateToken().Length > 0,
            defaultUrl = DefaultUpdateUrl,
            canInstall = true,          // 任何人都能装：安装只写本机插件目录
        };
    }

    /// <summary>保存更新地址/令牌（本机设置，不要求登录、不要求管理员）。token 为空表示保留原值。</summary>
    public object UpdateSetUrl(Session? s, string url, string token = "", bool clearToken = false)
    {
        try
        {
            Directory.CreateDirectory(Store.DataDir);
            url = (url ?? "").Trim();
            // 存默认地址等于"没配"，这样以后默认地址变了也能自动跟上
            File.WriteAllText(UpdateUrlFile, string.Equals(url, DefaultUpdateUrl, StringComparison.OrdinalIgnoreCase) ? "" : url);
            if (clearToken) { if (File.Exists(UpdateTokenFile)) File.Delete(UpdateTokenFile); }
            else if (!string.IsNullOrWhiteSpace(token)) File.WriteAllText(UpdateTokenFile, Secrets.Protect(token.Trim()));
        }
        catch (Exception ex) { throw new InvalidOperationException("保存更新设置失败：" + ex.Message.Split('\n')[0]); }
        return UpdateInfo();
    }

    static bool IsFileSource(string u) =>
        u.StartsWith(@"\\") ||
        u.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
        (u.Length > 2 && char.IsLetter(u[0]) && u[1] == ':' && (u[2] == '\\' || u[2] == '/'));

    static string LocalPathOf(string u) =>
        u.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(u).LocalPath : u;

    /// <summary>
    /// 把 GitLab 的 raw 地址改写成 API 下载地址：私有仓库的 /-/raw/ 会 302 到登录页，
    /// 带 read_repository 令牌走 /api/v4/projects/…/repository/files/…/raw 才能匿名程序化下载。
    /// </summary>
    static string GitlabApiUrl(string url, string token, out bool viaApi)
    {
        viaApi = false;
        if (string.IsNullOrWhiteSpace(token)) return url;
        var m = System.Text.RegularExpressions.Regex.Match(url, @"^(https?://[^/]+)/(.+?)/-/raw/([^/]+)/(.+)$");
        if (!m.Success) return url;
        viaApi = true;
        return m.Groups[1].Value + "/api/v4/projects/" + Uri.EscapeDataString(m.Groups[2].Value) +
               "/repository/files/" + Uri.EscapeDataString(m.Groups[4].Value) +
               "/raw?ref=" + Uri.EscapeDataString(m.Groups[3].Value);
    }

    /// <summary>读取更新源（latest.json / .dbxp）。支持 http(s)、GitLab API、共享目录 \\server\share、本地路径。</summary>
    static byte[] FetchSource(string url, string token, int maxMb = 96)
    {
        url = (url ?? "").Trim();
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("还没有配置更新地址");
        if (IsFileSource(url))
        {
            string p = LocalPathOf(url);
            if (!File.Exists(p)) throw new InvalidOperationException("更新文件不存在：" + p);
            return File.ReadAllBytes(p);
        }
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新地址只支持 http(s)、共享目录（\\\\server\\share\\…）或本地文件路径");

        bool viaApi;
        string reqUrl = GitlabApiUrl(url, token, out viaApi);
        var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(reqUrl);
        req.Method = "GET";
        req.AllowAutoRedirect = false;          // 302 到 sign_in 要能识别出来，不能傻跟
        req.Timeout = 60000;
        req.ReadWriteTimeout = 600000;
        req.UserAgent = "sqlcr-update";
        if (viaApi) req.Headers["PRIVATE-TOKEN"] = token;
        var uri = new Uri(reqUrl);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var kv = uri.UserInfo.Split(new[] { ':' }, 2);
            req.Credentials = new System.Net.NetworkCredential(
                Uri.UnescapeDataString(kv[0]), kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "");
        }
        try
        {
            using var resp = (System.Net.HttpWebResponse)req.GetResponse();
            int code = (int)resp.StatusCode;
            if (code >= 300 && code < 400)
                throw new InvalidOperationException("更新地址要求登录（HTTP " + code + " → " + (resp.Headers["Location"] ?? "登录页") + "）。"
                    + "私有 GitLab 的 raw 地址不能匿名下载：请在下面填一个只读令牌（read_repository，或个人访问令牌 api/read_api），"
                    + "或改用共享目录（\\\\服务器\\共享\\latest.json）。");
            using var ms = new MemoryStream();
            resp.GetResponseStream().CopyTo(ms);
            var bytes = ms.ToArray();
            if (bytes.Length >= 2 && bytes[0] == '<')
                throw new InvalidOperationException("更新地址返回的是网页（多半是登录页），不是 latest.json。"
                    + "私有 GitLab 请填只读令牌，或改用共享目录/公开 HTTP 地址。");
            if (bytes.Length > (long)maxMb * 1024 * 1024)
                throw new InvalidOperationException("更新文件过大（>" + maxMb + "MB），已放弃");
            return bytes;
        }
        catch (System.Net.WebException we)
        {
            var r2 = we.Response as System.Net.HttpWebResponse;
            int code = r2 == null ? 0 : (int)r2.StatusCode;
            if (code == 401 || code == 403)
                throw new InvalidOperationException("更新源拒绝访问（HTTP " + code + "）：令牌无效或没有该仓库的 read_repository 权限。");
            if (code == 404)
                throw new InvalidOperationException("更新源不存在（HTTP 404）：检查地址、分支名（master/main）与文件名。");
            throw new InvalidOperationException("下载失败：" + we.Message.Split('\n')[0]);
        }
    }

    static int[] VerParts(string v)
    {
        v = (v ?? "").Trim().ToLowerInvariant();
        int dash = v.IndexOf('-');
        if (dash > 0) v = v.Substring(0, dash);
        return v.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
    }
    static int CompareVer(string a, string b)
    {
        var x = VerParts(a); var y = VerParts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int xa = i < x.Length ? x[i] : 0, yb = i < y.Length ? y[i] : 0;
            if (xa != yb) return xa > yb ? 1 : -1;
        }
        return 0;
    }

    /// <summary>latest.json 里的相对包名 → 绝对地址（同目录）。</summary>
    static string ResolveRelative(string pkg, string sourceUrl)
    {
        pkg = (pkg ?? "").Trim();
        if (string.IsNullOrWhiteSpace(pkg)) return "";
        if (pkg.StartsWith("http", StringComparison.OrdinalIgnoreCase) || IsFileSource(pkg)) return pkg;
        if (IsFileSource(sourceUrl))
            return Path.Combine(Path.GetDirectoryName(LocalPathOf(sourceUrl)) ?? "", pkg);
        try { return new Uri(new Uri(sourceUrl), pkg).ToString(); } catch { return pkg; }
    }

    static string _minVer = "";
    static string _latestVer = "";
    static DateTime _minVerAt = DateTime.MinValue;

    static void RememberMinVersion(string latest, string min)
    {
        _latestVer = latest ?? ""; _minVer = min ?? ""; _minVerAt = DateTime.Now;
    }

    /// <summary>
    /// 强制更新闸门：本机插件版本低于 latest.json 里的 minVersion 时，拒绝一切需要登录的操作。
    /// 拉不到 latest.json（离线/内网不通/没配更新地址）一律放行 —— 否则断网就谁都进不去。
    /// 结果缓存 5 分钟，避免每个 RPC 都去拉一次。
    /// </summary>
    public void RequireMinVersion()
    {
        try
        {
            if (DateTime.Now - _minVerAt > TimeSpan.FromMinutes(5))
            {
                string u = UpdateUrl();
                if (string.IsNullOrWhiteSpace(u)) return;
                try
                {
                    var bytes = FetchSource(u, UpdateToken(), 4);
                    using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes));
                    var r = doc.RootElement;
                    RememberMinVersion(r.TryGetProperty("version", out var v) ? (v.GetString() ?? "") : "",
                        r.TryGetProperty("minVersion", out var m) ? (m.GetString() ?? "") : "");
                }
                catch { _minVerAt = DateTime.Now; return; }   // 拉不到：放行，5 分钟内不再重试
            }
            if (_minVer.Length == 0) return;
            string cur = AuditStore.PluginVersionText;
            if (CompareVer(cur, _minVer) >= 0) return;
            throw new InvalidOperationException(
                $"当前插件版本 {cur} 低于最低要求 {_minVer}" + (_latestVer.Length > 0 ? $"（最新 {_latestVer}）" : "")
                + "，请先在「版本更新」里更新到最新版本，更新后重开 DBX。");
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex) { Console.Error.WriteLine("[version-gate] " + ex.Message); }
    }

    /// <summary>读 latest.json（version / url / sha256 / notes / publishedAt），返回是否有新版本。不需要登录。</summary>
    public object UpdateCheck(Session? s)
    {
        string url = UpdateUrl(), cur = AuditStore.PluginVersionText;
        bool hasToken = UpdateToken().Length > 0;
        try
        {
            var bytes = FetchSource(url, UpdateToken(), 4);
            using var doc = System.Text.Json.JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes));
            var r = doc.RootElement;
            string ver = r.TryGetProperty("version", out var v) ? (v.GetString() ?? "") : "";
            string pkg = r.TryGetProperty("url", out var u2) ? (u2.GetString() ?? "") : "";
                string minv = r.TryGetProperty("minVersion", out var mv) ? (mv.GetString() ?? "") : "";
                RememberMinVersion(ver, minv);
                return new
                {
                    ok = true, current = cur, latest = ver, hasUpdate = CompareVer(ver, cur) > 0,
                    minVersion = minv, belowMin = minv.Length > 0 && CompareVer(cur, minv) < 0,
                packageUrl = ResolveRelative(pkg, url),
                sha256 = r.TryGetProperty("sha256", out var sh) ? (sh.GetString() ?? "") : "",
                notes = r.TryGetProperty("notes", out var nt) ? (nt.GetString() ?? "") : "",
                publishedAt = r.TryGetProperty("publishedAt", out var pa) ? (pa.GetString() ?? "") : "",
                source = url, hasToken, canInstall = true,
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, current = cur, error = ex.Message.Split('\n')[0], source = url, hasToken, canInstall = true,
                minVersion = _minVer, belowMin = _minVer.Length > 0 && CompareVer(cur, _minVer) < 0 };
        }
    }

    /// <summary>下载 .dbxp → 校验 sha256 → 解包到临时目录核对 manifest → 落到 versions/&lt;ver&gt; → 写 activation（重启 DBX 生效）。</summary>
    public object UpdateInstall(Session? s)
    {
        // 安装只写本机 %APPDATA%\com.dbx.app\plugins，和账号/角色无关：管理员、普通用户、未登录都能装。
        string url = UpdateUrl(), token = UpdateToken();
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("还没有配置更新地址");
        string cur = AuditStore.PluginVersionText, ver, pkgUrl, sha, notes = "";
        var bytes = FetchSource(url, token, 4);
        using (var doc = System.Text.Json.JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes)))
        {
            var r = doc.RootElement;
            ver = r.TryGetProperty("version", out var v) ? (v.GetString() ?? "") : "";
            pkgUrl = ResolveRelative(r.TryGetProperty("url", out var u2) ? (u2.GetString() ?? "") : "", url);
            sha = (r.TryGetProperty("sha256", out var sh) ? (sh.GetString() ?? "") : "").ToLowerInvariant();
            notes = r.TryGetProperty("notes", out var nt) ? (nt.GetString() ?? "") : "";
        }
        if (string.IsNullOrWhiteSpace(ver) || string.IsNullOrWhiteSpace(pkgUrl)) throw new InvalidOperationException("latest.json 缺少 version 或 url");
        if (CompareVer(ver, cur) <= 0) throw new InvalidOperationException("当前已是最新版本（" + cur + "）");

        string tmp = Path.Combine(Path.GetTempPath(), "sqlcr-update-" + Guid.NewGuid().ToString("N") + ".dbxp");
        string stage = Path.Combine(Path.GetTempPath(), "sqlcr-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(tmp, FetchSource(pkgUrl, token));
            string got;
            using (var fs = File.OpenRead(tmp))
            using (var h = System.Security.Cryptography.SHA256.Create())
                got = BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(sha) && got != sha)
                throw new InvalidOperationException("包校验失败（sha256 不一致），已放弃安装");

            string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "com.dbx.app", "plugins", Program.PluginIdText);
            // 先解到临时目录，核对包内 manifest（id + version）再落到正式目录 ——
            // 防止 latest.json 公告的版本与包不一致，装出一个"目录名对、内容是别的版本"的错目录。
            System.IO.Compression.ZipFile.ExtractToDirectory(tmp, stage);
            string pkgVer = ver, pkgId = "";
            string mf = Path.Combine(stage, "manifest.json");
            if (!File.Exists(mf)) throw new InvalidOperationException("包里没有 manifest.json，拒绝安装");
            using (var md = System.Text.Json.JsonDocument.Parse(File.ReadAllText(mf)))
            {
                pkgId = md.RootElement.TryGetProperty("id", out var idp) ? (idp.GetString() ?? "") : "";
                pkgVer = md.RootElement.TryGetProperty("version", out var vp) ? (vp.GetString() ?? "") : "";
            }
            if (!string.Equals(pkgId, Program.PluginIdText, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"包不是本插件（id={pkgId}），拒绝安装");
            if (!string.Equals(pkgVer, ver, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"包内版本({pkgVer}) 与公告版本({ver}) 不一致，拒绝安装");

            string verDir = Path.Combine(baseDir, "versions", pkgVer);
            if (Directory.Exists(verDir)) Directory.Delete(verDir, true);
            Directory.CreateDirectory(Path.GetDirectoryName(verDir)!);
            Directory.Move(stage, verDir);
            string actDir = Path.Combine(baseDir, "activations");
            Directory.CreateDirectory(actDir);
            int seq = 1;
            foreach (var f in Directory.GetFiles(actDir, "*.json"))
            {
                try
                {
                    using var d2 = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
                    if (d2.RootElement.TryGetProperty("sequence", out var sq) && sq.TryGetInt32(out var n2) && n2 >= seq) seq = n2 + 1;
                }
                catch { }
            }
            var act = new { sequence = seq, version = ver, packageSha256 = got, activatedAt = DateTime.Now.ToString("s") };
            File.WriteAllText(Path.Combine(actDir, seq.ToString("D20") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json"),
                System.Text.Json.JsonSerializer.Serialize(act, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.Error.WriteLine($"[update] installed {ver} -> {verDir} (seq {seq})");
            return new { ok = true, installed = pkgVer, previous = cur, restartRequired = true, path = verDir, byAnyone = true };
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
        }
    }

    /* ================= 变更量分析（按天/3天/7天，环境/模块/库/人） ================= */

    public object ChangeStats(Session s, int days, string fromDay = "", string toDay = "")
    {
        if (days != 1 && days != 3 && days != 7) days = 1;
        using var cn = Store.Open();
        // 窗口按自然日：今天=今天 00:00 起；3 天=含今天往前 3 天 00:00 起
        string from = DateTime.Now.Date.AddDays(-(days - 1)).ToString("yyyy-MM-dd 00:00:00");
        string toEx = DateTime.Now.ToString("yyyy-MM-dd 23:59:59");
        if (!string.IsNullOrWhiteSpace(fromDay))
        {
            from = fromDay.Trim() + " 00:00:00";
            if (!string.IsNullOrWhiteSpace(toDay)) toEx = toDay.Trim() + " 23:59:59";
        }
        var rows = AuditStore.Query(cn,
            "select id, applicant, env_code, module_code, db_name, db_names, stmt_count, length(sql_text) as bytes, created_at, status " +
            "from scr_request where created_at >= @f and created_at <= @t and status <> 'draft'",
            ("@f", from), ("@t", toEx));
        long Sum(Func<Dictionary<string, object?>, long> f) => rows.Sum(f);
        int Req(Dictionary<string, object?> r) => 1;
        var byDay = new Dictionary<string, (int Req, long Stmt)>();
        var byEnv = new Dictionary<string, (int Req, long Stmt, long Bytes)>();
        var byMod = new Dictionary<string, (int Req, long Stmt)>();
        var byDb = new Dictionary<string, (int Req, long Stmt)>();
        var byUser = new Dictionary<string, (int Req, long Stmt, long Bytes)>();
        foreach (var r in rows)
        {
            string day = AuditStore.S(r, "created_at").Length >= 10 ? AuditStore.S(r, "created_at").Substring(0, 10) : "";
            int st = AuditStore.I(r, "stmt_count");
            long by = (long)AuditStore.I(r, "bytes");
            string env = AuditStore.S(r, "env_code"), mod = string.IsNullOrWhiteSpace(AuditStore.S(r, "module_code")) ? "(未指定)" : AuditStore.S(r, "module_code");
            string usr = AuditStore.S(r, "applicant");
            void Add<T>(Dictionary<string, (int, long)> d, string k, (int, long) v) { }
            void Add1(Dictionary<string, (int Req, long Stmt)> d, string k, int st2) { d.TryGetValue(k, out var v); d[k] = (v.Req + 1, v.Stmt + st2); }
            Add1(byDay, day, st); Add1(byMod, mod, st); 
            byEnv.TryGetValue(env, out var ve); byEnv[env] = (ve.Req + 1, ve.Stmt + st, ve.Bytes + by);
            byUser.TryGetValue(usr, out var vu); byUser[usr] = (vu.Req + 1, vu.Stmt + st, vu.Bytes + by);
            // 目标库：新单是 db_names(JSON)，老单是 db_name
            var dbs = ParseList(AuditStore.S(r, "db_names"));
            if (dbs.Count == 0) { var one = AuditStore.S(r, "db_name"); if (!string.IsNullOrWhiteSpace(one)) dbs.Add(one); }
            foreach (var db in dbs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                byDb.TryGetValue(db, out var vd); byDb[db] = (vd.Req + 1, vd.Stmt + st);
            }
        }
        var labels = LabelsOfNames(cn, byUser.Keys.Concat(rows.Select(x => AuditStore.S(x, "applicant"))));
        object[] Top<T>(Dictionary<string, T> d, Func<KeyValuePair<string, T>, long> key, Func<string, KeyValuePair<string, T>, object> shape, int cap = 30)
            => d.OrderByDescending(key).Take(cap).Select(kv => shape(kv.Key, kv)).ToArray();

        Audit(cn, s.User.Username, "changeStats", days + "天", rows.Count + " 单");
        return new
        {
            ok = true, days, from, to = toEx,
            totals = new
            {
                requests = rows.Count,
                statements = Sum(r => AuditStore.I(r, "stmt_count")),
                bytes = Sum(r => (long)AuditStore.I(r, "bytes")),
                users = byUser.Count, envs = byEnv.Count, modules = byMod.Count, dbs = byDb.Count,
            },
            byDay = byDay.OrderBy(x => x.Key).Select(x => new { date = x.Key, requests = x.Value.Req, statements = x.Value.Stmt }).ToArray(),
            byEnv = Top(byEnv, kv => kv.Value.Stmt, (k, kv) => new { code = k, requests = kv.Value.Req, statements = kv.Value.Stmt, bytes = kv.Value.Bytes }),
            byModule = Top(byMod, kv => kv.Value.Stmt, (k, kv) => new { module = k, requests = kv.Value.Req, statements = kv.Value.Stmt }),
            byDb = Top(byDb, kv => kv.Value.Stmt, (k, kv) => new { db = k, requests = kv.Value.Req, statements = kv.Value.Stmt }),
            byUser = Top(byUser, kv => kv.Value.Stmt, (k, kv) => new
            {
                user = k, label = labels.TryGetValue(k, out var lb) ? lb : k,
                requests = kv.Value.Req, statements = kv.Value.Stmt, bytes = kv.Value.Bytes,
            }),
        };
    }

    /* ================= 审核库导入 / 导出 ================= */

    static readonly string[] CfgTables = { "scr_level", "scr_module", "scr_user", "scr_flow", "scr_env", "scr_env_db", "scr_pipeline" };
    static readonly string[] BillTables = { "scr_rollout", "scr_request", "scr_action", "scr_exec_log" };

    /// <summary>导出审核库（JSON）。不含审核库连接口令；环境口令若为本机 DPAPI 密文会置空并提示重录。</summary>
    public object AuditExport(Session s, bool includeBills, bool includeAudit, string dir = "")
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("只有管理员可以导出审核库");
        using var cn = Store.Open();
        var tables = new List<string>(CfgTables);
        if (includeBills) tables.AddRange(BillTables);
        if (includeBills || includeAudit) tables.Add("scr_audit");
        var data = new Dictionary<string, object?>();
        var counts = new Dictionary<string, int>();
        int dpapiPwd = 0;
        foreach (var t in tables)
        {
            var rows = AuditStore.Query(cn, "select * from " + t);
            counts[t] = rows.Count;
            var clean = new List<Dictionary<string, object?>>();
            foreach (var r in rows)
            {
                var o = new Dictionary<string, object?>();
                foreach (var kv in r)
                {
                    string k = kv.Key; object? v = kv.Value;
                    // scr_env 的口令列叫 conn_pwd_enc，scr_env_db 叫 pwd_enc：两列都要处理
                    if ((t == "scr_env" || t == "scr_env_db") && (k == "pwd_enc" || k == "conn_pwd_enc")
                        && v is string sv && sv.StartsWith("dpapi:", StringComparison.OrdinalIgnoreCase))
                    { v = ""; dpapiPwd++; }   // DPAPI 密文换机器解不开，导出去也没用
                    o[k] = v is DateTime dt ? dt.ToString("yyyy-MM-dd HH:mm:ss") : v;
                }
                clean.Add(o);
            }
            data[t] = clean;
        }
        var doc = new
        {
            kind = "sqlcr-audit-backup",
            schema = AuditStore.PluginSchemaVersion,
            pluginVersion = AuditStore.PluginVersionText,
            exportedAt = Now(),
            exportedBy = s.User.Username,
            scope = includeBills ? (includeAudit ? "full" : "withBills") : "config",
            counts,
            data,
        };
        string json = System.Text.Json.JsonSerializer.Serialize(doc, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        string[] warnArr = dpapiPwd > 0
            ? new[] { $"有 {dpapiPwd} 条环境/库口令是本机 DPAPI 密文，已导出为空：导入到别的机器/别的账号后需要重新录入口令。" }
            : new string[0];
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string fileName = "scr-audit-backup-" + stamp + ".json";
        // 全量备份可能几 MB：绝不能塞进一条 JSON-RPC 返回里（DBX 读行有上限，会报 output line is too large）。
        // 给了目录就直接在后端落盘，只回文件名/大小。
        if (!string.IsNullOrWhiteSpace(dir))
        {
            if (!Path.IsPathFullyQualified(dir)) throw new InvalidOperationException("导出目录必须是绝对路径：" + dir);
            Directory.CreateDirectory(dir);
            string full = Path.Combine(dir, fileName);
            File.WriteAllText(full, json, new System.Text.UTF8Encoding(false));
            Audit(cn, s.User.Username, "auditExport", doc.scope, full);
            return new { ok = true, fileName, path = full, counts, bytes = System.Text.Encoding.UTF8.GetByteCount(json), warnings = warnArr,
                         json = "" };
        }
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 120_000)
            throw new InvalidOperationException("备份太大，不能走接口返回：请填写导出目录，由后端直接落盘（界面上的「导出到该目录」就是这条路径）");
        return new
        {
            ok = true,
            fileName = fileName,
            json,
            counts,
            bytes = System.Text.Encoding.UTF8.GetByteCount(json),
            warnings = dpapiPwd > 0 ? new[] { $"有 {dpapiPwd} 条环境口令是本机 DPAPI 密文，已导出为空：导入到别的机器/别的账号后需要重新录入口令。" } : new string[0],
        };
    }

    /// <summary>导入审核库 JSON。replace=true 先清空按范围涉及的每张表（危险，界面上必须二次确认）。</summary>
    public object AuditImport(Session s, string text, bool replace, bool includeBills = true, bool includeAudit = true,
                              string path = "", Action<string, int, int>? progress = null)
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("只有管理员可以导入审核库");
        // 备份可能几 MB～几十 MB：DBX 的插件桥对单次请求有上限（"Plugin bridge request is too large"），
        // 所以大文件一律**由后端按绝对路径读**，界面只传路径。
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("备份文件必须是绝对路径：" + path);
            if (!File.Exists(path)) throw new InvalidOperationException("找不到备份文件：" + path);
            var fi = new FileInfo(path);
            if (fi.Length > 200L * 1024 * 1024) throw new InvalidOperationException("备份文件太大（超过 200MB）");
            text = File.ReadAllText(path, System.Text.Encoding.UTF8);
        }
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("导入内容为空：请填写备份文件的绝对路径");
        System.Text.Json.JsonDocument doc;
        try { doc = System.Text.Json.JsonDocument.Parse(text); }
        catch (Exception ex) { throw new InvalidOperationException("不是合法的 JSON：" + ex.Message.Split('\n')[0]); }
        using var docScope = doc;
        var root = doc.RootElement;
        if (!root.TryGetProperty("kind", out var kind) || kind.GetString() != "sqlcr-audit-backup")
            throw new InvalidOperationException("这不是本插件导出的审核库备份（缺少 kind=sqlcr-audit-backup）");
        if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new InvalidOperationException("备份里没有 data");
        using var cn = Store.Open();
        bool isMySql = Store.Cfg.Provider == "mysql";
        string dbName = Store.Cfg.Database ?? "";
        var order = new List<string>(CfgTables);
        if (includeBills) order.AddRange(BillTables);
        if (includeBills || includeAudit) order.Add("scr_audit");
        var present = new List<string>();
        foreach (var t in order) if (dataEl.TryGetProperty(t, out _)) present.Add(t);
        var inserted = new Dictionary<string, int>();
        var updated = new Dictionary<string, int>();
        var warnings = new List<string>();
        int dp = 0;

        if (replace)
            for (int i = present.Count - 1; i >= 0; i--)
                AuditStore.Exec(cn, "delete from " + present[i]);

        foreach (var t in present)
        {
            var cols = AuditStore.ColumnsOf(cn, t, isMySql, dbName);
            var colSet = new HashSet<string>(cols, StringComparer.OrdinalIgnoreCase);
            int ins = 0, upd = 0, skip = 0, batched = 0;
            // 按「列签名」攒批写：同构行一次 500 行。
            // 绝不能逐行 select/update —— 窄链路上每条 80-120ms，16 万行就是几小时
            // （现场实测：3 万行跑了 3617s）。存在性判断交给 on duplicate key / insert or replace。
            var batches = new Dictionary<string, List<List<(string, object?)>>>();
            var batchBytes = new Dictionary<string, int>();
            void Flush(string sig)
            {
                if (!batches.TryGetValue(sig, out var rowsQ) || rowsQ.Count == 0) return;
                var first = rowsQ[0];
                var sb2 = new System.Text.StringBuilder();
                sb2.Append("insert into ").Append(t).Append(" (").Append(string.Join(",", first.Select(x => x.Item1))).Append(") values ");
                var psList = new List<(string, object?)>();
                for (int bi = 0; bi < rowsQ.Count; bi++)
                {
                    if (bi > 0) sb2.Append(",");
                    sb2.Append("(");
                    for (int ci = 0; ci < rowsQ[bi].Count; ci++)
                    {
                        if (ci > 0) sb2.Append(",");
                        string pn = "@b" + bi + "_" + ci; sb2.Append(pn); psList.Add((pn, rowsQ[bi][ci].Item2));
                    }
                    sb2.Append(")");
                }
                // 合并导入不再逐行 UPDATE（WAN 上每条 80ms，16 万行要几小时）：
                // MySQL 用 on duplicate key update，SQLite 用 insert or replace，全部按批走。
                if (isMySql)
                {
                    var updCols = first.Select(x => x.Item1).Where(c => !string.Equals(c, "id", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (updCols.Count > 0)
                        sb2.Append(" on duplicate key update " + string.Join(",", updCols.Select(c => c + "=values(" + c + ")")));
                }
                AuditStore.Exec(cn, (isMySql ? sb2.ToString() : sb2.ToString().Replace("insert into ", "insert or replace into ")), psList.ToArray());
                batched += rowsQ.Count;
                rowsQ.Clear();
                batchBytes[sig] = 0;
            }
            int seen = 0;
            // 新增/更新的区分靠表内行数差：MySQL 驱动默认回的是「匹配行数」，
            // on duplicate key update 分不出插入还是更新（UseAffectedRows=false）。
            long beforeRows = AuditStore.Scalar(cn, "select count(*) from " + t) is object bv ? Convert.ToInt64(bv) : 0;
            var swTable = System.Diagnostics.Stopwatch.StartNew();
            int rowTotal = dataEl.GetProperty(t).GetArrayLength();
            foreach (var row in dataEl.GetProperty(t).EnumerateArray())
            {
                if (row.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                seen++;
                if (progress != null && (seen % 200 == 0 || seen == rowTotal)) progress(t, seen, rowTotal);
                var pairs = new List<(string, object?)>();
                string? id = null;
                foreach (var pr in row.EnumerateObject())
                {
                    if (!colSet.Contains(pr.Name)) continue;     // 跨版本：目标表没有这列就跳过
                    object? v = pr.Value.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.Null => null,
                        System.Text.Json.JsonValueKind.String => pr.Value.GetString(),
                        System.Text.Json.JsonValueKind.Number => pr.Value.TryGetInt64(out var l) ? l : (object)pr.Value.GetDouble(),
                        System.Text.Json.JsonValueKind.True => 1,
                        System.Text.Json.JsonValueKind.False => 0,
                        _ => pr.Value.GetRawText(),
                    };
                    if (pr.Name == "id") id = v?.ToString();
                    if ((pr.Name == "pwd_enc" || pr.Name == "conn_pwd_enc") && v is string sv2
                        && sv2.StartsWith("dpapi:", StringComparison.OrdinalIgnoreCase)) { v = ""; dp++; }
                    pairs.Add((pr.Name, v));
                }
                if (pairs.Count == 0 || string.IsNullOrWhiteSpace(id)) { skip++; continue; }
                // 不再逐行查存在性：同一条 insert … on duplicate key update / insert or replace 全搞定
                string sig = string.Join(",", pairs.Select(x => x.Item1));
                if (!batches.ContainsKey(sig)) { batches[sig] = new List<List<(string, object?)>>(); batchBytes[sig] = 0; }
                batches[sig].Add(pairs);
                batchBytes[sig] += pairs.Sum(x => (x.Item2 as string)?.Length ?? 8) + 32;
                // 条数或体积任一到上限就落一批：sql_text 可能几万字节，别撞 max_allowed_packet
                if (batches[sig].Count >= 500 || batchBytes[sig] >= 1_500_000) Flush(sig);
            }
            foreach (var sig in batches.Keys.ToList()) Flush(sig);
            long afterRows = AuditStore.Scalar(cn, "select count(*) from " + t) is object av ? Convert.ToInt64(av) : beforeRows;
            ins = (int)Math.Min(batched, Math.Max(0, afterRows - beforeRows));
            upd = batched - ins;
            inserted[t] = ins; updated[t] = upd;
            Program.Log($"[import] {t}: {rowTotal} 行 新增 {ins} / 更新 {upd} / 跳过 {skip}，{swTable.ElapsedMilliseconds}ms");
            if (skip > 0) warnings.Add($"{t}: 跳过 {skip} 行（没有 id）");
        }
        if (dp > 0) warnings.Add($"有 {dp} 条 DPAPI 口令已被清空，相关环境/库需要重新录入口令。");
        Audit(cn, s.User.Username, "auditImport", replace ? "覆盖导入" : "合并导入", string.Join("、", present));
        return new { ok = true, replaced = replace, inserted, updated, warnings };
    }

    public sealed class ImportJob
    {
        public string State = "running", Table = "", Message = "准备中…";
        public int Done, Total;
        public object? Result;
        public DateTime StartAt = DateTime.Now;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImportJob> ImportJobs = new();

    public sealed class ExecProgress
    {
        public bool Running = true;
        public string State = "running", Db = "", Last = "", Error = "";
        public int DbIndex, DbTotal, Seq, StmtTotal;
        public DateTime Start = DateTime.Now;
        /// <summary>真正的“有进展”时间：完成一条语句 / 开始一个库才更新。心跳（updated_at）不算，
        /// 否则连接卡死时心跳还在跳，看门狗永远不触发。</summary>
        public DateTime LastProgressAt = DateTime.Now;
        public object? Result;
    }
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ExecProgress> ExecJobs = new();
    /// <summary>正在执行的单子 → 取消开关：看门狗超时后真正停下后续库，而不是只标状态。</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> ExecAborts = new();

    /// <summary>启动执行（后台跑、立刻返回）：长脚本 × 多库会跑很久，同步等既看不到进度、
    /// 又会被界面/桥的超时打断。进度用 request/executeStatus 轮询。</summary>
    public object ExecuteStart(Session s, string id, bool dryRun, bool stopOnError, int parallel)
    {
        // 同一张单子不允许并发执行：看门狗超时后旧线程可能还挂着，这时再点重试
        // 会变成两个线程同时对同一批库下手（互等锁 / 重复执行）。
        if (ExecJobs.TryGetValue(id ?? "", out var prev) && prev.Running
            && (DateTime.Now - prev.Start).TotalSeconds < EnvInt("SCR_EXEC_TIMEOUT_SECONDS", 600) + 120)
            throw new InvalidOperationException("这张单子正在执行中，请等它结束（或让管理员在详情页「重置卡住的执行」）后再试");
        var pg = new ExecProgress();
        ExecJobs[id] = pg;
        Task.Run(() =>
        {
            try
            {
                pg.Result = Execute(s, id, dryRun, stopOnError, parallel);
                pg.State = "done";
            }
            catch (Exception ex)
            {
                pg.State = "error"; pg.Error = ex.Message.Split('\n')[0];
                Program.Log("[exec] " + id + " 异常中止：" + ex);
                // 兜底：异常把执行线程打断时，单据不能停在「执行中」等 10 分钟自愈
                try
                {
                    using var cn2 = Store.Open();
                    string note = Clip("执行异常中止：" + ex.Message);
                    AuditStore.Exec(cn2, "update scr_request set status='failed', exec_result=@er, updated_at=@ua where id=@id and status='running'",
                        ("@er", note), ("@ua", Now()), ("@id", id));
                    AddAction(cn2, id, "execute_error", s, "", note);
                }
                catch (Exception ex2) { Console.Error.WriteLine("[exec] 兜底标失败也失败了: " + ex2.Message.Split('\n')[0]); }
                Console.Error.WriteLine("[exec] " + pg.Error);
            }
            finally { pg.Running = false; }
        });
        return new { ok = true, started = true };
    }

    public object ExecuteStatus(Session s, string id)
    {
        if (!ExecJobs.TryGetValue(id ?? "", out var pg))
            return new { running = false, state = "idle", db = "", dbIndex = 0, dbTotal = 0, seq = 0, stmtTotal = 0,
                         last = "", elapsedSec = 0, error = "", result = (object?)null };
        return new
        {
            running = pg.Running, state = pg.State, db = pg.Db,
            dbIndex = pg.DbIndex, dbTotal = pg.DbTotal, seq = pg.Seq, stmtTotal = pg.StmtTotal,
            last = pg.Last, elapsedSec = (int)(DateTime.Now - pg.Start).TotalSeconds, error = pg.Error, result = pg.Result,
        };
    }

    /// <summary>启动导入（后台跑，立刻返回 jobId）：桥对单次 RPC 有 120 秒上限，
    /// 100MB+ 的备份同步导必然超时。进度用 audit/importStatus 轮询。</summary>
    public object AuditImportStart(Session s, string text, bool replace, string path = "")
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("只有管理员可以导入审核库");
        string jobId = Guid.NewGuid().ToString("N").Substring(0, 12);
        var job = new ImportJob();
        ImportJobs[jobId] = job;
        foreach (var k in ImportJobs.Keys)          // 清理 1 小时前的旧任务
            if ((DateTime.Now - ImportJobs[k].StartAt).TotalHours > 1) ImportJobs.TryRemove(k, out _);
        Task.Run(() =>
        {
            try
            {
                job.Result = AuditImport(s, text, replace, true, true, path,
                    (t, done, total) => { job.Table = t; job.Done = done; job.Total = total; });
                job.State = "done"; job.Message = "完成";
            }
            catch (Exception ex)
            {
                job.State = "error"; job.Message = ex.Message.Split('\n')[0];
                Console.Error.WriteLine("[import] " + job.Message);
            }
        });
        return new { ok = true, jobId };
    }

    public object AuditImportStatus(Session s, string jobId)
    {
        if (!ImportJobs.TryGetValue(jobId ?? "", out var job)) throw new InvalidOperationException("找不到这个导入任务（可能已过期）");
        return new
        {
            state = job.State, table = job.Table, done = job.Done, total = job.Total,
            message = job.Message, result = job.Result,
            elapsedSec = (int)(DateTime.Now - job.StartAt).TotalSeconds,
        };
    }

    /* ================= 数据备份 / 数据清理 / 索引维护（管理员） ================= */

    /// <summary>固定表清单：可「按时间列备份后清理」的审核库表（表名 → 时间列）。</summary>
    static readonly (string Table, string DateColumn)[] PurgeTableDefs =
    {
        ("scr_exec_log", "at"), ("scr_action", "at"), ("scr_request", "created_at"),
        ("scr_rollout", "created_at"), ("scr_audit", "at"),
    };

    /// <summary>只允许字母数字下划线：表名会拼进 DDL，绝不能带引号/空格。</summary>
    static bool SafeName(string? n)
        => !string.IsNullOrWhiteSpace(n) && System.Text.RegularExpressions.Regex.IsMatch(n, "^[A-Za-z0-9_]+$");

    /// <summary>审核库里所有以 scr_ 开头的表（MySQL 走 information_schema，SQLite 走 sqlite_master）。</summary>
    static List<string> ScrTables(System.Data.Common.DbConnection cn, bool isMySql, string dbName)
    {
        var list = new List<string>();
        if (isMySql)
        {
            foreach (var r in AuditStore.Query(cn,
                "select table_name as name from information_schema.tables where table_schema=@d and table_name like 'scr\\_%' order by table_name",
                ("@d", dbName)))
                list.Add(AuditStore.S(r, "name"));
        }
        else
        {
            foreach (var r in AuditStore.Query(cn, "select name from sqlite_master where type='table' order by name"))
            {
                var n = AuditStore.S(r, "name");
                if (n.StartsWith("scr_", StringComparison.OrdinalIgnoreCase)) list.Add(n);
            }
        }
        return list.Where(x => SafeName(x)).ToList();
    }

    static bool TableExists(System.Data.Common.DbConnection cn, string table, bool isMySql, string dbName)
    {
        if (!SafeName(table)) return false;
        if (isMySql)
            return Convert.ToInt32(AuditStore.Scalar(cn,
                "select count(*) from information_schema.tables where table_schema=@d and table_name=@t",
                ("@d", dbName), ("@t", table)) ?? 0) > 0;
        return Convert.ToInt32(AuditStore.Scalar(cn,
            "select count(*) from sqlite_master where type='table' and name=@t", ("@t", table)) ?? 0) > 0;
    }

    /// <summary>匿名对象取属性（CheckSchema 返回匿名类型，只能反射读）。</summary>
    static object? PropOf(object? o, string name) => o?.GetType().GetProperty(name)?.GetValue(o);

    /// <summary>备份面板：可清理表的行数/最早时间 + 已存在的备份表清单。</summary>
    public object BackupTables(Session s)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        bool isMySql = Store.IsMySql;
        string dbName = Store.Cfg.Database ?? "";
        var tables = new List<object>();
        foreach (var (t, col) in PurgeTableDefs)
        {
            long rows = 0; string oldest = ""; string err = "";
            try
            {
                rows = Convert.ToInt64(AuditStore.Scalar(cn, "select count(*) from " + t) ?? 0L);
                var mn = AuditStore.Scalar(cn, "select min(" + col + ") from " + t);
                oldest = mn is DateTime dt ? dt.ToString("yyyy-MM-dd HH:mm:ss") : (Convert.ToString(mn) ?? "");
            }
            catch (Exception ex) { err = ex.Message.Split('\n')[0]; }   // 老库没有这张表：照样列出来，标个错
            tables.Add(new { table = t, dateColumn = col, rows, oldest, error = err });
        }
        var backups = new List<object>();
        foreach (var n in ScrTables(cn, isMySql, dbName))
        {
            // 备份表命名：<原表>_<yyyyMMdd>_<yyyyMMdd>[_hhmmss] 或 <原表>_bak_xxx
            if (!(n.Contains("_202", StringComparison.Ordinal) || n.Contains("_bak_", StringComparison.OrdinalIgnoreCase)))
                continue;
            long rows = -1;
            try { rows = Convert.ToInt64(AuditStore.Scalar(cn, "select count(*) from " + n) ?? 0L); } catch { }
            backups.Add(new { table = n, rows });
        }
        return new { provider = isMySql ? "mysql" : "sqlite", database = dbName, tables, backups };
    }

    public sealed class PurgeJob
    {
        public string State = "running", Table = "", Message = "准备中…";
        public int Done, Total;
        public object? Result;
        public DateTime StartAt = DateTime.Now;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PurgeJob> PurgeJobs = new();

    /// <summary>启动「按保留月数备份后删除」（后台跑，立刻返回 jobId）：几十万行删起来几分钟，
    /// 同步等必然撞上桥的 120 秒上限。进度用 backup/purgeStatus 轮询。</summary>
    public object PurgeStart(Session s, List<string>? tables, int months, bool dryRun)
    {
        RequireAdmin(s);
        if (months <= 0) months = 12;
        if (months > 600) months = 600;
        var known = PurgeTableDefs.Select(x => x.Table).ToList();
        var picked = (tables ?? new List<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t) && known.Any(k => k.Equals(t, StringComparison.OrdinalIgnoreCase)))
            .Select(t => known.First(k => k.Equals(t, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (picked.Count == 0) throw new InvalidOperationException("请至少勾选一张要清理的表");
        string jobId = Guid.NewGuid().ToString("N").Substring(0, 12);
        var job = new PurgeJob { Total = picked.Count };
        PurgeJobs[jobId] = job;
        foreach (var k in PurgeJobs.Keys)          // 清理 6 小时前的旧任务
            if ((DateTime.Now - PurgeJobs[k].StartAt).TotalHours > 6) PurgeJobs.TryRemove(k, out _);
        Task.Run(() =>
        {
            try
            {
                using var cn = Store.Open();
                bool isMySql = Store.IsMySql;
                string dbName = Store.Cfg.Database ?? "";
                string cutoff = DateTime.Now.AddMonths(-months).ToString("yyyy-MM-dd HH:mm:ss");
                var results = new List<object>();
                long delTotal = 0;
                int i = 0;
                foreach (var t in picked)
                {
                    string col = PurgeTableDefs.First(x => x.Table.Equals(t, StringComparison.OrdinalIgnoreCase)).DateColumn;
                    job.Table = t;
                    job.Message = dryRun ? $"统计 {t} …" : $"备份并清理 {t} …";
                    long affected = 0; string bak = ""; string err = "";
                    try
                    {
                        affected = Convert.ToInt64(AuditStore.Scalar(cn,
                            "select count(*) from " + t + " where " + col + " < @cutoff", ("@cutoff", cutoff)) ?? 0L);
                        if (!dryRun && affected > 0)
                        {
                            string stamp = DateTime.Now.ToString("yyyyMMdd");
                            bak = t + "_" + stamp + "_" + stamp;
                            if (TableExists(cn, bak, isMySql, dbName))
                                bak = bak + "_" + DateTime.Now.ToString("HHmmss");
                            for (int k = 1; TableExists(cn, bak, isMySql, dbName) && k <= 60; k++)
                                bak = t + "_" + stamp + "_" + stamp + "_" + DateTime.Now.ToString("HHmmss") + "_" + k;
                            job.Message = $"备份 {t} → {bak}（{affected} 行）…";
                            try
                            {
                                AuditStore.Exec(cn,
                                    "create table " + bak + " as select * from " + t + " where " + col + " < @cutoff",
                                    ("@cutoff", cutoff));
                            }
                            catch (Exception ex0)
                            {
                                // 个别 MySQL/驱动组合不接受 DDL 里的参数占位符：退回字面量（cutoff 全是服务端生成的数字，无注入面）
                                Console.Error.WriteLine("[backup] create with param failed, retry literal: " + ex0.Message.Split('\n')[0]);
                                AuditStore.Exec(cn,
                                    "create table " + bak + " as select * from " + t + " where " + col + " < '" + cutoff + "'");
                            }
                            job.Message = $"删除 {t} 中 {affected} 行 …";
                            AuditStore.Exec(cn,
                                "delete from " + t + " where " + col + " < @cutoff", ("@cutoff", cutoff));
                        }
                    }
                    catch (Exception ex) { err = ex.Message.Split('\n')[0]; bak = ""; }
                    if (err == "") delTotal += affected;
                    results.Add(new { table = t, dateColumn = col, rows = err == "" ? affected : 0, backupTable = bak, error = err });
                    i++; job.Done = i;
                }
                job.Result = new { ok = true, dryRun, months, cutoff, tables = results };
                job.State = "done";
                job.Message = dryRun
                    ? $"预览完成：{picked.Count} 张表，可清理 {delTotal} 行"
                    : $"完成：{picked.Count} 张表，共删除 {delTotal} 行";
                if (!dryRun)
                {
                    try { Audit(cn, s.User.Username, "dataPurge", string.Join("、", picked), $"清理 {cutoff} 之前的数据（保留 {months} 个月）"); }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                job.State = "error";
                job.Message = ex.Message.Split('\n')[0];
                Console.Error.WriteLine("[purge] " + job.Message);
            }
        });
        return new { ok = true, jobId };
    }

    public object PurgeStatus(Session s, string jobId)
    {
        RequireAdmin(s);
        if (!PurgeJobs.TryGetValue(jobId ?? "", out var job)) throw new InvalidOperationException("找不到这个清理任务（可能已过期）");
        return new
        {
            state = job.State, table = job.Table, done = job.Done, total = job.Total,
            message = job.Message, result = job.Result,
            elapsedSec = (int)(DateTime.Now - job.StartAt).TotalSeconds,
        };
    }

    /// <summary>索引检查：结构自检里的索引差异 + 每张 scr_* 表实际建了哪些索引。</summary>
    public object IndexCheck(Session s)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        bool isMySql = Store.IsMySql;
        string dbName = Store.Cfg.Database ?? "";
        var report = Store.CheckSchema(cn, isMySql, dbName);
        int indexIssues = 0;
        try { indexIssues = Convert.ToInt32(PropOf(report, "indexIssues") ?? 0); } catch { }
        var detail = PropOf(report, "indexIssuesDetail") ?? new List<object>();
        var plan = new List<string>();
        if (PropOf(report, "plan") is System.Collections.IEnumerable en)
            foreach (var x in en) if (x != null) plan.Add(x.ToString() ?? "");
        var idx = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
        if (isMySql)
        {
            foreach (var r in AuditStore.Query(cn,
                "select table_name as t, index_name as n, group_concat(column_name order by seq_in_index) as c " +
                "from information_schema.statistics where table_schema=@d group by table_name, index_name", ("@d", dbName)))
            {
                var t = AuditStore.S(r, "t");
                if (!idx.TryGetValue(t, out var l)) { l = new List<object>(); idx[t] = l; }
                l.Add(new { name = AuditStore.S(r, "n"), columns = AuditStore.S(r, "c") });
            }
        }
        else
        {
            foreach (var r in AuditStore.Query(cn, "select name, tbl_name from sqlite_master where type='index'"))
            {
                var nm = AuditStore.S(r, "name");
                var t = AuditStore.S(r, "tbl_name");
                if (string.IsNullOrWhiteSpace(nm) || nm.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) continue;
                var cols = new List<string>();
                if (SafeName(nm))
                {
                    try { foreach (var c in AuditStore.Query(cn, "pragma index_info(" + nm + ")")) cols.Add(AuditStore.S(c, "name")); }
                    catch { }
                }
                if (!idx.TryGetValue(t, out var l)) { l = new List<object>(); idx[t] = l; }
                l.Add(new { name = nm, columns = string.Join(",", cols) });
            }
        }
        var tables = new List<object>();
        foreach (var t in ScrTables(cn, isMySql, dbName))
        {
            var list = idx.TryGetValue(t, out var l2) ? l2 : new List<object>();
            tables.Add(new { table = t, indexCount = list.Count, indexes = list });
        }
        return new { provider = isMySql ? "mysql" : "sqlite", database = dbName, indexIssues, indexIssuesDetail = detail, plan, tables };
    }

    /// <summary>索引重建/优化（管理员）：MySQL 逐表 optimize table（失败只记录，不中断）；SQLite 一条 reindex。</summary>
    public object IndexOptimize(Session s, bool dryRun)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        bool isMySql = Store.IsMySql;
        string dbName = Store.Cfg.Database ?? "";
        var tables = ScrTables(cn, isMySql, dbName);
        var sqls = isMySql ? tables.Select(t => "optimize table " + t).ToList() : new List<string> { "reindex" };
        if (dryRun)
            return new { ok = true, dryRun = true, provider = isMySql ? "mysql" : "sqlite", database = dbName, statements = sqls, applied = new List<object>() };
        var applied = new List<object>();
        foreach (var sql in sqls)
        {
            try
            {
                if (isMySql)
                {
                    // optimize table 会回结果集：用 Query 读 Msg_type/Msg_text，不能走 ExecuteNonQuery
                    var rows = AuditStore.Query(cn, sql);
                    string msg = string.Join("；", rows.Select(r => AuditStore.S(r, "Msg_text")).Where(x => x != ""));
                    bool bad = rows.Any(r => AuditStore.S(r, "Msg_type").Equals("error", StringComparison.OrdinalIgnoreCase));
                    applied.Add(new { sql, ok = !bad, note = msg, error = bad ? msg : "" });
                }
                else
                {
                    AuditStore.Exec(cn, sql);
                    applied.Add(new { sql, ok = true, note = "reindex 完成", error = "" });
                }
            }
            catch (Exception ex)
            {
                string e = ex.Message.Split('\n')[0];
                Console.Error.WriteLine("[index] " + sql + " -> " + e);
                applied.Add(new { sql, ok = false, note = "", error = e });
            }
        }
        int okN = applied.Count(x => (bool)PropOf(x, "ok")!);
        try { Audit(cn, s.User.Username, "indexOptimize", dbName, $"{sqls.Count} 条优化语句，成功 {okN} 条"); } catch { }
        return new { ok = true, dryRun = false, provider = isMySql ? "mysql" : "sqlite", database = dbName, statements = sqls, applied };
    }

    /* ================= 流程申请配置（名称 + 模块 + 有顺序的环境链） ================= */

    /// <summary>老审核库没有 scr_pipeline.module_codes：第一次用到时自动补列（MySQL/SQLite 都支持 add column）。</summary>
    static void EnsurePipelineColumns(System.Data.Common.DbConnection cn, bool isMySql, string dbName)
    {
        try
        {
            var cols = AuditStore.ColumnsOf(cn, "scr_pipeline", isMySql, dbName);
            if (!cols.Any(c => string.Equals(c, "module_codes", StringComparison.OrdinalIgnoreCase)))
            {
                AuditStore.Exec(cn, "alter table scr_pipeline add column module_codes text");
                Console.Error.WriteLine("[migrate] added scr_pipeline.module_codes");
            }
            if (!cols.Any(c => string.Equals(c, "sort_no", StringComparison.OrdinalIgnoreCase)))
            {
                AuditStore.Exec(cn, "alter table scr_pipeline add column sort_no int default 100");
                Console.Error.WriteLine("[migrate] added scr_pipeline.sort_no");
            }
            try   // 顺带保证 scr_rollout.source（区分 批量申请 / 流程批量申请）
            {
                var rc = AuditStore.ColumnsOf(cn, "scr_rollout", isMySql, dbName);
                if (!rc.Any(c => string.Equals(c, "source", StringComparison.OrdinalIgnoreCase)))
                {
                    AuditStore.Exec(cn, "alter table scr_rollout add column source varchar(16) default ''");
                    Console.Error.WriteLine("[migrate] added scr_rollout.source");
                }
            }
            catch (Exception ex0) { Console.Error.WriteLine("[migrate] scr_rollout.source: " + ex0.Message.Split('\n')[0]); }
        }
        catch (Exception ex) { Console.Error.WriteLine("[migrate] scr_pipeline.module_codes: " + ex.Message.Split('\n')[0]); }
    }

    public List<object> Pipelines(Session s, bool includeDisabled = false)
    {
        using var cn = Store.Open();
        EnsurePipelineColumns(cn, Store.Cfg.Provider == "mysql", Store.Cfg.Database ?? "");
        var envs = AuditStore.Query(cn, "select id, code, name from scr_env");
        var envMap = envs.ToDictionary(x => AuditStore.S(x, "id"), x => new
        {
            code = AuditStore.S(x, "code"), name = AuditStore.S(x, "name"),
        });
        var rows = AuditStore.Query(cn, "select * from scr_pipeline" + (includeDisabled || HasRole(s, Roles.Admin) ? "" : " where enabled=1")
            + " order by sort_no, created_at desc");
        var list = new List<object>();
        foreach (var r in rows)
        {
            var ids = ParseList(AuditStore.S(r, "env_ids"));
            list.Add(new
            {
                id = AuditStore.S(r, "id"), name = AuditStore.S(r, "name"),
                moduleCode = AuditStore.S(r, "module_code"), moduleName = AuditStore.S(r, "module_name"),
                moduleCodes = ParseList(AuditStore.S(r, "module_codes")) is { Count: > 0 } mc2 ? mc2 : new List<string> { AuditStore.S(r, "module_code") },
                envIds = ids,
                envChain = ids.Select(x => envMap.TryGetValue(x, out var e) ? e.code : "?").ToList(),
                envNames = ids.Select(x => envMap.TryGetValue(x, out var e) ? (string.IsNullOrWhiteSpace(e.name) ? e.code : e.name) : "?").ToList(),
                enabled = AuditStore.I(r, "enabled"), remark = AuditStore.S(r, "remark"),
                sortNo = AuditStore.I(r, "sort_no"),
                createdAt = AuditStore.S(r, "created_at"), createdBy = AuditStore.S(r, "created_by"),
            });
        }
        return list;
    }

    public object SavePipeline(Session s, string id, string name, string moduleCode, string moduleName,
                               List<string> envIds, bool enabled, string remark, List<string>? moduleCodes = null,
                               int sortNo = 100)
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("只有管理员可以维护流程申请配置");
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("流程名称不能为空");
        var mods = (moduleCodes ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (mods.Count == 0 && !string.IsNullOrWhiteSpace(moduleCode)) mods.Add(moduleCode);
        if (mods.Count == 0) throw new InvalidOperationException("请选择流程对应的模块（可多选）");
        moduleCode = mods[0];
        if (envIds == null || envIds.Count == 0) throw new InvalidOperationException("请按执行顺序选择环境（至少一个）");
        using var cn = Store.Open();
        EnsurePipelineColumns(cn, Store.Cfg.Provider == "mysql", Store.Cfg.Database ?? "");
        var known = AuditStore.Query(cn, "select id from scr_env").Select(x => AuditStore.S(x, "id")).ToHashSet();
        foreach (var e in envIds)
            if (!known.Contains(e)) throw new InvalidOperationException("环境不存在或已被删除：" + e);
        string now = Now();
        if (string.IsNullOrWhiteSpace(id))
        {
            id = AuditStore.NewId("p");
            AuditStore.Exec(cn,
                @"insert into scr_pipeline (id, name, module_code, module_codes, module_name, env_ids, enabled, remark, sort_no, created_at, created_by)
                  values (@id, @n, @mc, @mcs, @mn, @ej, @en, @rm, @sn, @ca, @cb)",
                ("@id", id), ("@n", name), ("@mc", moduleCode), ("@mcs", JsonList(mods)), ("@mn", moduleName ?? ""),
                ("@ej", JsonList(envIds)), ("@en", enabled ? 1 : 0), ("@rm", Clip(remark ?? "")), ("@sn", sortNo), ("@ca", now), ("@cb", s.User.Username));
        }
        else
        {
            if (AuditStore.Query(cn, "select id from scr_pipeline where id=@id", ("@id", id)).Count == 0)
                throw new InvalidOperationException("流程配置不存在：" + id);
            AuditStore.Exec(cn,
                @"update scr_pipeline set name=@n, module_code=@mc, module_codes=@mcs, module_name=@mn, env_ids=@ej, enabled=@en, remark=@rm, sort_no=@sn where id=@id",
                ("@n", name), ("@mc", moduleCode), ("@mcs", JsonList(mods)), ("@mn", moduleName ?? ""), ("@ej", JsonList(envIds)),
                ("@en", enabled ? 1 : 0), ("@rm", Clip(remark ?? "")), ("@sn", sortNo), ("@id", id));
        }
        Audit(cn, s.User.Username, "pipelineSave", name, string.Join(" → ", envIds) + " / " + moduleCode);
        return new { ok = true, id };
    }

    public object DeletePipeline(Session s, string id)
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("只有管理员可以删除流程申请配置");
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select name from scr_pipeline where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("流程配置不存在");
        AuditStore.Exec(cn, "delete from scr_pipeline where id=@id", ("@id", id));
        Audit(cn, s.User.Username, "pipelineDelete", AuditStore.S(rows[0], "name"), "");
        return new { ok = true };
    }

    /* ================= 批量申请（环境链：同一脚本逐环境审批+执行） ================= */

    string NextRolloutNo(System.Data.Common.DbConnection cn)
    {
        string day = DateTime.Now.ToString("yyyyMMdd");
        var o = AuditStore.Scalar(cn, "select count(*) from scr_rollout where rollout_no like @p", ("@p", "SCRB-" + day + "-%"));
        int n = o == null ? 0 : Convert.ToInt32(o);
        return $"SCRB-{day}-{(n + 1):000}";
    }

    /// <summary>批量申请前的逐环境校验：每个环境按模块取库集合，并各自给出策略结论。</summary>
    public object CheckRollout(Session s, List<string> envIds, string moduleCode, string sql,
                               Dictionary<string, EnvPick>? envModules = null)
    {
        var a = SqlScript.Analyze(sql);
        using var cn = Store.Open();
        var flowRows = FlowRows(cn);
        var per = new List<object>();
        foreach (var id in envIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
        {
            var env = LoadEnv(cn, id);
            EnvPick? pick = null;
            if (envModules != null) envModules.TryGetValue(id, out pick);
            string mod = pick != null && !string.IsNullOrWhiteSpace(pick.Module) ? pick.Module.Trim() : moduleCode.Trim();
            var allOfModule = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and module_code=@m and enabled=1 order by shard, db_name",
                ("@e", env.Id), ("@m", mod)).Select(MapEnvDb).ToList();
            var dbs = allOfModule;
            var pickedNames = new List<string>();
            if (pick != null && pick.DbNames.Count > 0)
            {
                var want = new HashSet<string>(pick.DbNames, StringComparer.OrdinalIgnoreCase);
                dbs = allOfModule.Where(x => want.Contains(x.DbName)).ToList();
                pickedNames = allOfModule.Where(x => !want.Contains(x.DbName)).Select(x => x.DbName).ToList();   // 该模块里没被选中的库
            }
            var blocked = env.Enabled ? SqlScript.CheckPolicy(a, env.AllowDdl, env.AllowDml, env.ForbidPatterns)
                                      : new List<string> { "环境已停用" };
            FlowSnapshot? preview = null;
            FlowDto? ef = null;
            if (dbs.Count > 0)
            {
                try { preview = CaptureFlow(cn, env, mod, dbs.Select(d => d.DbName).ToList()); ef = SnapshotFlow(preview); }
                catch (InvalidOperationException ex) { blocked.Add(ex.Message); }
            }
            int pickedCount = pick != null && pick.DbNames.Count > 0 ? dbs.Count : allOfModule.Count;
            bool skipThis = false; string skipReason = "";
            if (string.IsNullOrWhiteSpace(mod)) blocked.Add("该环境还没选模块");
            else if (dbs.Count == 0)
            {
                if (pick != null && pick.DbNames.Count > 0)
                    blocked.Add($"所选库不属于模块「{mod}」或已停用：{string.Join("、", pick.DbNames)}");
                else { skipThis = true; skipReason = $"该环境没有模块「{mod}」的库，提交时会跳过"; }
            }
            per.Add(new
            {
                envId = env.Id, code = env.Code, name = env.Name, level = env.Level, moduleCode = mod,
                allDbs = allOfModule.Select(x => x.DbName), pickedCount, moduleDbCount = allOfModule.Count,
                flowName = ef == null ? "" : $"{ef.Name}（{ef.FlowNo}）",
                flowFrom = preview?.Source ?? "invalid",
                requiredApprovals = ef != null ? ef.RequiredVotes : env.RequiredApprovals, executorRequired = env.ExecutorRequired,
                connection = env.ConnName, databases = dbs.Select(x => x.DbName),
                skipped = skipThis, skipReason,
                blocked,
            });
        }
        return new
        {
            changeType = a.ChangeType, risk = a.Risk, statementCount = a.StatementCount, warnings = a.Warnings,
            issues = a.Issues.Select(i => new { seq = i.Seq, level = i.Level, message = i.Message }),
            errorCount = a.Issues.Count(i => i.Level == "error"),
            moduleCode, envs = per,
            skippedCount = per.Count(x => (bool)(x.GetType().GetProperty("skipped")?.GetValue(x) ?? false)),
            statements = a.Statements.Select(x => new { seq = x.Seq, type = x.Type, kind = x.Kind, target = x.Target, preview = x.Preview, flags = x.Flags }),
        };
    }

    public object CreateRollout(Session s, string title, List<string> envIds, string moduleCode, List<string> tables,
                                string sql, string rollbackSql, string reason, bool submit,
                                Dictionary<string, EnvPick>? envModules = null, string source = "batch", bool splitByModule = false)
    {
        if (!HasRole(s, Roles.Requester) && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("当前账号没有「申请人」角色");
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("变更任务名称不能为空：请写清因为什么原因要修改数据库（需求号/缺陷号 + 一句话原因）");
        title = title.Trim();
        if (string.IsNullOrWhiteSpace(sql)) throw new InvalidOperationException("SQL 脚本为空");
        RequireScriptSize(sql, rollbackSql);
        var ids = envIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (ids.Count == 0) throw new InvalidOperationException("请按执行顺序点选目标环境（至少一个）");
        if (string.IsNullOrWhiteSpace(moduleCode) && (envModules == null || envModules.Count == 0))
            throw new InvalidOperationException("请为每个环境选择模块");
        var a = SqlScript.Analyze(sql);
        RequireSyntax(a);
        using var cn = Store.Open();
        EnsurePipelineColumns(cn, Store.Cfg.Provider == "mysql", Store.Cfg.Database ?? "");

        // 每个环境可以选各自的模块（一个环境多个数据源时，模块决定打哪个库）
        string ModuleOf(string envId) =>
            envModules != null && envModules.TryGetValue(envId, out var pick) && !string.IsNullOrWhiteSpace(pick.Module) ? pick.Module.Trim() : moduleCode.Trim();

        var plan = new List<(EnvDto Env, string Module, List<string> Dbs)>();
        var problems = new List<string>();
        var skippedEnvs = new List<object>();   // 该环境没有这个模块的库 → 跳过，不影响其它环境
        foreach (var id in ids)
        {
            var env = LoadEnv(cn, id);
            string mod = ModuleOf(id);
            if (string.IsNullOrWhiteSpace(mod)) { problems.Add($"{env.Code} 还没选模块"); plan.Add((env, "", new List<string>())); continue; }
            // 一条流程可以配多个模块（"dept,card"）：默认取并集仍是一张子单；
                // splitByModule=true → 每个模块单独一张子单（跨模块单次申请走这条路：各自审批、各自执行）
                var mods = SplitModules(mod);
                var dbsOfModule = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in mods)
                    dbsOfModule[m] = AuditStore.Query(cn,
                        "select * from scr_env_db where env_id=@e and module_code=@m and enabled=1 order by shard, db_name",
                        ("@e", env.Id), ("@m", m)).Select(MapEnvDb).Select(x => x.DbName)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var moduleDbs = dbsOfModule.Values.SelectMany(x => x).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                EnvPick? pick = null;
                if (envModules != null) envModules.TryGetValue(id, out pick);
                var wanted = pick != null && pick.DbNames.Count > 0
                    ? new HashSet<string>(pick.DbNames, StringComparer.OrdinalIgnoreCase) : null;
                if (wanted != null)
                {
                    var notMine = pick!.DbNames.Where(x => !moduleDbs.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
                    if (notMine.Count > 0) problems.Add($"{env.Code} 所选库不属于模块「{mod}」或已停用：{string.Join("、", notMine)}");
                }
                if (!env.Enabled) problems.Add($"{env.Code} 环境已停用");

                var emit = new List<(string Module, List<string> Dbs)>();
                if (splitByModule)
                {
                    foreach (var m in mods)
                    {
                        var md = dbsOfModule[m];
                        if (wanted != null) md = md.Where(x => wanted.Contains(x)).ToList();
                        if (md.Count == 0)
                        {
                            skippedEnvs.Add(new { envId = env.Id, code = env.Code, reason = $"该环境模块「{m}」没有可下发的库，已跳过" });
                            continue;
                        }
                        emit.Add((m, md));
                    }
                    if (emit.Count == 0) continue;
                }
                else
                {
                    var dbs = moduleDbs;
                    if (wanted != null) dbs = moduleDbs.Where(x => wanted.Contains(x)).ToList();
                    if (dbs.Count == 0)
                    {
                        if (pick == null || pick.DbNames.Count == 0)
                        {
                            // 该环境根本没有这个模块（例如 PM 没有 tiac 库）：跳过它，其它环境照常建单
                            skippedEnvs.Add(new { envId = env.Id, code = env.Code, reason = $"该环境没有模块「{mod}」的库，已跳过" });
                            continue;
                        }
                        problems.Add($"{env.Code} 所选库不属于模块「{mod}」或已停用，请重新勾选");
                        continue;
                    }
                    emit.Add((mod, dbs));
                }

                if (emit.Count == 0) continue;
                foreach (var b in SqlScript.CheckPolicy(a, env.AllowDdl, env.AllowDml, env.ForbidPatterns))
                    problems.Add($"{env.Code}：{b}");
                foreach (var (mName, mDbs) in emit)
                    plan.Add((env, mName.Length > 40 ? mName.Substring(0, 40) : mName, mDbs));
        }
        if (plan.Count == 0)
        {
            var why = string.Join("；", skippedEnvs.Select(x => (string)x.GetType().GetProperty("reason")!.GetValue(x)!));
            throw new InvalidOperationException("选中的环境都没有可下发的库，未创建：" + why);
        }
        var scope = ScopeViolations(a, tables);
        if (scope.Count > 0) problems.AddRange(scope.Select(x => "变更范围：" + x));
        if (problems.Count > 0)
            throw new InvalidOperationException("以下环境/范围不接受该脚本，整单未创建：" + string.Join("；", problems.Distinct()));

        // All children are created now; validate every frozen rule before inserting the root.
        var frozenChildren = plan.Select(item => CaptureFlow(cn, item.Env, item.Module, item.Dbs)).ToList();
        var ro = new RolloutRow
        {
            Id = AuditStore.NewId("b"),
            RolloutNo = NextRolloutNo(cn),
            Title = string.IsNullOrWhiteSpace(title) ? FirstLine(a) : title,
            Applicant = s.User.Username,
            Status = "active",
            ChildCount = plan.Count,
            CreatedAt = Now(),
            UpdatedAt = Now(),
        };
        AuditStore.Exec(cn,
            @"insert into scr_rollout (id, rollout_no, title, sql_text, rollback_sql, reason, applicant, status, sql_hash,
                child_count, source, created_at, updated_at, aborted_at)
              values (@id, @no, @ti, @sql, @rb, @rs, @ap, @st, @h, @cc, @sr, @ca, @ca, '')",
            ("@id", ro.Id), ("@no", ro.RolloutNo), ("@ti", ro.Title), ("@sql", sql), ("@rb", rollbackSql ?? ""),
            ("@rs", reason ?? ""), ("@ap", ro.Applicant), ("@st", ro.Status), ("@h", SqlScript.Sha256(sql)),
            ("@cc", ro.ChildCount), ("@sr", source), ("@ca", Now()));

        var children = new List<object>();
        int seq = 0;
        var flowRowsR = FlowRows(cn);
        foreach (var (env, mod, dbs) in plan)
        {
            seq++;
            var flow = EffectiveFlow(cn, flowRowsR, env, mod, dbs);
            int need = flow != null ? flow.RequiredVotes : env.RequiredApprovals;
            var st = InsertRequest(cn, s, env, dbs, mod, flow, need, tables, title, sql, rollbackSql, reason, submit, a, ro.Id, seq, frozenChildren[seq - 1]);
            children.Add(new { id = st.Id, reqNo = st.ReqNo, envId = env.Id, envCode = env.Code, databases = dbs, seq, status = st.Status });
        }
        string chain = string.Join(" → ", plan.Select(x => x.Env.Code));
        string dbLine = string.Join("；", plan.Select(x => $"{x.Env.Code}: {string.Join("/", x.Dbs)}"));
        string moduleLine = string.Join("；", plan.Select(x => $"{x.Env.Code}={x.Module}"));
        AddAction(cn, ro.Id, submit ? "submit" : "draft", s, "", submit ? $"批量申请：{chain}（{moduleLine}）" : $"保存草稿：{chain}");
        Audit(cn, s.User.Username, submit ? "rolloutSubmit" : "rolloutDraft", ro.RolloutNo,
            $"各环境模块 {moduleLine}；{chain}；{dbLine}；范围：{(tables.Count == 0 ? "未限定" : tables.Count + " 张表")}；{a.ChangeType}；风险 {a.Risk}");
        return new
        {
            ok = true, id = ro.Id, rolloutNo = ro.RolloutNo, childCount = plan.Count, children, moduleCode,
            skippedEnvs, skippedCount = skippedEnvs.Count,
            risk = a.Risk, changeType = a.ChangeType, warnings = a.Warnings, status = ro.Status,
        };
    }

    static RolloutRow MapRollout(Dictionary<string, object?> r) => new()
    {
        Id = AuditStore.S(r, "id"),
        RolloutNo = AuditStore.S(r, "rollout_no"),
        Title = AuditStore.S(r, "title"),
        Applicant = AuditStore.S(r, "applicant"),
        Status = AuditStore.S(r, "status"),
        ChildCount = AuditStore.I(r, "child_count"),
        CreatedAt = AuditStore.S(r, "created_at"),
        UpdatedAt = AuditStore.S(r, "updated_at"),
        AbortedAt = AuditStore.S(r, "aborted_at"),
    };

    List<RequestRow> RolloutChildren(System.Data.Common.DbConnection cn, string rolloutId)
        => AuditStore.Query(cn, "select * from scr_request where rollout_id=@r order by rollout_seq", ("@r", rolloutId))
            .Select(MapRequest).ToList();

    static string ProgressOf(List<RequestRow> children)
    {
        string Icon(string status) => status switch
        {
            "executed" => "✔", "failed" => "✖", "rejected" => "✖", "cancelled" => "⊘",
            "running" => "▶", "approved" => "⏳", "pending" => "…", "draft" => "○", _ => "?",
        };
        return string.Join(" → ", children.Select(c => $"{c.EnvCode} {Icon(c.Status)}"));
    }

    static string DerivedStatus(RolloutRow ro, List<RequestRow> children)
    {
        if (ro.Status == "cancelled") return "cancelled";
        if (children.Any(c => c.Status == "failed" || c.Status == "rejected")) return "failed";
        if (children.Count > 0 && children.All(c => c.Status == "executed" || c.Status == "cancelled")) return "completed";
        return "active";
    }

    /// <summary>批量申请列表（服务端分页，默认 100 条/页）。</summary>
    (List<RolloutRow> Rows, int Total, int Page, int Size, int Pages) RolloutQuery(Session s, string scope, string keyword, int page, int pageSize)
    {
        using var cn = Store.Open();
        var sb = new System.Text.StringBuilder("from scr_rollout where 1=1");
        var ps = new List<(string, object?)>();
        bool privileged = HasRole(s, Roles.Admin) || HasRole(s, Roles.Approver) || HasRole(s, Roles.Executor);
        if (scope == "mine" || !privileged) { sb.Append(" and applicant=@me"); ps.Add(("@me", s.User.Username)); }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            sb.Append(" and (title like @kw or rollout_no like @kw or applicant like @kw)");
            ps.Add(("@kw", "%" + keyword + "%"));
        }
        string where = sb.ToString();
        int size = Math.Clamp(pageSize > 0 ? pageSize : 100, 10, 1000);
        int total = Conv(AuditStore.Scalar(cn, "select count(*) " + where, ps.ToArray()));
        int pages = total <= 0 ? 1 : (total + size - 1) / size;
        int pg = Math.Clamp(page <= 0 ? 1 : page, 1, pages);
        var list = AuditStore.Query(cn, "select * " + where + " order by created_at desc"
            + AuditStore.Limit(size, (pg - 1) * size), ps.ToArray()).Select(MapRollout).ToList();
        var labels = LabelsOfNames(cn, list.Select(x => x.Applicant));
        // 子单一次性批量取回（原来每条链查一次 = N+1，50 条链在窄链路上要 19 秒）
        var allKids = new Dictionary<string, List<RequestRow>>(StringComparer.OrdinalIgnoreCase);
        if (list.Count > 0)
        {
            var rps = new List<(string, object?)>();
            var names = new List<string>();
            for (int i = 0; i < list.Count; i++) { names.Add("@ri" + i); rps.Add(("@ri" + i, list[i].Id)); }
            foreach (var k in AuditStore.Query(cn, "select * from scr_request where rollout_id in (" + string.Join(",", names)
                        + ") order by rollout_seq", rps.ToArray()).Select(MapRequest))
            {
                if (!allKids.TryGetValue(k.RolloutId, out var lst)) allKids[k.RolloutId] = lst = new List<RequestRow>();
                lst.Add(k);
            }
        }
        foreach (var ro in list)
        {
            ro.ApplicantLabel = labels.TryGetValue(ro.Applicant, out var al) ? al : ro.Applicant;
            ro.Children = allKids.TryGetValue(ro.Id, out var kk) ? kk : new List<RequestRow>();
            ro.Progress = ProgressOf(ro.Children);
            ro.Status = DerivedStatus(ro, ro.Children);
        }
        return (list, total, pg, size, pages);
    }

    public object RolloutPage(Session s, string scope, string keyword, int page, int pageSize)
    {
        var q = RolloutQuery(s, scope, keyword, page, pageSize);
        return new { rollouts = q.Rows, total = q.Total, page = q.Page, pageSize = q.Size, pages = q.Pages };
    }

    public List<RolloutRow> ListRollouts(Session s, string scope, string keyword, int limit)
        => RolloutQuery(s, scope, keyword, 1, limit > 0 ? limit : 100).Rows;
    public object GetRollout(Session s, string id)
    {
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select * from scr_rollout where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("批量申请单不存在：" + id);
        var ro = MapRollout(rows[0]);
        if (ro.Applicant != s.User.Username && !HasRole(s, Roles.Approver) && !HasRole(s, Roles.Executor) && !HasRole(s, Roles.Admin))
            throw new InvalidOperationException("无权查看该批量申请单");
        ro.Children = RolloutChildren(cn, id);
        ro.Progress = ProgressOf(ro.Children);
        ro.Status = DerivedStatus(ro, ro.Children);
        string sql = AuditStore.S(rows[0], "sql_text");
        var a = SqlScript.Analyze(sql);
        var childInfo = new List<object>();
        // 一次取全子单所需数据（原来每个子单 3 次查询 → 环境链越长越慢）
        var envMap = AuditStore.Query(cn, "select * from scr_env").Select(MapEnv).ToDictionary(x => x.Id, x => x);
        var childIds = ro.Children.Select(c => c.Id).ToList();
        var reqMap = new Dictionary<string, Dictionary<string, object?>>();
        var logCount = new Dictionary<string, int>();
        if (childIds.Count > 0)
        {
            var inList = string.Join(",", childIds.Select((_, i) => "@i" + i));
            var psIn = childIds.Select((cid, i) => ("@i" + i, (object?)cid)).ToArray();
            foreach (var x in AuditStore.Query(cn, "select id, env_id, env_code, status, exec_result, exec_at, exec_by, rollout_id, rollout_seq from scr_request where id in (" + inList + ")", psIn))
                reqMap[AuditStore.S(x, "id")] = x;
            foreach (var x in AuditStore.Query(cn, "select request_id, count(*) as n from scr_exec_log where request_id in (" + inList + ") group by request_id", psIn))
                logCount[AuditStore.S(x, "request_id")] = AuditStore.I(x, "n");
        }
        // 顺序闸门：一趟算出「最早未完成的那一环」，它后面的每一环都被它挡住。
        // （原来每个子单都要把前面所有子单查出来扫一遍，链一长就是 O(n²)：1600 子单 ≈ 6600 次查询 + 上百万行传输）
        var blockedByChild = new Dictionary<string, string?>();
        string? openEnv = null; int openSeq = 0; string openStatus = "";
        foreach (var c in ro.Children.OrderBy(x => x.RolloutSeq))
        {
            blockedByChild[c.Id] = openEnv == null ? null
                : $"批量申请按环境顺序执行：前序环境 {openEnv}（第 {openSeq} 环）当前为 {StatusCn(openStatus)}，请先完成或由管理员跳过该环节";
            if (openEnv == null && c.Status != "executed" && c.Status != "cancelled")
            {
                openEnv = c.EnvCode; openSeq = c.RolloutSeq; openStatus = c.Status;
            }
        }
        var execNames = ro.Children.Select(c => c.ExecBy).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var execLabels = LabelsOfNames(cn, execNames);
        foreach (var c in ro.Children)
        {
            var row = reqMap.TryGetValue(c.Id, out var rr) ? rr : LoadRequest(cn, c.Id);
                int required = AuditStore.I(row, "required_approvals");
                if (required <= 0 && envMap.TryGetValue(c.EnvId, out var ev)) required = ev.RequiredApprovals;
                if (required <= 0) required = 1;
                        childInfo.Add(new
            {
                r = c, requiredApprovals = required,
                execResult = AuditStore.S(row, "exec_result"), execAt = AuditStore.S(row, "exec_at"), execBy = AuditStore.S(row, "exec_by"),
                execByLabel = string.IsNullOrWhiteSpace(AuditStore.S(row, "exec_by")) ? ""
                    : (execLabels.TryGetValue(AuditStore.S(row, "exec_by"), out var ebl2) ? ebl2 : AuditStore.S(row, "exec_by")),
                execLogCount = logCount.TryGetValue(c.Id, out var lc) ? lc : 0,
                blockedBy = blockedByChild.TryGetValue(c.Id, out var bd) ? bd : null,
            });
        }
        var actionRows = AuditStore.Query(cn, "select * from scr_action where request_id=@id order by at", ("@id", id))
            .Select(x => new ActionRow
            {
                Action = AuditStore.S(x, "action"), Actor = AuditStore.S(x, "actor"), Role = AuditStore.S(x, "role"),
                Comment = AuditStore.S(x, "comment"), At = AuditStore.S(x, "at"),
            }).ToList();
        var actorLabels = LabelsOfNames(cn, actionRows.Select(a => a.Actor));
        foreach (var ar in actionRows)
            ar.ActorLabel = actorLabels.TryGetValue(ar.Actor, out var al2) ? al2 : ar.Actor;
        var actions = actionRows;
        return new
        {
            rollout = ro,
            sqlText = sql,
            rollbackSql = AuditStore.S(rows[0], "rollback_sql"),
            sqlHash = AuditStore.S(rows[0], "sql_hash"),
            analysis = new { changeType = a.ChangeType, risk = a.Risk, statementCount = a.StatementCount, warnings = a.Warnings },
            children = childInfo,
            actions,
            canAbort = ro.Status == "active" && (ro.Applicant == s.User.Username || HasRole(s, Roles.Admin)),
            isAdmin = HasRole(s, Roles.Admin),
        };
    }

    /// <summary>撤回整条链：未执行完的子单改为 cancelled（已执行的不动，保留审计）。</summary>
    public object AbortRollout(Session s, string id, string comment)
    {
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn, "select * from scr_rollout where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("批量申请单不存在：" + id);
        var ro = MapRollout(rows[0]);
        if (ro.Applicant != s.User.Username && !HasRole(s, Roles.Admin)) throw new InvalidOperationException("只能撤回自己提交的批量申请单");
        if (ro.Status == "cancelled") throw new InvalidOperationException("该批量申请单已撤回");
        int n = 0;
        foreach (var c in RolloutChildren(cn, id))
        {
            if (c.Status == "draft" || c.Status == "pending" || c.Status == "approved")
            {
                AuditStore.Exec(cn, "update scr_request set status='cancelled', updated_at=@ua where id=@id", ("@ua", Now()), ("@id", c.Id));
                AddAction(cn, c.Id, "cancel", s, "", "批量申请撤回：" + (comment ?? ""));
                n++;
            }
        }
        AuditStore.Exec(cn, "update scr_rollout set status='cancelled', aborted_at=@ta, updated_at=@ua where id=@id",
            ("@ta", Now()), ("@ua", Now()), ("@id", id));
        AddAction(cn, id, "cancel", s, "", $"撤回批量申请（{n} 个未完成环境被取消）：{comment}");
        Audit(cn, s.User.Username, "rolloutAbort", ro.RolloutNo, $"取消 {n} 个子单。{comment}");
        return new { ok = true, cancelled = n, status = "cancelled" };
    }

    /// <summary>管理员跳过某一环（例如 uat 已人工验证，无需再执行），以解除对后序环境的阻塞。</summary>
    public object SkipChild(Session s, string requestId, string comment)
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("需要管理员权限才能跳过环节");
        if (string.IsNullOrWhiteSpace(comment)) throw new InvalidOperationException("跳过必须说明原因");
        using var cn = Store.Open();
        var r = LoadRequest(cn, requestId);
        string rolloutId = AuditStore.S(r, "rollout_id");
        if (string.IsNullOrEmpty(rolloutId)) throw new InvalidOperationException("该申请不在批量申请单内");
        string st = AuditStore.S(r, "status");
        if (st == "executed") throw new InvalidOperationException("已执行的环境不能跳过");
        AuditStore.Exec(cn, "update scr_request set status='cancelled', updated_at=@ua where id=@id", ("@ua", Now()), ("@id", requestId));
        AddAction(cn, requestId, "skip", s, "", "管理员跳过该环节：" + comment);
        Audit(cn, s.User.Username, "rolloutSkip", AuditStore.S(r, "req_no"), "跳过环节（" + AuditStore.S(r, "env_code") + "）：" + comment);
        return new { ok = true, status = "cancelled" };
    }

    /// <summary>环境链顺序闸门：前序环境未成功执行（且未被跳过）时不允许执行。</summary>
    string? ExecutionBlock(System.Data.Common.DbConnection cn, Dictionary<string, object?> r)
    {
        // 各环境独立审批、独立执行：不强制"前序环境必须先执行"，顺序只作展示，不再作为执行闸门
        return null;
        string rolloutId = AuditStore.S(r, "rollout_id");
        if (string.IsNullOrEmpty(rolloutId)) return null;
        int seq = AuditStore.I(r, "rollout_seq");
        var prev = AuditStore.Query(cn, "select * from scr_request where rollout_id=@r and rollout_seq < @s order by rollout_seq",
            ("@r", rolloutId), ("@s", seq));
        foreach (var p in prev)
        {
            string st = AuditStore.S(p, "status");
            if (st == "executed" || st == "cancelled") continue;
            return $"批量申请按环境顺序执行：前序环境 {AuditStore.S(p, "env_code")}（第 {AuditStore.I(p, "rollout_seq")} 环）当前为 {StatusCn(st)}，请先完成或由管理员跳过该环节";
        }
        return null;
    }

    static string StatusCn(string status) => status switch
    {
        "draft" => "草稿", "pending" => "待审批", "approved" => "待执行", "running" => "执行中",
        "executed" => "已执行", "failed" => "执行失败", "rejected" => "已驳回", "cancelled" => "已撤回/跳过", _ => status,
    };

    /// <summary>门户页用的概览：可选用户（不返回口令哈希）与已配置的审批流程。不需要登录，只在审核库可用时返回。</summary>
    public object Overview()
    {
        var empty = new { available = false, users = new List<object>(), flows = new List<object>() };
        if (!Store.ConfigFileExists) return empty;
        try
        {
            using var cn = Store.Open();
            var rows = AuditStore.Query(cn, "select id, username, display_name, roles, enabled from scr_user order by username");
            var users = rows.Where(r => AuditStore.I(r, "enabled") == 1).Select(r => (object)new
            {
                username = AuditStore.S(r, "username"),
                displayName = AuditStore.S(r, "display_name"),
                roles = AuditStore.S(r, "roles").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            }).ToList();
            var flows = FlowRows(cn).Where(f => f.Enabled).Select(f => (object)new
            {
                f.FlowNo, f.Name, f.ApproverNames, f.ExecutorName, f.Rule, f.RequiredVotes,
            }).ToList();
            return new { available = true, userCount = users.Count, users, flows };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[overview] " + ex.Message.Split('\n')[0]);
            return empty;
        }
    }

    /* ================= 级别字典 ================= */

    static readonly string[] DefaultLevels = new[] { "dev", "sit", "psit", "uat", "迁移" };

    /// <summary>
    /// 内置级别落库（幂等）。**只在级别字典为空时补一次默认 5 个**，之后字典归管理员所有（删了就是删了）。
    /// 以前这 5 个是"凭空显示"的（没有 id），于是「管理级别」里的改名/删除全都无效：改名会变成新增、删除假成功后又出现。
    /// 顺带把"环境上已经在用、但还没进字典"的级别也补成真实行，这样它们同样能改名/删除。
    /// </summary>
    void EnsureLevels(System.Data.Common.DbConnection cn)
    {
        try
        {
            var have = AuditStore.Query(cn, "select code from scr_level").Select(x => AuditStore.S(x, "code"))
                .Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var add = new List<(string code, int sort)>();
            void Want(string? code, int sort)
            {
                if (string.IsNullOrWhiteSpace(code) || have.Contains(code!)) return;
                have.Add(code!);            // 边加边记，避免"内置级别"和"环境在用级别"重复插入
                add.Add((code!, sort));
            }
            if (have.Count == 0)
            {
                int i = 90;
                foreach (var d in DefaultLevels) Want(d, i++);
            }
            int j = 100;
            foreach (var lv in AuditStore.Query(cn, "select distinct level from scr_env").Select(x => AuditStore.S(x, "level")))
                Want(lv, j++);
            foreach (var (code, sort) in add)
            {
                AuditStore.Exec(cn, "insert into scr_level (id, code, sort_no, created_at, created_by) values (@id,@c,@s,@a,@b)",
                    ("@id", AuditStore.NewId("v")), ("@c", code), ("@s", sort), ("@a", Now()), ("@b", "system"));
                Console.Error.WriteLine("[level] seeded: " + code);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[level] seed skipped: " + ex.Message.Split('\n')[0]); }
    }

    public List<LevelDto> Levels(Session s)
    {
        using var cn = Store.Open();
        EnsureLevels(cn);
        var used = AuditStore.Query(cn, "select level, count(*) as n from scr_env group by level")
            .ToDictionary(x => AuditStore.S(x, "level"), x => AuditStore.I(x, "n"));
        var rows = AuditStore.Query(cn, "select * from scr_level order by sort_no, code").Select(x => new LevelDto
        {
            Id = AuditStore.S(x, "id"), Code = AuditStore.S(x, "code"), SortNo = AuditStore.I(x, "sort_no"),
            UsedCount = used.TryGetValue(AuditStore.S(x, "code"), out var n) ? n : 0,
        }).ToList();
        return rows.OrderBy(x => x.SortNo).ThenBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>新增/重命名级别；重命名会同步更新所有使用它的环境。</summary>
    public object SaveLevel(Session s, string id, string code, int sortNo)
    {
        RequireAdmin(s);
        code = (code ?? "").Trim();
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("级别名称不能为空");
        using var cn = Store.Open();
        if (string.IsNullOrEmpty(id))
        {
            if (AuditStore.Query(cn, "select id from scr_level where code=@c", ("@c", code)).Count > 0)
                throw new InvalidOperationException("级别已存在：" + code);
            AuditStore.Exec(cn, "insert into scr_level (id, code, sort_no, created_at, created_by) values (@id, @c, @s, @a, @b)",
                ("@id", AuditStore.NewId("v")), ("@c", code), ("@s", sortNo), ("@a", Now()), ("@b", s.User.Username));
            Audit(cn, s.User.Username, "levelCreate", code, "");
            return new { ok = true, renamedEnvs = 0 };
        }
        var rows = AuditStore.Query(cn, "select code from scr_level where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("级别不存在");
        string old = AuditStore.S(rows[0], "code");
        AuditStore.Exec(cn, "update scr_level set code=@c, sort_no=@s where id=@id", ("@c", code), ("@s", sortNo), ("@id", id));
        int renamed = 0;
        if (old != code)
        {
            AuditStore.Exec(cn, "update scr_env set level=@c where level=@o", ("@c", code), ("@o", old));
            var n = AuditStore.Scalar(cn, "select count(*) from scr_env where level=@c", ("@c", code));
            renamed = n == null ? 0 : Convert.ToInt32(n);
        }
        Audit(cn, s.User.Username, "levelUpdate", code, old != code ? $"由 {old} 重命名（同步 {renamed} 个环境）" : "改排序");
        return new { ok = true, renamedEnvs = renamed };
    }

    public object DeleteLevel(Session s, string id, string code)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        string c = (code ?? "").Trim();
        if (!string.IsNullOrEmpty(id))
        {
            var rows = AuditStore.Query(cn, "select code from scr_level where id=@id", ("@id", id));
            if (rows.Count > 0) c = AuditStore.S(rows[0], "code");
        }
        if (string.IsNullOrWhiteSpace(c)) throw new InvalidOperationException("缺少级别名称");
        if (string.IsNullOrEmpty(id))
        {
            var r2 = AuditStore.Query(cn, "select id from scr_level where code=@c", ("@c", c));
            if (r2.Count == 0)
                throw new InvalidOperationException($"级别「{c}」不在级别字典里（可能已被删除），刷新页面后重试");
            id = AuditStore.S(r2[0], "id");
        }
        var used = AuditStore.Scalar(cn, "select count(*) from scr_env where level=@c", ("@c", c));
        int usedN = used == null ? 0 : Convert.ToInt32(used);
        if (usedN > 0) throw new InvalidOperationException($"还有 {usedN} 个环境在用级别「{c}」，请先把这些环境的级别改成别的，再删除");
        AuditStore.Exec(cn, "delete from scr_level where id=@id", ("@id", id));
        Audit(cn, s.User.Username, "levelDelete", c, "");
        return new { ok = true };
    }

    /* ================= 审批流程 ================= */

    /// <summary>
    /// 审批前置门槛：这个审批人必须**已经对当前版本的脚本**做过「检查语法」和「SQL 检核（语法 + 预执行）」，
    /// 且语法检查没有 error（有错说明脚本还跑不了，不该批）。
    /// 判定依据是 scr_action 里 action='check' 且 sql_hash 与当前脚本一致的记录 —— 脚本一旦被改，检核就失效。
    /// </summary>
    static void RequireMyChecks(System.Data.Common.DbConnection cn, string requestId, string curHash, Session s)
    {
        if (HasRole(s, Roles.Admin)) return;   // 管理员代审不强制（免得被卡住），但仍会留痕
        // 检核是“对脚本”的：同一份 hash 的检核，谁做的都算数 —— 只按 actor 过滤会把
        // “同事/管理员已经检核过、我来审批”挡在门外（现场最常见的就是这个）。
        var rows = AuditStore.Query(cn,
            "select comment, sql_hash, actor, at from scr_action where request_id=@id and action='check' order by at desc",
            ("@id", requestId));
        bool syntax = false, dry = false, hashMismatch = false;
        string syntaxErr = "", dryErrNote = "", lastAt = "", lastBy = "";
        foreach (var row in rows)
        {
            string h = AuditStore.S(row, "sql_hash");
            if (!string.Equals(h, curHash ?? "", StringComparison.Ordinal))
            {
                hashMismatch = true;
                if (lastAt.Length == 0) { lastAt = AuditStore.S(row, "at"); lastBy = AuditStore.S(row, "actor"); }
                continue;
            }
            string cm = AuditStore.S(row, "comment");
            bool hasErr = System.Text.RegularExpressions.Regex.IsMatch(cm, @"语法错误\s*(?!0\s*个)\d+");
            // 预执行的错误要单独抓：预执行留痕写的是"SQL 检核：…"，不含"检查语法"四个字，
            // 所以这一步必须放在 if 外面（放进 if 里就永远判不到）。
            if (System.Text.RegularExpressions.Regex.IsMatch(cm, @"预执行发现错误\s*(?!0\s*条)\d+\s*条")) dryErrNote = cm;
            if (cm.Contains("检查语法"))
            {
                syntax = true;
                if (hasErr) syntaxErr = cm;
            }
            if (cm.Contains("预执行")) dry = true;
        }
        var missing = new List<string>();
        if (!syntax) missing.Add("①「检查语法」");
        if (!dry) missing.Add("②「SQL 检核（语法 + 预执行）」");
        if (missing.Count > 0)
        {
            string why = hashMismatch
                ? $"（本单在 {lastAt} 由 {lastBy} 检核过，但之后脚本被改动过，hash 已变，旧检核自动失效 —— 请对当前脚本重新检核）"
                : "（脚本被改动后检核会失效，需要重新检核）";
            throw new InvalidOperationException("审批前必须先完成本单的脚本检核，还缺：" + string.Join(" 和 ", missing) + why);
        }
        if (!string.IsNullOrEmpty(syntaxErr))
            throw new InvalidOperationException("上次语法检查发现错误（" + syntaxErr + "），请先让申请人修正脚本并重新提交，再做检核");
        if (!string.IsNullOrEmpty(dryErrNote))
            throw new InvalidOperationException("上次 SQL 检核（预执行）发现语句在目标库上跑不通（" + dryErrNote
                + "）—— 请先修正脚本、重新提交并重新检核，再批准");
    }

    static int VotesFor(string rule, int approverCount)
        => approverCount <= 0 ? 0 : (string.Equals(rule, "any", StringComparison.OrdinalIgnoreCase) ? 1 : approverCount);

    /// <summary>用户展示名：统一「显示名（用户名）」，显示名空或与用户名相同时只显示用户名。</summary>
    static string UserLabel(string username, string displayName)
        => string.IsNullOrWhiteSpace(username) ? ""
           : (string.IsNullOrWhiteSpace(displayName) || displayName == username ? username : $"{displayName}（{username}）");

    /// <summary>按用户 id 取展示名（查不到就原样返回 id）。</summary>
    static string LabelOfUser(string id, Dictionary<string, Dictionary<string, object?>> users)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        if (!users.TryGetValue(id, out var u)) return id;
        return UserLabel(AuditStore.S(u, "username"), AuditStore.S(u, "display_name"));
    }

    /// <summary>按用户名批量取展示名（一次查询）。</summary>
    static Dictionary<string, string> LabelsOfNames(System.Data.Common.DbConnection cn, IEnumerable<string> names)
    {
        var want = names.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (want.Count == 0) return map;
        var ps = want.Select((x, i) => ("@n" + i, (object?)x)).ToArray();
        foreach (var r in AuditStore.Query(cn, "select username, display_name from scr_user where username in (" +
                    string.Join(",", want.Select((_, i) => "@n" + i)) + ")", ps))
        {
            var un = AuditStore.S(r, "username");
            map[un] = UserLabel(un, AuditStore.S(r, "display_name"));
        }
        foreach (var w in want) if (!map.ContainsKey(w)) map[w] = w;
        return map;
    }

    List<FlowDto> FlowRows(System.Data.Common.DbConnection cn)
    {
        // 审批流 + 被多少环境引用，一条 SQL 搞定（原来两条）
        var rows = AuditStore.Query(cn,
            "select f.*, (select count(*) from scr_env e where e.flow_id = f.id) as used_env," +
            " (select count(*) from scr_env_db d where d.flow_id = f.id) as used_mod from scr_flow f order by f.flow_no, f.name");
        // 只取流程真正引用到的那几个用户（审核库可能上千人，链路上整表拉一次就是几十 KB / 秒级）
        var ids = new HashSet<string>();
        foreach (var r in rows)
        {
            foreach (var aid in ParseList(AuditStore.S(r, "approvers"))) if (!string.IsNullOrWhiteSpace(aid)) ids.Add(aid);
            foreach (var xid in FlowExecutorIds(r)) ids.Add(xid);
        }
        var users = new Dictionary<string, Dictionary<string, object?>>();
        if (ids.Count > 0)
        {
            var list = ids.ToList();
            var ps = list.Select((x, i) => ("@u" + i, (object?)x)).ToArray();
            foreach (var u in AuditStore.Query(cn, "select id, username, display_name from scr_user where id in (" +
                        string.Join(",", list.Select((_, i) => "@u" + i)) + ")", ps))
                users[AuditStore.S(u, "id")] = u;
        }
        return rows.Select(r =>
        {
            var f = new FlowDto
            {
                Id = AuditStore.S(r, "id"), FlowNo = AuditStore.S(r, "flow_no"), Name = AuditStore.S(r, "name"),
                ExecutorId = FlowExecutorIds(r).FirstOrDefault() ?? "", Rule = string.IsNullOrWhiteSpace(AuditStore.S(r, "rule")) ? "all" : AuditStore.S(r, "rule"),
                Enabled = AuditStore.I(r, "enabled") == 1, Remark = AuditStore.S(r, "remark"),
                CreatedAt = AuditStore.S(r, "created_at"), CreatedBy = AuditStore.S(r, "created_by"),
            };
            f.ApproverIds = ParseList(AuditStore.S(r, "approvers"));
            f.ApproverNames = f.ApproverIds.Select(x => LabelOfUser(x, users)).ToList();
            f.ExecutorIds = FlowExecutorIds(r);
            f.ExecutorNames = f.ExecutorIds.Select(x => LabelOfUser(x, users)).ToList();
            f.ExecutorName = f.ExecutorNames.FirstOrDefault() ?? "";
            f.ApproverCount = f.ApproverIds.Count;
            f.RequiredVotes = VotesFor(f.Rule, f.ApproverCount);
            f.UsedByEnv = AuditStore.I(r, "used_env") > 0;
            f.UsedModuleCount = AuditStore.I(r, "used_mod");
            f.UsedByModule = f.UsedModuleCount > 0;
            return f;
        }).ToList();
    }

    public List<FlowDto> Flows(Session s)
    {
        using var cn = Store.Open();
        return FlowRows(cn);
    }

    /// <summary>流程的执行人清单：优先 executors（多选），没有就回落到老字段 executor_id。</summary>
    static List<string> FlowExecutorIds(Dictionary<string, object?> r)
    {
        var ids = ParseList(AuditStore.S(r, "executors")).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (ids.Count == 0)
        {
            string one = AuditStore.S(r, "executor_id");
            if (!string.IsNullOrWhiteSpace(one)) ids.Add(one);
        }
        return ids;
    }

    static FlowDto? FindFlow(List<FlowDto> flows, string id)
        => string.IsNullOrWhiteSpace(id) ? null : flows.FirstOrDefault(f => f.Id == id);

    public object SaveFlow(Session s, FlowDto f)
    {
        RequireAdmin(s);
        f.FlowNo = (f.FlowNo ?? "").Trim();
        f.Name = (f.Name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(f.FlowNo)) throw new InvalidOperationException("流程 id 不能为空");
        if (string.IsNullOrWhiteSpace(f.Name)) throw new InvalidOperationException("流程名称不能为空");
        if (f.ApproverIds.Count == 0) throw new InvalidOperationException("请至少选择一个审批人");
        using var cn = Store.Open();

        var users = AuditStore.Query(cn, "select * from scr_user").ToDictionary(x => AuditStore.S(x, "id"), x => x);
        var missing = f.ApproverIds.Where(x => !users.ContainsKey(x)).ToList();
        if (missing.Count > 0) throw new InvalidOperationException("审批人不存在（可能已被删除）：" + string.Join("、", missing));
        // 执行人支持多选：任一人可执行；老界面只传 executorId 也兼容
        var execIds = (f.ExecutorIds ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (execIds.Count == 0 && !string.IsNullOrWhiteSpace(f.ExecutorId)) execIds.Add(f.ExecutorId);
        foreach (var eid in execIds)
            if (!users.ContainsKey(eid)) throw new InvalidOperationException("执行人不存在（可能已被删除）：" + eid);
        f.ExecutorIds = execIds;
        f.ExecutorId = execIds.FirstOrDefault() ?? "";
        if (string.Equals(f.Rule, "any") == false && f.Rule != "all") f.Rule = "all";
        if (string.IsNullOrEmpty(f.Id))
        {
            if (AuditStore.Query(cn, "select id from scr_flow where flow_no=@n", ("@n", f.FlowNo)).Count > 0)
                throw new InvalidOperationException("流程 id 已存在：" + f.FlowNo);
            f.Id = AuditStore.NewId("f");
            AuditStore.Exec(cn,
                @"insert into scr_flow (id, flow_no, name, approvers, executor_id, executors, rule, enabled, remark, created_at, created_by)
                  values (@id, @no, @nm, @ap, @ex, @exs, @ru, @en, @rm, @ca, @cb)",
                ("@id", f.Id), ("@no", f.FlowNo), ("@nm", f.Name), ("@ap", JsonList(f.ApproverIds)), ("@ex", f.ExecutorId), ("@exs", JsonList(f.ExecutorIds)),
                ("@ru", f.Rule), ("@en", f.Enabled ? 1 : 0), ("@rm", f.Remark), ("@ca", Now()), ("@cb", s.User.Username));
            Audit(cn, s.User.Username, "flowCreate", f.FlowNo,
                $"{f.Name}；审批人 {string.Join("、", f.ApproverIds.Select(x => AuditStore.S(users[x], "username")))}；执行人 {f.ExecutorId}；规则 {(f.Rule == "any" ? "任一批准" : "全部批准")}");
        }
        else
        {
            if (AuditStore.Query(cn, "select id from scr_flow where flow_no=@n and id<>@id", ("@n", f.FlowNo), ("@id", f.Id)).Count > 0)
                throw new InvalidOperationException("流程 id 已存在：" + f.FlowNo);
            AuditStore.Exec(cn,
                @"update scr_flow set flow_no=@no, name=@nm, approvers=@ap, executor_id=@ex, executors=@exs, rule=@ru,
                    enabled=@en, remark=@rm where id=@id",
                ("@no", f.FlowNo), ("@nm", f.Name), ("@ap", JsonList(f.ApproverIds)), ("@ex", f.ExecutorId), ("@exs", JsonList(f.ExecutorIds)),
                ("@ru", f.Rule), ("@en", f.Enabled ? 1 : 0), ("@rm", f.Remark), ("@id", f.Id));
            Audit(cn, s.User.Username, "flowUpdate", f.FlowNo, $"{f.Name}；审批人 {f.ApproverIds.Count} 人；执行人 {f.ExecutorId}");
        }
        // 关联该流程的环境：审批人数随流程刷新
        var flow = LoadFlowById(cn, f.Id);
        if (flow != null)
        {
            AuditStore.Exec(cn, "update scr_env set required_approvals=@r where flow_id=@f",
                ("@r", flow.RequiredVotes), ("@f", f.Id));
            RefreshLegacyFlowVotes(cn, flow);
        }
        return new { ok = true, id = f.Id, requiredVotes = flow?.RequiredVotes ?? 0 };
    }

    FlowDto? LoadFlowById(System.Data.Common.DbConnection cn, string id)
        => FindFlow(FlowRows(cn), id);

    public object DeleteFlow(Session s, string id)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        var flow = LoadFlowById(cn, id) ?? throw new InvalidOperationException("流程不存在");
        if (LegacyUsesFlow(cn, id) || AuditStore.Query(cn, "select id from scr_request where flow_id=@f", ("@f", id)).Count > 0)
            throw new InvalidOperationException("流程有历史申请引用，不能删除或停用，请复制为新流程");
        if (flow.UsedByEnv || flow.UsedByModule || AuditStore.Query(cn, "select id from scr_module where default_flow_id=@f", ("@f", id)).Count > 0)
        {
            AuditStore.Exec(cn, "update scr_flow set enabled=0 where id=@id", ("@id", id));
            string why = flow.UsedByEnv && flow.UsedByModule ? "已被环境和模块库引用"
                : (flow.UsedByEnv ? "已被环境引用" : $"已被 {flow.UsedModuleCount} 个模块库引用");
            Audit(cn, s.User.Username, "flowDisable", flow.FlowNo, why + "，改为停用");
            return new { ok = true, disabled = true, reason = why };
        }
        AuditStore.Exec(cn, "delete from scr_flow where id=@id", ("@id", id));
        Audit(cn, s.User.Username, "flowDelete", flow.FlowNo, "");
        return new { ok = true, disabled = false };
    }

    /* ================= 模块字典 ================= */

    public List<ModuleDto> Modules(Session s)
    {
        using var cn = Store.Open();
        var used = AuditStore.Query(cn, "select module_code, count(*) as n from scr_env_db group by module_code")
            .ToDictionary(x => AuditStore.S(x, "module_code"), x => AuditStore.I(x, "n"));
        return AuditStore.Query(cn, "select * from scr_module order by sort_no, code").Select(x => new ModuleDto
        {
            Id = AuditStore.S(x, "id"), Code = AuditStore.S(x, "code"), Name = AuditStore.S(x, "name"),
            SortNo = AuditStore.I(x, "sort_no"),
            DefaultFlowId = AuditStore.S(x, "default_flow_id"),
            UsedCount = used.TryGetValue(AuditStore.S(x, "code"), out var n) ? n : 0,
        }).ToList();
    }

    public object SaveModule(Session s, string id, string code, string name, int sortNo, string? defaultFlowId = null)
    {
        RequireAdmin(s);
        code = (code ?? "").Trim();
        name = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("模块 code 不能为空");
        using var cn = Store.Open();
        if (!string.IsNullOrEmpty(defaultFlowId) && LoadFlowById(cn, defaultFlowId)?.Enabled != true)
            throw new InvalidOperationException("模块默认流程不存在或已停用");
        if (string.IsNullOrEmpty(id))
        {
            if (AuditStore.Query(cn, "select id from scr_module where code=@c", ("@c", code)).Count > 0)
                throw new InvalidOperationException("模块 code 已存在：" + code);
            AuditStore.Exec(cn, "insert into scr_module (id, code, name, sort_no, created_at, created_by, default_flow_id) values (@id,@c,@n,@s,@a,@b,@f)",
                ("@id", AuditStore.NewId("m")), ("@c", code), ("@n", name), ("@s", sortNo), ("@a", Now()), ("@b", s.User.Username), ("@f", defaultFlowId));
            Audit(cn, s.User.Username, "moduleCreate", code, name);
            return new { ok = true };
        }
        var rows = AuditStore.Query(cn, "select code from scr_module where id=@id", ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("模块不存在");
        string old = AuditStore.S(rows[0], "code");

        AuditStore.Exec(cn, "update scr_module set code=@c, name=@n, sort_no=@s, default_flow_id=coalesce(@f,default_flow_id) where id=@id",
            ("@c", code), ("@n", name), ("@s", sortNo), ("@id", id), ("@f", defaultFlowId));
        if (old != code)
            AuditStore.Exec(cn, "update scr_env_db set module_code=@c where module_code=@o", ("@c", code), ("@o", old));
        Audit(cn, s.User.Username, "moduleUpdate", code, old != code ? $"由 {old} 重命名" : name);
        return new { ok = true };
    }

    public object DeleteModule(Session s, string id, string code)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        string c = (code ?? "").Trim();
        if (!string.IsNullOrEmpty(id))
        {
            var rows = AuditStore.Query(cn, "select code from scr_module where id=@id", ("@id", id));
            if (rows.Count > 0) c = AuditStore.S(rows[0], "code");
        }
        if (string.IsNullOrWhiteSpace(c)) throw new InvalidOperationException("缺少模块 code");
        var used = AuditStore.Scalar(cn, "select count(*) from scr_env_db where module_code=@c", ("@c", c));
        int usedN = used == null ? 0 : Convert.ToInt32(used);
        if (usedN > 0) throw new InvalidOperationException($"还有 {usedN} 条库配置在用模块「{c}」，请先改掉它们再删除");
        if (!string.IsNullOrEmpty(id)) AuditStore.Exec(cn, "delete from scr_module where id=@id", ("@id", id));
        Audit(cn, s.User.Username, "moduleDelete", c, "");
        return new { ok = true };
    }

    /// <summary>批量删除模块：只删「没有任何库配置在用」的；被用过的跳过并说明原因。</summary>
    public object BatchDeleteModules(Session s, List<string> ids)
    {
        RequireAdmin(s);
        var list = (ids ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (list.Count == 0) throw new InvalidOperationException("请先勾选要删除的模块");
        using var cn = Store.Open();
        int deleted = 0;
        var skipped = new List<object>();
        foreach (var id in list)
        {
            var rows = AuditStore.Query(cn, "select id, code from scr_module where id=@id", ("@id", id));
            if (rows.Count == 0) { skipped.Add(new { code = id, reason = "模块不存在（可能已被删除）" }); continue; }
            string code = AuditStore.S(rows[0], "code");
            int used = Conv(AuditStore.Scalar(cn, "select count(*) from scr_env_db where module_code=@c", ("@c", code)));
            if (used > 0)
            {
                skipped.Add(new { code, reason = $"还有 {used} 条库配置在用，不能删除" });
                continue;
            }
            AuditStore.Exec(cn, "delete from scr_module where id=@id", ("@id", id));
            deleted++;
        }
        Audit(cn, s.User.Username, "moduleBatchDelete", $"{deleted} 个", $"跳过 {skipped.Count} 个");
        return new { ok = true, deleted, skipped };
    }

    /* ================= 审计 ================= */

    /// <summary>审计日志（服务端分页，默认 100 条/页）。</summary>
    (List<AuditRow> Rows, int Total, int Page, int Size, int Pages) AuditQuery(Session s, string keyword, int page, int pageSize)
    {
        using var cn = Store.Open();
        string where = " from scr_audit where 1=1";
        var ps = new List<(string, object?)>();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where += " and (actor like @kw or action like @kw or target like @kw or detail like @kw)";
            ps.Add(("@kw", "%" + keyword + "%"));
        }
        int size = Math.Clamp(pageSize > 0 ? pageSize : 100, 10, 1000);
        int total = Conv(AuditStore.Scalar(cn, "select count(*)" + where, ps.ToArray()));
        int pages = total <= 0 ? 1 : (total + size - 1) / size;
        int pg = Math.Clamp(page <= 0 ? 1 : page, 1, pages);
        var rows = AuditStore.Query(cn, "select *" + where + " order by at desc"
            + AuditStore.Limit(size, (pg - 1) * size), ps.ToArray());
        var list = rows.Select(x => new AuditRow
        {
            At = AuditStore.S(x, "at"), Actor = AuditStore.S(x, "actor"), Action = AuditStore.S(x, "action"),
            Target = AuditStore.S(x, "target"), Detail = AuditStore.S(x, "detail"), Host = AuditStore.S(x, "host"),
        }).ToList();
        var labels = LabelsOfNames(cn, list.Select(x => x.Actor));
        foreach (var a in list) a.ActorLabel = labels.TryGetValue(a.Actor, out var al) ? al : a.Actor;
        return (list, total, pg, size, pages);
    }

    public object AuditPage(Session s, string keyword, int page, int pageSize)
    {
        var q = AuditQuery(s, keyword, page, pageSize);
        return new { audits = q.Rows, total = q.Total, page = q.Page, pageSize = q.Size, pages = q.Pages };
    }

    public List<AuditRow> Audits(Session s, string keyword, int limit)
        => AuditQuery(s, keyword, 1, limit > 0 ? limit : 100).Rows;
    public void AddAction(System.Data.Common.DbConnection cn, string requestId, string action, Session s, string comment)
        => AddAction(cn, requestId, action, s, comment, comment);

    void AddAction(System.Data.Common.DbConnection cn, string requestId, string action, Session s, string note, string comment)
        => AddAction(cn, requestId, action, s, note, comment, "");

    void AddAction(System.Data.Common.DbConnection cn, string requestId, string action, Session s, string note, string comment, string sqlHash)
    {
        AuditStore.Exec(cn,
            @"insert into scr_action (id, request_id, action, actor, role, comment, at, host, sql_hash)
              values (@id, @rid, @ac, @ar, @ro, @cm, @at, @ho, @sh)",
            ("@id", AuditStore.NewId("a")), ("@rid", requestId), ("@ac", action), ("@ar", s.User.Username),
            ("@ro", string.Join(",", s.User.Roles)), ("@cm", Clip(comment ?? note ?? "")), ("@at", Now()), ("@ho", s.Host),
            ("@sh", sqlHash ?? ""));
    }

    /// <summary>
    /// 写审计。列宽：target 512、detail 1000（已加宽；老库可能还是 160）。
    /// 目标串会带多个库名（多库申请），先按 500 裁；若审核库还没升级、列仍是 160，
    /// 自动降级成 140 再写一次；仍失败只记 stderr，绝不因为"写日志"让检核/执行整体失败。
    /// </summary>
    public static void Audit(System.Data.Common.DbConnection cn, string actor, string action, string target, string detail)
    {
        string ac = Clip(actor, 64), an = Clip(action, 40), ho = Clip(Host(), 80);
        string dt = detail != null && detail.Length > 900 ? detail.Substring(0, 900) : detail;
        foreach (int max in new[] { 500, 140 })
        {
            try
            {
                AuditStore.Exec(cn,
                    @"insert into scr_audit (id, at, actor, action, target, detail, host)
                      values (@id, @at, @ac, @an, @tg, @dt, @ho)",
                    ("@id", AuditStore.NewId("g")), ("@at", Now()), ("@ac", ac), ("@an", an), ("@tg", Clip(target, max)),
                    ("@dt", dt), ("@ho", ho));
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[audit] write failed (target<={max}): {ex.Message.Split('\n')[0]}");
            }
        }
    }

    /* ================= 权限 ================= */

    public static bool HasRole(Session s, string role)
        => s.User.Roles.Any(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));

    void RequireAdmin(Session s)
    {
        if (!HasRole(s, Roles.Admin)) throw new InvalidOperationException("需要管理员权限");
    }

    /// <summary>执行机上的 DBX 连接列表（供环境/审核库选择）。</summary>
    public object Connections(bool refresh)
    {
        var list = Store.Dbx.Connections(refresh).Select(c => new
        {
            c.Id, c.Name, c.DbType, c.Host, c.Port, c.Username, c.Database, c.HasPassword, c.Supported, c.Group,
        });
        return new { storePath = Store.Dbx.StorePath, connections = list };
    }

    public object Databases(string connectionId)
    {
        var (ci, pw) = Store.Dbx.WithPassword(connectionId);
        return new { connection = ci.Name, databases = DbxStore.Databases(ci.Host, ci.Port, ci.Username, pw, ci.UrlParams) };
    }

    /// <summary>环境可选数据库：直接读该环境的连接（执行机上的 DBX 凭据）。</summary>
    public object EnvDatabases(string connName)
    {
        var (ci, pw) = Store.Dbx.ByName(connName);
        return new { connection = ci.Name, host = ci.Host + ":" + ci.Port, databases = DbxStore.Databases(ci.Host, ci.Port, ci.Username, pw, ci.UrlParams) };
    }

    /* ================= 表结构变更日志（原型） ================= */

    sealed class TableChangeRow
    {
        public string EnvCode = "", Db = "", Table = "", Op = "", Ddl = "", Before = "", After = "", Diff = "";
    }

    /// <summary>拍某库里若干表的列结构：{表名: {列名: "类型 | 可空 | 默认 | 键 | 注释"}}。</summary>
    static Dictionary<string, Dictionary<string, string>> SnapTableCols(System.Data.Common.DbConnection cn,
        string db, List<string> tables)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        bool isMySql = StoreRefIsMySql(cn);
        foreach (var t in tables)
        {
            var cols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (isMySql)
                {
                    var rows = AuditStore.Query(cn,
                        "select column_name as c, column_type as t, is_nullable as n, column_default as d, column_key as k, column_comment as m " +
                        "from information_schema.columns where table_schema=@s and table_name=@t order by ordinal_position",
                        ("@s", db), ("@t", t));
                    foreach (var r in rows)
                        cols[AuditStore.S(r, "c")] = AuditStore.S(r, "t") + " | " + AuditStore.S(r, "n") + " | "
                            + AuditStore.S(r, "d") + " | " + AuditStore.S(r, "k") + " | " + AuditStore.S(r, "m");
                }
                else
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(t, "^[A-Za-z0-9_]+$")) continue;
                    var rows = AuditStore.Query(cn, "pragma table_info('" + t + "')");
                    foreach (var r in rows)
                        cols[AuditStore.S(r, "name")] = AuditStore.S(r, "type") + " | "
                            + (AuditStore.I(r, "notnull") == 1 ? "NO" : "YES") + " | "
                            + AuditStore.S(r, "dflt_value") + " | " + (AuditStore.I(r, "pk") == 1 ? "PRI" : "") + " | ";
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("[tablechange] snapshot " + t + ": " + ex.Message.Split('\n')[0]); }
            map[t] = cols;
        }
        return map;
    }

    static bool StoreRefIsMySql(System.Data.Common.DbConnection cn)
        => cn.GetType().Name.IndexOf("MySql", StringComparison.OrdinalIgnoreCase) >= 0;

    static string ColsToText(Dictionary<string, string> cols)
        => string.Join("\n", cols.Select(kv => kv.Key + " = " + kv.Value));

    /// <summary>列结构差异：新增/删除/类型或属性变了；返回空串表示没变。</summary>
    static string DiffCols(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        var added = after.Keys.Where(k => !before.ContainsKey(k)).ToList();
        var removed = before.Keys.Where(k => !after.ContainsKey(k)).ToList();
        var changed = before.Keys.Where(k => after.ContainsKey(k) && after[k] != before[k])
            .Select(k => k + "：" + before[k] + " → " + after[k]).ToList();
        if (added.Count == 0 && removed.Count == 0 && changed.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        if (added.Count > 0) sb.Append("新增列 " + string.Join("、", added) + "；");
        if (removed.Count > 0) sb.Append("删除列 " + string.Join("、", removed) + "；");
        if (changed.Count > 0) sb.Append("变更 " + string.Join("；", changed));
        return sb.ToString().TrimEnd('；');
    }

    /// <summary>
    /// 从历史单子的 SQL 文本里解析 DDL，补录到 scr_table_change（原型用）。
    /// 这些记录**没有前后结构快照**（当时没拍），diff 里标明“历史回填”，只用于“这几天改了哪些表”的追溯。
    /// </summary>
    public object TableChangeBackfill(Session s, int days)
    {
        RequireAdmin(s);
        if (days <= 0) days = 30;
        if (days > 3650) days = 3650;
        string since = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd 00:00:00");
        using var cn = Store.Open();
        var reqs = AuditStore.Query(cn,
            "select id, req_no, env_code, applicant, status, created_at, db_names, db_name, sql_text from scr_request " +
            "where created_at >= @f and sql_text is not null and (" +
            "lower(sql_text) like '%alter table%' or lower(sql_text) like '%create table%' or " +
            "lower(sql_text) like '%drop table%' or lower(sql_text) like '%rename table%') order by created_at",
            ("@f", since));
        int added = 0, skipped = 0, orders = 0;
        foreach (var r in reqs)
        {
            orders++;
            string rid = AuditStore.S(r, "id"), reqNo = AuditStore.S(r, "req_no"), env = AuditStore.S(r, "env_code");
            string sql = AuditStore.S(r, "sql_text"), at = AuditStore.S(r, "created_at");
            string dbs = AuditStore.S(r, "db_names");
            var dbList = ParseList(dbs);
            if (dbList.Count == 0)
            {
                var one = AuditStore.S(r, "db_name");
                if (!string.IsNullOrWhiteSpace(one)) dbList.Add(one);
            }
            string dbText = dbList.Count == 0 ? "" : (dbList.Count == 1 ? dbList[0] : dbList[0] + " 等 " + dbList.Count + " 个库");
            foreach (var st in SqlScript.Split(sql))
            {
                string head = System.Text.RegularExpressions.Regex.Replace(st.Text ?? "", @"\s+", " ").Trim();
                var m = System.Text.RegularExpressions.Regex.Match(head,
                    @"^(create|alter|drop|rename|truncate)\s+(?:temporary\s+)?(table|index|view)\s+(?:if\s+(?:not\s+)?exists\s+)?`?([\w\.]+)`?",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                string op = (m.Groups[1].Value + " " + m.Groups[2].Value).ToUpperInvariant();
                string tbl = m.Groups[3].Value.Split('.').Last();
                string action = "";
                if (m.Groups[1].Value.Equals("alter", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = head.Substring(m.Length).Trim();
                    action = rest.Length == 0 ? "" : rest.Split(' ')[0].ToLowerInvariant();
                }
                if (op.StartsWith("RENAME")) action = "rename";
                // op 列只有 varchar(16)：统一压缩成 "CREATE / DROP / ALTER ADD / ALTER MODIFY …"
                string verb = op.Split(' ')[0].ToUpperInvariant();
                string opText = action.Length > 0 ? verb + " " + action.ToUpperInvariant() : verb;
                // 去重：同单 + 同表 + 同操作只记一次
                var exist = AuditStore.Scalar(cn,
                    "select id from scr_table_change where request_id=@rid and table_name=@tb and op=@op",
                    ("@rid", rid), ("@tb", tbl), ("@op", opText));
                if (exist != null) { skipped++; continue; }
                AuditStore.Exec(cn,
                    "insert into scr_table_change (id, request_id, req_no, env_code, db_name, table_name, op, ddl, cols_before, cols_after, diff, exec_by, exec_at) " +
                    "values (@id,@rid,@rno,@env,@db,@tb,@op,@ddl,'','',@d,@by,@at)",
                    ("@id", AuditStore.NewId("tc")), ("@rid", rid), ("@rno", reqNo), ("@env", env), ("@db", Clip(dbText, 118)),
                    ("@tb", Clip(tbl, 118)), ("@op", opText), ("@ddl", Clip(head, 4000)),
                    ("@d", "历史回填：从单子 SQL 解析（无前后结构快照）"), ("@by", AuditStore.S(r, "applicant")), ("@at", at));
                added++;
            }
        }
        Audit(cn, s.User.Username, "tableChangeBackfill", days + "天", $"回填表结构变更：单子 {orders} 张、新增记录 {added} 条、已存在跳过 {skipped} 条");
        return new { ok = true, days, orders, added, skipped };
    }

    /// <summary>把 DDL 文本拆成“字段级变更”：add/modify/change/drop column、add/drop index 等。</summary>
    static List<(string Op, string Col, string Detail)> ParseDdlChanges(string ddl)
    {
        var list = new List<(string, string, string)>();
        string text = (ddl ?? "").Replace("\r", " ");
        // 先按语句切（分号），再在每条 alter table 内按顶层逗号切动作
        foreach (var rawStmt in text.Split(';'))
        {
            string stmt = System.Text.RegularExpressions.Regex.Replace(rawStmt, @"\s+", " ").Trim();
            if (stmt.Length == 0) continue;
            var mAlter = System.Text.RegularExpressions.Regex.Match(stmt,
                @"^alter\s+table\s+`?([\w\.]+)`?\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (mAlter.Success)
            {
                foreach (var part in SplitTopLevel(mAlter.Groups[2].Value))
                {
                    string p = part.Trim();
                    if (p.Length == 0) continue;
                    System.Text.RegularExpressions.Match m;
                    if ((m = System.Text.RegularExpressions.Regex.Match(p, @"^add\s+(?:column\s+)?`?(\w+)`?\s*(.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Success
                        && !System.Text.RegularExpressions.Regex.IsMatch(p, @"^add\s+(unique\s+|primary\s+|fulltext\s+|spatial\s+)?(key|index|constraint)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        list.Add(("add", m.Groups[1].Value, Clip(m.Groups[2].Value, 200)));
                    else if ((m = System.Text.RegularExpressions.Regex.Match(p, @"^modify\s+(?:column\s+)?`?(\w+)`?\s*(.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Success)
                        list.Add(("modify", m.Groups[1].Value, Clip(m.Groups[2].Value, 200)));
                    else if ((m = System.Text.RegularExpressions.Regex.Match(p, @"^change\s+(?:column\s+)?`?(\w+)`?\s+`?(\w+)`?\s*(.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Success)
                        list.Add(("change", m.Groups[1].Value + "→" + m.Groups[2].Value, Clip(m.Groups[3].Value, 200)));
                    else if ((m = System.Text.RegularExpressions.Regex.Match(p, @"^drop\s+(?:column\s+)?`?(\w+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Success)
                        list.Add(("drop", m.Groups[1].Value, ""));
                    else if ((m = System.Text.RegularExpressions.Regex.Match(p, @"^rename\s+column\s+`?(\w+)`?\s+to\s+`?(\w+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Success)
                        list.Add(("rename", m.Groups[1].Value + "→" + m.Groups[2].Value, ""));
                    else if (System.Text.RegularExpressions.Regex.IsMatch(p, @"^add\s+(unique\s+|primary\s+|fulltext\s+|spatial\s+)?(key|index|constraint)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        list.Add(("add index", Clip(p, 120), ""));
                    else if (System.Text.RegularExpressions.Regex.IsMatch(p, @"^drop\s+(index|key|primary|foreign|constraint)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        list.Add(("drop index", Clip(p, 120), ""));
                    else
                        list.Add(("alter", Clip(p, 120), ""));
                }
            }
            else
            {
                var mCre = System.Text.RegularExpressions.Regex.Match(stmt,
                    @"^create\s+table\s+(?:if\s+not\s+exists\s+)?`?([\w\.]+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mCre.Success) list.Add(("create table", mCre.Groups[1].Value, ""));
                var mDrop = System.Text.RegularExpressions.Regex.Match(stmt,
                    @"^drop\s+table\s+(?:if\s+exists\s+)?`?([\w\.]+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mDrop.Success) list.Add(("drop table", mDrop.Groups[1].Value, ""));
                var mIdx = System.Text.RegularExpressions.Regex.Match(stmt,
                    @"^create\s+(unique\s+)?index\s+`?(\w+)`?\s+on\s+`?([\w\.]+)`?\s*\((.*)\)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mIdx.Success) list.Add(("create index", mIdx.Groups[2].Value, Clip("(" + mIdx.Groups[4].Value + ")", 120)));
            }
        }
        return list;
    }

    /// <summary>按顶层逗号切（忽略括号内/引号内的逗号）。</summary>
    static List<string> SplitTopLevel(string s)
    {
        var parts = new List<string>();
        int depth = 0; char quote = '\0'; var cur = new System.Text.StringBuilder();
        foreach (char ch in s ?? "")
        {
            if (quote != '\0')
            {
                cur.Append(ch);
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch == '\'' || ch == '"' || ch == '`') { quote = ch; cur.Append(ch); continue; }
            if (ch == '(') depth++;
            else if (ch == ')') depth = Math.Max(0, depth - 1);
            if (ch == ',' && depth == 0) { parts.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(ch);
        }
        if (cur.Length > 0) parts.Add(cur.ToString());
        return parts;
    }

    /// <summary>把“快照差异”文本解析成同样的字段级变更（新执行的记录用这个）。</summary>
    static List<(string Op, string Col, string Detail)> ParseDiffChanges(string diff)
    {
        var list = new List<(string, string, string)>();
        string d = diff ?? "";
        var mAdd = System.Text.RegularExpressions.Regex.Match(d, @"新增列\s*([^；;]+)");
        if (mAdd.Success)
            foreach (var c in mAdd.Groups[1].Value.Split('、')) if (c.Trim().Length > 0) list.Add(("add", c.Trim(), ""));
        var mDel = System.Text.RegularExpressions.Regex.Match(d, @"删除列\s*([^；;]+)");
        if (mDel.Success)
            foreach (var c in mDel.Groups[1].Value.Split('、')) if (c.Trim().Length > 0) list.Add(("drop", c.Trim(), ""));
        var mChg = System.Text.RegularExpressions.Regex.Match(d, @"变更\s*(.+)$");
        if (mChg.Success)
        {
            foreach (var seg in mChg.Groups[1].Value.Split('；'))
            {
                int idx = seg.IndexOf('：');
                if (idx <= 0) continue;
                string col = seg.Substring(0, idx).Trim();
                string rest = seg.Substring(idx + 1).Trim();
                list.Add(("modify", col, Clip(rest, 200)));
            }
        }
        return list;
    }

    /// <summary>
    /// 变更日志 · 按天汇总：某日期区间内每天有多少条结构变更、涉及多少表/单/人/环境、按操作类型分布。
    /// 所有人可看（不做权限限制）。
    /// </summary>
    /// <summary>
    /// 变更日志明细（表格版）：环境 + 模块（多选）→ 对应模块的库 → 时间区间 → 逐条 DDL 明细。
    /// 表中文名/字段中文名从**目标库**的 information_schema 里取（取不到就留空，不影响列表）。
    /// </summary>
    public object TableChangeDetail(Session s, List<string>? envCodes, List<string>? modules, List<string>? dbNames,
        string from, string to, string tableLike, string columnLike, string applicantLike, bool firstShard, int page, int pageSize)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 500) pageSize = 100;
        DateTime f, t;
        if (!DateTime.TryParse(from, out f)) f = DateTime.Today.AddDays(-29);
        if (!DateTime.TryParse(to, out t)) t = DateTime.Today;
        if (t < f) { var x = f; f = t; t = x; }
        using var cn = Store.Open();
        var (where, ps, dbs, envList, modList) = BuildTableChangeFilter(cn, envCodes, modules, dbNames,
            f, t, tableLike, columnLike, applicantLike, firstShard);

        // 一次取一批（去重后再分页）：同一变更被多个分片各记一条，这里按“逻辑变更”去重
        int cap = 20000;
        var ps2 = new List<(string, object?)>(ps) { ("@cap", cap) };
        var recs = AuditStore.Query(cn, "select * from scr_table_change" + where + " order by exec_at desc, db_name asc limit @cap", ps2.ToArray());
        var recs2 = DedupeChanges(cn, recs, dbs);

        // 一条记录改了多个字段 → 拆成多行；行数即表格的“总数”
        var lines = new List<ChangeLine>();
        var tableCnSeen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in recs2)
            lines.AddRange(ExpandChange(r, tableCnSeen));
        var envByCodeAll = AuditStore.Query(cn, "select * from scr_env").Select(MapEnv)
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var ln in lines)
            ln.Env = envByCodeAll.TryGetValue(ln.EnvCode, out var ee) ? ee : null;
        if (!string.IsNullOrWhiteSpace(columnLike))
            lines = lines.Where(l => l.Column.IndexOf(columnLike.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        int totalLines = lines.Count;
        int pages = (int)Math.Ceiling(totalLines / (double)pageSize);
        if (pages < 1) pages = 1;
        var pageLines = lines.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        // 表/字段中文名：只给当前页的行去连目标库（每库一次，失败留空）
        var commentCache = new Dictionary<string, (Dictionary<string, string> Tables, Dictionary<string, string> Cols)>(StringComparer.OrdinalIgnoreCase);
        var labelMap = LabelsOfNames(cn, pageLines.Select(l => l.Applicant).Where(x => x.Length > 0 && x.IndexOf('（') < 0).Distinct().ToList());
        var rowsOut = new List<object>();
        int seq = (page - 1) * pageSize;
        foreach (var ln in pageLines)
        {
            if (!commentCache.TryGetValue(ln.DbName, out var cm))
            {
                cm = LoadComments(ln.Env, ln.DbName);
                commentCache[ln.DbName] = cm;
            }
            string tableCn = ln.TableCn;
            if (string.IsNullOrWhiteSpace(tableCn) && cm.Tables.TryGetValue(ln.TableName, out var tc)) tableCn = tc;
            string colCn = ln.ColumnCn;
            if (string.IsNullOrWhiteSpace(colCn) && ln.Column.Length > 0 && cm.Cols.TryGetValue(ln.TableName + "." + ln.Column, out var cc)) colCn = cc;
            seq++;
            rowsOut.Add(new
            {
                no = seq, tableName = ln.TableName, tableCn, column = ln.Column, columnCn = colCn,
                content = ln.Content, changeDate = ln.ChangeDate,
                applicant = labelMap.TryGetValue(ln.Applicant, out var lb) ? lb : ln.Applicant,
                envCode = ln.EnvCode, dbName = ln.DbName, op = ln.Op, at = ln.At,
            });
        }
        return new
        {
            rows = rowsOut, total = totalLines, records = recs2.Count, page, pages, pageSize,
            dbs, envs = envList, modules = modList,
            from = f.ToString("yyyy-MM-dd"), to = t.ToString("yyyy-MM-dd"),
            filters = new { table = tableLike ?? "", column = columnLike ?? "", applicant = applicantLike ?? "" },
            firstShard,
        };
    }

    /// <summary>
    /// 变更日志 · 导出 CSV：与页面同一套条件（不分页），表/字段中文名只用 DDL 里的 COMMENT 兜底
    /// （导出可能要连几十个库，不为了中文名去连目标库）。写到 path：目录则自动命名，空则插件数据目录 exports/。
    /// </summary>
    public object TableChangeDetailCsv(Session s, List<string>? envCodes, List<string>? modules, List<string>? dbNames,
        string from, string to, string tableLike, string columnLike, string applicantLike, bool firstShard, string path)
    {
        DateTime f, t;
        if (!DateTime.TryParse(from, out f)) f = DateTime.Today.AddDays(-29);
        if (!DateTime.TryParse(to, out t)) t = DateTime.Today;
        if (t < f) { var x = f; f = t; t = x; }
        using var cn = Store.Open();
        var (where, ps, dbs, envList, modList) = BuildTableChangeFilter(cn, envCodes, modules, dbNames,
            f, t, tableLike, columnLike, applicantLike, firstShard);
        var ps2 = new List<(string, object?)>(ps) { ("@cap", 20000) };
        var recs = AuditStore.Query(cn, "select * from scr_table_change" + where + " order by exec_at desc, db_name asc limit @cap", ps2.ToArray());
        var recs2 = DedupeChanges(cn, recs, dbs);
        var lines = new List<ChangeLine>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in recs2) lines.AddRange(ExpandChange(r, seen));
        if (!string.IsNullOrWhiteSpace(columnLike))
            lines = lines.Where(l => l.Column.IndexOf(columnLike.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).ToList();

        var sb = new StringBuilder();
        var labelMap2 = LabelsOfNames(cn, lines.Select(l => l.Applicant).Where(x => x.Length > 0 && x.IndexOf('（') < 0).Distinct().ToList());
        sb.Append("序号,表名,表中文名,字段名,字段中文名,修订内容,修改日期,申请人,环境,库\r\n");
        int no = 0;
        foreach (var ln in lines)
        {
            no++;
            sb.Append(Csv(no.ToString())).Append(',').Append(Csv(ln.TableName)).Append(',').Append(Csv(ln.TableCn)).Append(',')
              .Append(Csv(ln.Column)).Append(',').Append(Csv(ln.ColumnCn)).Append(',').Append(Csv(ln.Content)).Append(',')
              .Append(Csv(ln.ChangeDate)).Append(',').Append(Csv(labelMap2.TryGetValue(ln.Applicant, out var lb2) ? lb2 : ln.Applicant)).Append(',')
              .Append(Csv(ln.EnvCode)).Append(',').Append(Csv(ln.DbName)).Append("\r\n");
        }
        string target = (path ?? "").Trim();
        string name = "变更日志_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv";
        if (target.Length == 0)
            target = Path.Combine(Store.PluginDir, "exports", name);
        else if (Directory.Exists(target) || target.EndsWith("\\") || target.EndsWith("/"))
            target = Path.Combine(target, name);
        else if (!Path.HasExtension(target))
            target = Path.Combine(target, name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "\ufeff" + sb.ToString(), new UTF8Encoding(false));
        Audit(cn, s.User.Username, "tableChangeCsv", null, target + " | " + lines.Count + " 行");
        return new
        {
            path = target, rows = lines.Count, bytes = new FileInfo(target).Length,
            from = f.ToString("yyyy-MM-dd"), to = t.ToString("yyyy-MM-dd"), dbs = dbs.Count,
        };
    }

    /// <summary>变更日志的公共筛选：环境/模块/库 + 时间 + 表名/字段名/申请人。多分片默认只取第一个分片。</summary>
    (string Where, List<(string, object?)> Ps, List<string> Dbs, List<string> Envs, List<string> Mods) BuildTableChangeFilter(
        DbConnection cn, List<string>? envCodes, List<string>? modules, List<string>? dbNames,
        DateTime f, DateTime t, string tableLike, string columnLike, string applicantLike, bool firstShard)
    {
        string fs = f.ToString("yyyy-MM-dd") + " 00:00:00", ts = t.ToString("yyyy-MM-dd") + " 23:59:59";
        var envs = (envCodes ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var mods = (modules ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var envRows = AuditStore.Query(cn, "select * from scr_env where enabled=1").Select(MapEnv).ToList();
        var envByCode = envRows.GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var pickEnvs = envs.Count > 0
            ? envs.Select(c => envByCode.TryGetValue(c, out var e0) ? e0 : null).Where(e => e != null).Select(e => e!).ToList()
            : envRows;

        var dbs = new List<string>();
        if (dbNames != null && dbNames.Count > 0)
            dbs = dbNames.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        else
            foreach (var e in pickEnvs)
            {
                var rows = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and enabled=1", ("@e", e.Id)).Select(MapEnvDb);
                // 一个模块挂多个分片库（dept 4 个、cfct 16 个…）时，同一份 DDL 在每个分片都执行了一遍，
                // 日志只按第一个分片取，避免同一条变更重复 N 遍。
                foreach (var g in rows.Where(d => !string.IsNullOrWhiteSpace(d.DbName)).GroupBy(d => d.ModuleCode ?? ""))
                {
                    if (mods.Count > 0 && !mods.Contains(g.Key)) continue;
                    var first = firstShard
                        ? g.OrderBy(d => d.Shard).ThenBy(d => d.DbName, StringComparer.OrdinalIgnoreCase).First()
                        : g.OrderBy(d => d.Shard).First();
                    if (!dbs.Contains(first.DbName)) dbs.Add(first.DbName);
                    if (!firstShard)
                        foreach (var d in g.OrderBy(x => x.Shard)) if (!dbs.Contains(d.DbName)) dbs.Add(d.DbName);
                }
            }

        var ps = new List<(string, object?)> { ("@f", fs), ("@t", ts) };
        var where = " where exec_at >= @f and exec_at <= @t";
        if (envs.Count > 0)
        {
            where += " and env_code in (" + string.Join(",", envs.Select((_, i) => "@e" + i)) + ")";
            for (int i = 0; i < envs.Count; i++) ps.Add(("@e" + i, envs[i]));
        }
        bool filterDb = (dbNames != null && dbNames.Count > 0) || envs.Count > 0 || mods.Count > 0;
        if (filterDb && dbs.Count > 0)
        {
            // 记录里多分片的 db_name 存的是「dept_rd1db 等 16 个库」这种汇总，所以既要等值匹配，
            // 也要按「首分片 + 等 N 个库」前缀匹配，否则选 dept 模块永远查不到。
            var conds = new List<string>();
            conds.Add("db_name in (" + string.Join(",", dbs.Select((_, i) => "@d" + i)) + ")");
            for (int i = 0; i < dbs.Count; i++) ps.Add(("@d" + i, dbs[i]));
            for (int i = 0; i < dbs.Count; i++)
            {
                conds.Add("db_name like @p" + i);
                ps.Add(("@p" + i, dbs[i] + " 等 %"));
            }
            where += " and (" + string.Join(" or ", conds) + ")";
        }
        if (!string.IsNullOrWhiteSpace(tableLike))
        {
            where += " and table_name like @tbl";
            ps.Add(("@tbl", "%" + tableLike.Trim() + "%"));
        }
        // 字段名不在 scr_table_change 里（列变更存在 diff/ddl 中），只能展开后过滤，见 TableChangeDetail
        if (!string.IsNullOrWhiteSpace(applicantLike))
        {
            // exec_by 可能是「显示名（用户名）」也可能是历史回填的纯登录名：两边都匹配
            var parts = new List<string> { "exec_by like @app" };
            ps.Add(("@app", "%" + applicantLike.Trim() + "%"));
            try
            {
                var us = AuditStore.Query(cn,
                    "select username from scr_user where username like @a or display_name like @a",
                    ("@a", "%" + applicantLike.Trim() + "%"));
                int i = 0;
                foreach (var u in us)
                {
                    var un = AuditStore.S(u, "username");
                    if (un.Length == 0) continue;
                    parts.Add("exec_by = @u" + i);
                    ps.Add(("@u" + i, un));
                    i++;
                }
            }
            catch { }
            where += " and (" + string.Join(" or ", parts) + ")";
        }
        return (where, ps, dbs, envs, mods);
    }

    /// <summary>同一逻辑变更被多个分片各记一条时只留一条（key 里带模块/表/列/DDL/时间/人）。</summary>
    List<Dictionary<string, object?>> DedupeChanges(DbConnection cn, List<Dictionary<string, object?>> recs, List<string> dbs)
    {
        var dbModule = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var r in AuditStore.Query(cn, "select module_code, db_name from scr_env_db"))
            {
                string m = AuditStore.S(r, "module_code"), d = AuditStore.S(r, "db_name");
                if (d.Length > 0 && m.Length > 0) dbModule[d] = m;
            }
        }
        catch { }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outp = new List<Dictionary<string, object?>>();
        foreach (var r in recs)
        {
            string db = AuditStore.S(r, "db_name");
            string mod = "";
            if (dbModule.TryGetValue(db, out var m0)) mod = m0;
            else
            {
                int sp = db.IndexOf(" 等 ", StringComparison.Ordinal);
                if (sp > 0 && dbModule.TryGetValue(db.Substring(0, sp), out var m1)) mod = m1;
            }
            string key = string.Join("|", new[]
            {
                mod, AuditStore.S(r, "env_code"), AuditStore.S(r, "table_name"), AuditStore.S(r, "column_name"),
                AuditStore.S(r, "op"), AuditStore.S(r, "ddl"), AuditStore.S(r, "exec_by"), AuditStore.S(r, "exec_at"),
            });
            if (seen.Add(key)) outp.Add(r);
        }
        return outp;
    }

    /// <summary>一条 scr_table_change 记录 → 表格里的若干行（每个字段一行）。</summary>
    List<ChangeLine> ExpandChange(Dictionary<string, object?> r, Dictionary<string, string> tableCnSeen)
    {
        string envCode = AuditStore.S(r, "env_code"), db = AuditStore.S(r, "db_name");
        string table = AuditStore.S(r, "table_name"), ddl = AuditStore.S(r, "ddl"), at = AuditStore.S(r, "exec_at");
        string by = AuditStore.S(r, "exec_by");
        var ddlCn = CommentsFromDdl(ddl, table);
        string tableCn = ddlCn.TableCn;
        if (!string.IsNullOrWhiteSpace(tableCn)) tableCnSeen[table] = tableCn;
        else if (tableCnSeen.TryGetValue(table, out var seen)) tableCn = seen;
        var changes = (AuditStore.S(r, "diff") != "" && !AuditStore.S(r, "diff").StartsWith("历史回填")
                        ? ParseDiffChanges(AuditStore.S(r, "diff"))
                        : ParseDdlChanges(ddl)).ToList();
        if (changes.Count == 0) changes.Add(("alter", "", ""));
        var list = new List<ChangeLine>();
        string date = (at ?? "").Length >= 10 ? at.Substring(0, 10).Replace("-", ".") : at;
        foreach (var c in changes)
        {
            string col = (c.Op == "create table" || c.Op == "drop table") ? "" : c.Col;
            list.Add(new ChangeLine
            {
                EnvCode = envCode, DbName = db, TableName = table, TableCn = tableCn,
                Column = col, ColumnCn = col.Length > 0 ? ddlCn.ColOf(col) : "",
                Content = DdlLineOf(ddl, col, c.Op), ChangeDate = date, Applicant = by, Op = c.Op, At = at,
            });
        }
        return list;
    }

    /// <summary>CSV 单元格：含逗号/引号/换行就加引号，内部引号翻倍。</summary>
    static string Csv(string? v)
    {
        string x = v ?? "";
        if (x.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0) return x;
        return "\"" + x.Replace("\"", "\"\"") + "\"";
    }

    sealed class ChangeLine
    {
        public string EnvCode = "", DbName = "", TableName = "", TableCn = "", Column = "", ColumnCn = "";
        public string Content = "", ChangeDate = "", Applicant = "", Op = "", At = "";
        public EnvDto? Env;
    }

    /// <summary>
    /// 从 DDL 文本里抽 COMMENT（目标库连不上时的兜底）：
    /// 表注释取语句末尾的 COMMENT='…'；列注释取该列定义后面的 COMMENT '…'。
    /// </summary>
    public static (string TableCn, Func<string, string> ColOf) CommentsFromDdl(string ddl, string table)
    {
        string text = (ddl ?? "").Replace("\r", " ");
        string tableCn = "";
        string lastCmt = "";
        foreach (System.Text.RegularExpressions.Match m2 in System.Text.RegularExpressions.Regex.Matches(text,
            @"comment\s*=\s*'([^']*)'", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            if (m2.Success) lastCmt = m2.Groups[1].Value;
        tableCn = lastCmt;
        string ColOf(string col)
        {
            if (string.IsNullOrWhiteSpace(col)) return "";
            foreach (var seg in text.Split(new[] { ';', ',' }))
            {
                if (seg.IndexOf(col, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var mc = System.Text.RegularExpressions.Regex.Match(seg,
                    @"comment\s+'([^']*)'", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (mc.Success) return mc.Groups[1].Value;
            }
            return "";
        }
        return (tableCn, ColOf);
    }

    /// <summary>表格「修订内容」列：挑出这一列对应的那一句 DDL。</summary>
    static string DdlLineOf(string ddl, string column, string op)
    {
        string text = (ddl ?? "").Replace("\r", " ");
        foreach (var raw in text.Split(';'))
        {
            string line = System.Text.RegularExpressions.Regex.Replace(raw, @"\s+", " ").Trim();
            if (line.Length == 0) continue;
            if (column.Length == 0) return line.Length > 500 ? line.Substring(0, 500) : line;
            if (line.IndexOf(column, StringComparison.OrdinalIgnoreCase) >= 0) return line.Length > 500 ? line.Substring(0, 500) : line;
        }
        return (text ?? "").Trim();
    }

    /// <summary>连目标库读表注释 / 列注释（读不到返回空，不影响列表）。</summary>
    (Dictionary<string, string> Tables, Dictionary<string, string> Cols) LoadComments(EnvDto? env, string db)
    {
        var tabs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (env == null || string.IsNullOrWhiteSpace(db)) return (tabs, cols);
        try
        {
            EnvDbDto? edb = null;
            try
            {
                using var cn = Store.Open();
                var hit = AuditStore.Query(cn, "select * from scr_env_db where env_id=@e and db_name=@d", ("@e", env.Id), ("@d", db));
                if (hit.Count > 0) edb = MapEnvDb(hit[0]);
            }
            catch { }
            var (ci, pw, how) = ResolveTarget(env, edb);
            using var conns = new DbConnCache(false);
            var target = conns.Get(ci, pw, db, out _, out _);
            foreach (var row in AuditStore.Query(target,
                "select table_name as t, table_comment as c from information_schema.tables where table_schema=@d", ("@d", db)))
            {
                string k = AuditStore.S(row, "t"), v = AuditStore.S(row, "c");
                if (k.Length > 0 && v.Length > 0) tabs[k] = v;
            }
            foreach (var row in AuditStore.Query(target,
                "select table_name as t, column_name as c, column_comment as m from information_schema.columns where table_schema=@d", ("@d", db)))
            {
                string t2 = AuditStore.S(row, "t"), c2 = AuditStore.S(row, "c"), m2 = AuditStore.S(row, "m");
                if (t2.Length == 0 || c2.Length == 0 || m2.Length == 0) continue;
                cols[t2 + "." + c2] = m2;
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[tablechange] comments " + db + ": " + ex.Message.Split('\n')[0]); }
        return (tabs, cols);
    }

    public object TableChangeDaily(Session s, string from, string to, string envCode,
        List<string>? envCodes = null, string dbName = "", List<string>? dbNames = null)
    {
        DateTime f, t;
        if (!DateTime.TryParse(from, out f)) f = DateTime.Today.AddDays(-29);
        if (!DateTime.TryParse(to, out t)) t = DateTime.Today;
        if (t < f) { var x = f; f = t; t = x; }
        string fs = f.ToString("yyyy-MM-dd") + " 00:00:00", ts = t.ToString("yyyy-MM-dd") + " 23:59:59";
        using var cn = Store.Open();
        var where = " where exec_at >= @f and exec_at <= @t";
        var ps = new List<(string, object?)> { ("@f", fs), ("@t", ts) };
        var envs = (envCodes ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (envs.Count == 0 && !string.IsNullOrWhiteSpace(envCode)) envs.Add(envCode.Trim());
        if (envs.Count > 0)
        {
            where += " and env_code in (" + string.Join(",", envs.Select((_, i) => "@e" + i)) + ")";
            for (int i = 0; i < envs.Count; i++) ps.Add(("@e" + i, envs[i]));
        }
        var dbs = (dbNames ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (dbs.Count > 0)
        {
            where += " and (" + string.Join(" or ", dbs.Select((_, i) => "db_name like @db" + i)) + ")";
            for (int i = 0; i < dbs.Count; i++) ps.Add(("@db" + i, "%" + dbs[i].Trim() + "%"));
        }
        else if (!string.IsNullOrWhiteSpace(dbName)) { where += " and db_name like @db"; ps.Add(("@db", "%" + dbName.Trim() + "%")); }

        var rows = AuditStore.Query(cn,
            "select substr(exec_at,1,10) as d, count(*) as cnt, count(distinct table_name) as tbls, " +
            "count(distinct req_no) as reqs, count(distinct exec_by) as users, count(distinct env_code) as envs, " +
            "count(distinct db_name) as dbs" + " from scr_table_change" + where +
            " group by substr(exec_at,1,10) order by d desc", ps.ToArray());

        // 每天的操作分布（一次查回，内存里按天分组）
        var opRows = AuditStore.Query(cn,
            "select substr(exec_at,1,10) as d, op, count(*) as cnt from scr_table_change" + where +
            " group by substr(exec_at,1,10), op", ps.ToArray());
        var opsByDay = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var r in opRows)
        {
            string d = AuditStore.S(r, "d");
            if (!opsByDay.TryGetValue(d, out var m)) opsByDay[d] = m = new Dictionary<string, int>(StringComparer.Ordinal);
            m[AuditStore.S(r, "op")] = AuditStore.I(r, "cnt");
        }

        int total = 0, tblSet = 0, reqSet = 0, userSet = 0;
        var seenTbl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenReq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUser = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in AuditStore.Query(cn,
            "select table_name, req_no, exec_by from scr_table_change" + where, ps.ToArray()))
        {
            seenTbl.Add(AuditStore.S(r, "table_name"));
            seenReq.Add(AuditStore.S(r, "req_no"));
            seenUser.Add(AuditStore.S(r, "exec_by"));
        }
        tblSet = seenTbl.Count; reqSet = seenReq.Count; userSet = seenUser.Count;

        var days = rows.Select(r =>
        {
            string d = AuditStore.S(r, "d");
            total += AuditStore.I(r, "cnt");
            var ops = opsByDay.TryGetValue(d, out var m) ? m : new Dictionary<string, int>();
            return new
            {
                date = d,
                count = AuditStore.I(r, "cnt"),
                tables = AuditStore.I(r, "tbls"),
                requests = AuditStore.I(r, "reqs"),
                users = AuditStore.I(r, "users"),
                envs = AuditStore.I(r, "envs"),
                dbs = AuditStore.I(r, "dbs"),
                ops = ops.OrderByDescending(kv => kv.Value).Select(kv => new { op = kv.Key, count = kv.Value }).ToList(),
            };
        }).ToList();

        // 环境清单：区间内出现过的 ∪ 环境表里启用的（还没数据时也要能选）
        var envSet = new List<string>();
        var seenEnv = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in AuditStore.Query(cn,
            "select distinct env_code from scr_table_change where exec_at >= @f and exec_at <= @t", ("@f", fs), ("@t", ts)))
        {
            string c = AuditStore.S(r, "env_code");
            if (c.Length > 0 && seenEnv.Add(c)) envSet.Add(c);
        }
        try
        {
            foreach (var r in AuditStore.Query(cn, "select code from scr_env where enabled=1 order by sort_no, code"))
            {
                string c = AuditStore.S(r, "code");
                if (c.Length > 0 && seenEnv.Add(c)) envSet.Add(c);
            }
        }
        catch { }
        var envOptions = envSet.OrderBy(x => x, StringComparer.Ordinal).ToList();

        // 库清单：区间内出现过的库（跳过“a 等 N 个库”这种合并串）
        var dbSet = new List<string>();
        var seenDb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in AuditStore.Query(cn, "select distinct db_name from scr_table_change" + where, ps.ToArray()))
        {
            string c = AuditStore.S(r, "db_name");
            if (c.Length > 0 && c.IndexOf(' ') < 0 && seenDb.Add(c)) dbSet.Add(c);
        }

        return new
        {
            from = f.ToString("yyyy-MM-dd"), to = t.ToString("yyyy-MM-dd"),
            totals = new { count = total, tables = tblSet, requests = reqSet, users = userSet, days = days.Count },
            days, envOptions, dbOptions = dbSet.OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>表结构变更日志：按单号/表名/库/关键字分页查。</summary>
    public object TableChanges(Session s, string requestId, string table, string dbName, string keyword, int page, int pageSize,
        string from = "", string to = "")
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 200) pageSize = 20;
        using var cn = Store.Open();
        string where = " where 1=1";
        var ps = new List<(string, object?)>();
        if (!string.IsNullOrWhiteSpace(requestId)) { where += " and request_id=@rid"; ps.Add(("@rid", requestId)); }
        if (!string.IsNullOrWhiteSpace(table)) { where += " and table_name=@tb"; ps.Add(("@tb", table)); }
        if (!string.IsNullOrWhiteSpace(dbName)) { where += " and db_name=@db"; ps.Add(("@db", dbName)); }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where += " and (req_no like @kw or table_name like @kw or diff like @kw or ddl like @kw)";
            ps.Add(("@kw", "%" + keyword.Trim() + "%"));
        }
        if (!string.IsNullOrWhiteSpace(from)) { where += " and exec_at >= @f"; ps.Add(("@f", from.Trim() + " 00:00:00")); }
        if (!string.IsNullOrWhiteSpace(to)) { where += " and exec_at <= @t"; ps.Add(("@t", to.Trim() + " 23:59:59")); }
        int total = Conv(AuditStore.Scalar(cn, "select count(*) from scr_table_change" + where, ps.ToArray()));
        int pages = (int)Math.Ceiling(total / (double)pageSize);
        if (pages < 1) pages = 1;
        var ps2 = new List<(string, object?)>(ps) { ("@lim", pageSize), ("@off", (page - 1) * pageSize) };
        var rows = AuditStore.Query(cn,
            "select * from scr_table_change" + where + " order by exec_at desc limit @lim offset @off", ps2.ToArray());
        var tcExec = rows.Select(r => AuditStore.S(r, "exec_by")).Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var tcLabels = LabelsOfNames(cn, tcExec);
        var items = rows.Select(r => new
        {
            id = AuditStore.S(r, "id"), requestId = AuditStore.S(r, "request_id"), reqNo = AuditStore.S(r, "req_no"),
            envCode = AuditStore.S(r, "env_code"), dbName = AuditStore.S(r, "db_name"), tableName = AuditStore.S(r, "table_name"),
            op = AuditStore.S(r, "op"), ddl = AuditStore.S(r, "ddl"), diff = AuditStore.S(r, "diff"),
            before = AuditStore.S(r, "cols_before"), after = AuditStore.S(r, "cols_after"),
            execBy = AuditStore.S(r, "exec_by"), execAt = AuditStore.S(r, "exec_at"),
            execByLabel = string.IsNullOrWhiteSpace(AuditStore.S(r, "exec_by")) ? ""
                : (tcLabels.TryGetValue(AuditStore.S(r, "exec_by"), out var tbl) ? tbl : AuditStore.S(r, "exec_by")),
            // 字段级变更：新执行看快照差异，历史回填从 DDL 里解析
            changes = (AuditStore.S(r, "diff") != "" && !AuditStore.S(r, "diff").StartsWith("历史回填")
                        ? ParseDiffChanges(AuditStore.S(r, "diff"))
                        : ParseDdlChanges(AuditStore.S(r, "ddl")))
                .Select(c => new { op = c.Op, column = c.Col, detail = c.Detail }).ToList(),
        }).ToList();
        return new { items, total, page, pages, pageSize };
    }

}
