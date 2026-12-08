using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SqlChangeRequest;

public static class Program
{
    public const string PluginIdText = "zhanght.database-change";
    const string PluginId = PluginIdText;
    const string PluginVersion = "1.6.2";
    // 审核库结构版本：只有"改表结构"时才 bump（插件版本升级但结构没变，就不用重新升级库）
    const string SchemaVersion = "1.0.6-beta";

    static readonly JsonSerializerOptions J = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        IncludeFields = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static AuditStore Store = null!;
    static Service Svc = null!;
    // 执行状态自愈定时器：必须用静态字段持有，否则会被 GC 回收（定时器就不再触发）
    static System.Threading.Timer? HealTimer;

    /// <summary>「执行中」多久算卡住（分钟）。默认 10 分钟，可用 SCR_EXEC_TIMEOUT_SECONDS 覆盖。</summary>
    static int ExecSweepMinutes()
    {
        int v;
        return int.TryParse(Environment.GetEnvironmentVariable("SCR_EXEC_TIMEOUT_SECONDS"), out v) && v > 0
            ? Math.Max(1, v / 60) : 10;
    }

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);
        string? dataDir = null;
        bool autoPullMode = args.Any(a => a == "--auto-pull");
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--dbx-data" && i + 1 < args.Length) dataDir = args[i + 1];
        var dbx = new DbxStore(dataDir);
        Store = new AuditStore(dbx, PluginId);
        Svc = new Service(Store);
        AuditStore.PluginSchemaVersion = SchemaVersion;    // 结构自检用：期望的库结构版本
        AuditStore.PluginVersionText = PluginVersion;      // 只用于界面显示
        Log($"sidecar start v{PluginVersion}; args=[{string.Join(" ", args)}]; dbxStore={dbx.StorePath}; auditStore={Store.Describe()}");

        if (autoPullMode)
        {
            // 后台拉取进程：不读 stdin、不参与 DBX 协议；只按本机配置定时拉取
            Console.Error.WriteLine($"[sql-change-request] auto-pull daemon v{PluginVersion}");
            try { Svc.RunAutoPullDaemon(); } catch (Exception ex) { Log("daemon crashed: " + ex.Message); }
            return 0;
        }
        // 审核库升级放到后台：握手（plugin/initialize）之前绝不做 I/O —— DBX 对首个应答有超时，
        // 慢一点就整个后端被判死（界面就会一直“加载中”）。
        string provider = Store.Cfg.Provider;
        if (Store.ConfigFileExists && (provider == "mysql" || provider == "sqlite"))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                try
                {
                    Store.EnsureSchema();
                    // 侧车被关掉/机器重启会让单据永远停在「执行中」，后序环境一起被挡住 —— 启动即自愈
                    Svc.HealStuckRunning(ExecSweepMinutes());
                    // 之后每 60 秒再扫一遍：执行线程真卡死时，界面也不会一直显示「执行中」
                    HealTimer = new System.Threading.Timer(_ =>
                    {
                        try { Svc.HealStuckRunning(ExecSweepMinutes()); }
                        catch (Exception ex) { Log("heal: " + ex.Message.Split('\n')[0]); }
                    }, null, 60000, 60000);
                    Log("ensure schema / migrate done (background)");
                    // 结构对不代表代码里的 SQL 对得上（v1.0.56 的 1136 就是结构全绿、INSERT 少一个值）
                    var st = Svc.SelfTest();
                    Log("[selftest] " + System.Text.Json.JsonSerializer.Serialize(st));
                }
                catch (Exception ex)
                {
                    Log("ensure schema failed (background): " + ex.Message.Split('\n')[0]);
                }
            });
        }
        Console.Error.WriteLine($"[sql-change-request] sidecar started; dbx store = {dbx.StorePath}; audit store = {Store.Describe()}");

        // 自动拉取由**独立后台进程**执行（DBX 关掉也继续拉，否则 token 会因没人请求而过期）
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000);
            try { Svc.EnsureAutoPullDaemon(); } catch (Exception ex) { Log("ensure auto pull daemon failed: " + ex.Message); }
        });

        string? line;
        while ((line = await Console.In.ReadLineAsync()) != null)
        {
            if (line.Trim().Length == 0) continue;
            JsonNode? msg;
            try { msg = JsonNode.Parse(line); }
            catch (Exception ex) { Console.Error.WriteLine("[proto] bad json: " + ex.Message); continue; }
            if (msg == null) continue;
            var id = msg["id"];
            string method = msg["method"]?.GetValue<string>() ?? "";
            var prms = msg["params"];
            JsonNode? result = null;
            JsonObject? error = null;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                result = Dispatch(method, prms);
                sw.Stop();
                if (method != "health/ping") Log($"ok  {method} {sw.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[error] {method}: {ex.Message}");
                Log($"ERR {method}: {ex.Message.Split('\n')[0]}");
                error = new JsonObject { ["code"] = -32000, ["message"] = ex.Message };
            }
            if (id == null) continue; // notification
            var resp = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            if (error != null) resp["error"] = error;
            else resp["result"] = result ?? new JsonObject();
            Console.Out.WriteLine(resp.ToJsonString(J));
            Console.Out.Flush();
        }
        return 0;
    }

    static JsonNode? Dispatch(string method, JsonNode? p)
    {
        switch (method)
        {
            case "plugin/initialize":
                return ToNode(new
                {
                    protocolVersion = 1,
                    capabilities = new[] { "change-request", "approval", "execute", "audit" },
                    plugin = new { id = PluginId, version = PluginVersion },
                });

            case "health/ping":
                return ToNode(new
                {
                    ok = true, pluginId = PluginId, version = PluginVersion,
                    host = Environment.MachineName, storePath = Store.Dbx.StorePath, auditStore = Store.Describe(),
                    logPath = Path.Combine(Store.PluginDir, "sidecar.log"),
                });

            case "dbx/listConnections":
                return ToNode(Svc.Connections(p?["refresh"]?.GetValue<bool>() ?? false));

            case "store/status":
                return ToNode(Svc.Status());

            case "store/overview":
                return ToNode(Svc.Overview());

            case "store/databases":
                return ToNode(Svc.Databases(Str(p, "connectionId")));

            case "store/configure":
            {
                var cfg = CfgOf(p, "mysql");
                return ToNode(Svc.Configure(cfg, p?["initSchema"]?.GetValue<bool>() ?? false, PasswordOf(p)));
            }

            case "store/schemaCheck":
            {
                // 结构自检只看 DDL；再附一道「代码 SQL 能否真写进这张表」的运行时自检
                var rep = ToNode(Svc.SchemaCheck(Auth(method, p)));
                if (rep is JsonObject jo) jo["selfTest"] = ToNode(Svc.SelfTest());
                return rep;
            }

            case "store/schemaUpgrade":
                return ToNode(Svc.SchemaUpgrade(Auth(method, p)));

            case "store/exportBundle":
                return ToNode(Svc.ExportBundle(Auth(method, p), p?["includePassword"]?.GetValue<bool>() ?? true));

            case "store/migrate":
            {
                var s2 = Auth(method, p);
                return ToNode(Svc.MigrateStore(s2, CfgOf(p, "mysql"), PasswordOf(p)));
            }

            case "store/importBundle":
                return ToNode(Svc.ImportBundle(StrOf(p, "bundle", "")));

            case "store/test":
                return ToNode(Svc.TestConnection(CfgOf(p, "mysql"), PasswordOf(p)));

            case "store/init":
                return ToNode(Svc.Init(
                    StrOf(p, "username", "admin"),
                    StrOf(p, "password", ""),
                    StrOf(p, "displayName", "")));

            /* ---------------- 认证 ---------------- */
            case "auth/login":
            {
                bool hasConn = p?["connection"] != null && p!["connection"]!.GetValueKind() == System.Text.Json.JsonValueKind.Object;
                var conn = hasConn ? CfgOf(p, "mysql") : null;
                // 注意：这里只认 connection.password —— 顶层的 password 是“用户登录口令”，两者不能混
                return ToNode(Svc.Login(Str(p, "username"), Str(p, "password"), conn, ConnPasswordOf(p)));
            }

            case "auth/logout":
            {
                var s = Auth(method, p);
                Svc.Logout(s);
                return ToNode(new { ok = true });
            }

            case "auth/me":
            {
                var s = Auth(method, p);
                return ToNode(new { user = s.User, host = s.Host, store = Store.Describe() });
            }

            case "auth/changePassword":
            {
                var s = Auth(method, p);
                return ToNode(Svc.ChangePassword(s, Str(p, "oldPassword"), Str(p, "newPassword")));
            }

            /* ---------------- 用户 ---------------- */
            case "user/list":
                return ToNode(new { users = Svc.Users(Auth(method, p)) });

            case "user/save":
            {
                var s = Auth(method, p);
                var u = p?["user"]?.Deserialize<UserDto>(J) ?? throw new InvalidOperationException("缺少 user 参数");
                return ToNode(Svc.SaveUser(s, u, p?["password"]?.GetValue<string>()));
            }

            case "user/delete":
                return ToNode(Svc.DeleteUser(Auth(method, p), Str(p, "id")));

            case "user/batchAdd":
                return ToNode(Svc.BatchAddUsers(Auth(method, p), StrOf(p, "text", ""), Strs(p, "roles"),
                    p?["mustChangePwd"]?.GetValue<bool>() ?? true));

            /* ---------------- 环境 ---------------- */
            case "env/list":
                return ToNode(new
                {
                    envs = Svc.Envs(Auth(method, p), p?["onlyEnabled"]?.GetValue<bool>() ?? false),
                    roles = Roles.All,
                });

            case "env/dbs":
                return ToNode(new
                {
                    dbs = Svc.EnvDbs(Auth(method, p), Str(p, "envId"), p?["onlyEnabled"]?.GetValue<bool>() ?? false),
                });

            case "env/dbSave":
            {
                var s = Auth(method, p);
                var d = p?["db"]?.Deserialize<EnvDbDto>(J) ?? throw new InvalidOperationException("缺少 db 参数");
                return ToNode(Svc.SaveEnvDb(s, d, PasswordOf(p), p?["clearPwd"]?.GetValue<bool>() ?? false));
            }

            case "env/dbDelete":
                return ToNode(Svc.DeleteEnvDb(Auth(method, p), Str(p, "id")));

            case "env/discoverDbs":
                return ToNode(Svc.DiscoverDbs(Auth(method, p), Str(p, "connName")));

            case "env/tables":
                return ToNode(Svc.EnvTables(Auth(method, p), Str(p, "envId"), Strs(p, "dbNames")));

            case "env/save":
            {
                var s = Auth(method, p);
                var e = p?["env"]?.Deserialize<EnvDto>(J) ?? throw new InvalidOperationException("缺少 env 参数");
                return ToNode(Svc.SaveEnv(s, e, PasswordOf(p), p?["clearPwd"]?.GetValue<bool>() ?? false));
            }

            case "env/delete":
                return ToNode(Svc.DeleteEnv(Auth(method, p), Str(p, "id")));

            case "env/copy":
                return ToNode(Svc.CopyEnv(Auth(method, p), Str(p, "id"), StrOf(p, "code", ""), StrOf(p, "name", ""),
                    p?["copyDbs"]?.GetValue<bool>() ?? true));

            case "env/dbCopy":
                return ToNode(Svc.CopyEnvDb(Auth(method, p), Str(p, "id"), StrOf(p, "dbName", ""), IntOf(p, "shard", 0)));

            case "env/test":
            {
                string host = StrOf(p, "host", "");
                string connName = StrOf(p, "connName", "");
                return ToNode(Svc.TestEnv(Auth(method, p), StrOf(p, "envId", ""), host, IntOf(p, "port", 3306),
                    StrOf(p, "user", ""), connName, PasswordOf(p)));
            }

            case "local/map":
                return ToNode(Svc.LocalConnMap(Auth(method, p)));

            /* ---------------- 级别字典 / 审批流程 ---------------- */
            case "level/list":
                return ToNode(new { levels = Svc.Levels(Auth(method, p)) });

            case "level/save":
                return ToNode(Svc.SaveLevel(Auth(method, p), StrOf(p, "id", ""), StrOf(p, "code", ""), IntOf(p, "sortNo", 100)));

            case "level/delete":
                return ToNode(Svc.DeleteLevel(Auth(method, p), StrOf(p, "id", ""), StrOf(p, "code", "")));

            case "flow/list":
                return ToNode(new { flows = Svc.Flows(Auth(method, p)) });

            case "flow/save":
            {
                var s = Auth(method, p);
                var f = p?["flow"]?.Deserialize<FlowDto>(J) ?? throw new InvalidOperationException("缺少 flow 参数");
                return ToNode(Svc.SaveFlow(s, f));
            }

            case "flow/delete":
                return ToNode(Svc.DeleteFlow(Auth(method, p), Str(p, "id")));

            case "module/list":
                return ToNode(new { modules = Svc.Modules(Auth(method, p)) });

            case "module/save":
                return ToNode(Svc.SaveModule(Auth(method, p), StrOf(p, "id", ""), StrOf(p, "code", ""),
                    StrOf(p, "name", ""), IntOf(p, "sortNo", 100), p?["defaultFlowId"]?.GetValue<string>()));

            case "module/batchDelete":
                return ToNode(Svc.BatchDeleteModules(Auth(method, p), Strs(p, "ids")));

            case "module/delete":
                return ToNode(Svc.DeleteModule(Auth(method, p), StrOf(p, "id", ""), StrOf(p, "code", "")));

            case "local/setAlias":
                return ToNode(Svc.SetLocalAlias(Auth(method, p), StrOf(p, "key", ""), StrOf(p, "connName", "")));
            case "env/databases":
                return ToNode(Svc.EnvDatabases(Str(p, "connName")));

            /* ---------------- 申请 ---------------- */
            case "request/check":
                return ToNode(Svc.Check(Auth(method, p), p?["envId"]?.GetValue<string>() ?? "", p?["sql"]?.GetValue<string>() ?? "",
                    StrOf(p, "moduleCode", ""), Strs(p, "dbNames"), p?["dryRun"]?.GetValue<bool>() ?? false,
                    StrOf(p, "requestId", ""), p?["parallel"]?.GetValue<int>() ?? 0));

            case "request/create":
                return ToNode(Svc.CreateRequest(Auth(method, p),
                    p?["title"]?.GetValue<string>() ?? "", Str(p, "envId"),
                    Strs(p, "dbNames"), p?["moduleCode"]?.GetValue<string>() ?? "", Strs(p, "tables"),
                    p?["sql"]?.GetValue<string>() ?? "", p?["rollbackSql"]?.GetValue<string>() ?? "",
                    p?["reason"]?.GetValue<string>() ?? "", p?["submit"]?.GetValue<bool>() ?? true));

            case "request/update":
                return ToNode(Svc.UpdateDraft(Auth(method, p), Str(p, "id"),
                    p?["title"]?.GetValue<string>() ?? "", Strs(p, "dbNames"), p?["moduleCode"]?.GetValue<string>() ?? "",
                    Strs(p, "tables"), p?["sql"]?.GetValue<string>() ?? "", p?["rollbackSql"]?.GetValue<string>() ?? "",
                    p?["reason"]?.GetValue<string>() ?? "", p?["submit"]?.GetValue<bool>() ?? true));

            case "request/counts":
                return ToNode(Svc.Counts(Auth(method, p)));

            case "request/list":
                // 分页在服务端做（默认 100 条/页，避免数据一多前端慢）；status/envId 支持逗号分隔多选
                return ToNode(Svc.RequestPage(Auth(method, p),
                    p?["scope"]?.GetValue<string>() ?? "mine", p?["status"]?.GetValue<string>() ?? "",
                    p?["envId"]?.GetValue<string>() ?? "", p?["keyword"]?.GetValue<string>() ?? "",
                    p?["limit"]?.GetValue<int>() ?? 0, p?["page"]?.GetValue<int>() ?? 1,
                    p?["pageSize"]?.GetValue<int>() ?? 50,
                    p?["sortBy"]?.GetValue<string>() ?? "created", p?["sortDir"]?.GetValue<string>() ?? "desc"));

            case "request/get":
                return ToNode(Svc.GetRequest(Auth(method, p), Str(p, "id")));

            case "request/approve":
                return ToNode(Svc.Approve(Auth(method, p), Str(p, "id"), p?["comment"]?.GetValue<string>() ?? ""));

            case "request/reject":
                return ToNode(Svc.Reject(Auth(method, p), Str(p, "id"), p?["comment"]?.GetValue<string>() ?? ""));

            case "request/submit":
                return ToNode(Svc.SubmitDraft(Auth(method, p), Str(p, "id")));

            case "request/withdraw":
                return ToNode(Svc.Withdraw(Auth(method, p), Str(p, "id"), p?["comment"]?.GetValue<string>() ?? ""));

            case "request/cancel":
                return ToNode(Svc.Cancel(Auth(method, p), Str(p, "id"), p?["comment"]?.GetValue<string>() ?? ""));

            case "request/batchApprove":
                return ToNode(Svc.BatchApprove(Auth(method, p), Strs(p, "ids"), Str(p, "envId"),
                    StrOf(p, "comment", "")));

            case "request/batchAnalyze":
                return ToNode(Svc.BatchAnalyze(Auth(method, p), Strs(p, "ids"), Str(p, "envId"),
                    p?["dryRun"]?.GetValue<bool>() ?? true, p?["allowApproved"]?.GetValue<bool>() ?? false));

            case "request/executeStart":
                return ToNode(Svc.ExecuteStart(Auth(method, p), Str(p, "id"),
                    p?["dryRun"]?.GetValue<bool>() ?? false, p?["stopOnError"]?.GetValue<bool>() ?? true,
                    p?["parallel"]?.GetValue<int>() ?? 0));

            case "request/executeStatus":
                return ToNode(Svc.ExecuteStatus(Auth(method, p), Str(p, "id")));

            case "request/execute":
                return ToNode(Svc.Execute(Auth(method, p), Str(p, "id"),
                    p?["dryRun"]?.GetValue<bool>() ?? false, p?["stopOnError"]?.GetValue<bool>() ?? true,
                    p?["parallel"]?.GetValue<int>() ?? 0));

            case "request/resetStuck":
                return ToNode(Svc.ResetStuck(Auth(method, p)));

            case "request/progress":
                // 详情页每 3 秒轮询：只回状态 + 进度，不拉整张单据
                return ToNode(Svc.ProgressInfo(Auth(method, p), Str(p, "id")));

            case "audit/list":
                return ToNode(Svc.AuditPage(Auth(method, p), p?["keyword"]?.GetValue<string>() ?? "",
                    p?["page"]?.GetValue<int>() ?? 1, p?["pageSize"]?.GetValue<int>() ?? 50));

            /* ---------------- 审核库导入/导出 ---------------- */
            case "tool/query":
                return ToNode(Svc.AggQuery(Auth(method, p), Str(p, "envId"), Str(p, "dbName"),
                    p?["sql"]?.GetValue<string>() ?? ""));

            case "tool/accountQuery":
                return ToNode(Svc.AccountQuery(Auth(method, p), Str(p, "envId"), p?["keyword"]?.GetValue<string>() ?? ""));

            case "tool/glsQuery":
                return ToNode(Svc.GlsQuery(Auth(method, p), Str(p, "envId"), p?["value"]?.GetValue<string>() ?? ""));
            /* 账户全景查询（原「账户全景查询」插件）：登录即可用，不要求管理员 */
            case "tool/panorama":
                return ToNode(Svc.PanoramaQuery(Auth(method, p), Str(p, "envId"),
                    p?["key"]?.GetValue<string>() ?? "", p?["keyType"]?.GetValue<string>() ?? "auto",
                    Strs(p, "layers"), p?["corp"]?.GetValue<bool>() ?? true,
                    IntOf(p, "maxRows", 50), p?["includeEmpty"]?.GetValue<bool>() ?? false));

            /* 全景结果里的「查看明细」（等价原插件 query/table） */
            case "tool/panoramaTable":
                return ToNode(Svc.PanoramaTable(Auth(method, p), Str(p, "envId"),
                    p?["key"]?.GetValue<string>() ?? "", p?["keyType"]?.GetValue<string>() ?? "auto",
                    Str(p, "table"), Strs(p, "dbs"), IntOf(p, "limit", 50)));

            /* 交易 trace 查询（原 txn-trace 插件）：登录即可用，不要求管理员 */
            case "tool/trace":
                return ToNode(Svc.TraceQuery(Auth(method, p), Str(p, "envId"),
                    p?["key"]?.GetValue<string>() ?? p?["transTrackNo"]?.GetValue<string>() ?? "",
                    p?["keyType"]?.GetValue<string>() ?? "auto",
                    p?["includeReport"]?.GetValue<bool>() ?? false,
                    Strs(p, "dbs"), Strs(p, "sourceRoots"), p?["traceCode"]?.GetValue<bool>(),
                    IntOf(p, "maxSteps", 0)));

            case "tool/traceCfgGet":
                return ToNode(Svc.TraceCfgGet(Auth(method, p)));

            case "tool/traceCfgSave":
                return ToNode(Svc.TraceCfgSave(Auth(method, p),
                    p?["json"]?.GetValue<string>() ?? p?["settings"]?.ToJsonString() ?? ""));

            case "tool/traceReport":
                return ToNode(Svc.TraceReport(Auth(method, p),
                    p?["analysis"]?.ToJsonString() ?? "", StrOf(p, "path", ""),
                    p?["withHtml"]?.GetValue<bool>() ?? false));

            case "tool/traceReindex":
                return ToNode(Svc.TraceReindex(Auth(method, p), Strs(p, "sourceRoots")));

            /* ---------------- 关联调用分析（对照表 × 各环境 tb_online_in_log） ---------------- */
            case "assoc/config":
                return ToNode(Svc.AssocConfig(Auth(method, p)));

            case "assoc/upload":
                return ToNode(Svc.AssocUpload(Auth(method, p), StrOf(p, "fileName", ""), StrOf(p, "base64", "")));

            case "assoc/start":
                return ToNode(Svc.AssocStart(Auth(method, p), StrOf(p, "excelPath", ""),
                    Strs(p, "envIds"), p?["dims"]?.ToJsonString() ?? "", StrOf(p, "timeColumn", ""),
                    StrOf(p, "aliases", "")));

            case "assoc/progress":
                return ToNode(Svc.AssocProgress(Auth(method, p), StrOf(p, "jobId", "")));

            case "update/check":
                // 只读检查：不要求登录（登录页也能看到有没有新版本）
                return ToNode(Svc.UpdateCheck(null));
            case "update/info":
                // 本机更新设置：不要求登录
                return ToNode(Svc.UpdateInfo());
            case "update/setUrl":
                // 本机设置：不要求管理员、不要求登录
                return ToNode(Svc.UpdateSetUrl(null, StrOf(p, "url", ""),
                    StrOf(p, "token", ""), p?["clearToken"]?.GetValue<bool>() ?? false));
            case "update/install":
                // 任何人都可以给自己这台机器装新版本
                return ToNode(Svc.UpdateInstall(null));

            case "stats/change":
                return ToNode(Svc.ChangeStats(Auth(method, p), p?["days"]?.GetValue<int>() ?? 1,
                    StrOf(p, "from", ""), StrOf(p, "to", "")));

            case "audit/export":
                return ToNode(Svc.AuditExport(Auth(method, p),
                    p?["includeBills"]?.GetValue<bool>() ?? false, p?["includeAudit"]?.GetValue<bool>() ?? false,
                    StrOf(p, "dir", "")));

            case "audit/importStart":
                return ToNode(Svc.AuditImportStart(Auth(method, p), p?["text"]?.GetValue<string>() ?? "",
                    p?["replace"]?.GetValue<bool>() ?? false, StrOf(p, "path", "")));

            case "audit/importStatus":
                return ToNode(Svc.AuditImportStatus(Auth(method, p), StrOf(p, "jobId", "")));

            /* ---------------- 缺陷管理（测试域：导入 / 列表 / 分析 / 内网拉取） ---------------- */
            case "schemaChange/detail":
                return ToNode(Svc.TableChangeDetail(Auth(method, p), Strs(p, "envCodes"), Strs(p, "modules"),
                    Strs(p, "dbNames"), StrOf(p, "from", ""), StrOf(p, "to", ""),
                    StrOf(p, "table", ""), StrOf(p, "column", ""), StrOf(p, "applicant", ""),
                    BoolOf(p, "firstShard", true),
                    p?["page"]?.GetValue<int>() ?? 1, p?["pageSize"]?.GetValue<int>() ?? 100));
            case "schemaChange/detailCsv":
                return ToNode(Svc.TableChangeDetailCsv(Auth(method, p), Strs(p, "envCodes"), Strs(p, "modules"),
                    Strs(p, "dbNames"), StrOf(p, "from", ""), StrOf(p, "to", ""),
                    StrOf(p, "table", ""), StrOf(p, "column", ""), StrOf(p, "applicant", ""),
                    BoolOf(p, "firstShard", true), StrOf(p, "path", "")));

            case "schemaChange/daily":
                return ToNode(Svc.TableChangeDaily(Auth(method, p), StrOf(p, "from", ""), StrOf(p, "to", ""),
                    StrOf(p, "envCode", ""), Strs(p, "envCodes"), StrOf(p, "dbName", ""), Strs(p, "dbNames")));

            case "schemaChange/backfill":
                return ToNode(Svc.TableChangeBackfill(Auth(method, p), p?["days"]?.GetValue<int>() ?? 30));

            case "schemaChange/list":
                return ToNode(Svc.TableChanges(Auth(method, p), StrOf(p, "requestId", ""), StrOf(p, "table", ""),
                    StrOf(p, "dbName", ""), StrOf(p, "keyword", ""), p?["page"]?.GetValue<int>() ?? 1,
                    p?["pageSize"]?.GetValue<int>() ?? 20, StrOf(p, "from", ""), StrOf(p, "to", "")));

            case "bug/preview":
                return ToNode(Svc.BugPreview(Auth(method, p), StrOf(p, "path", ""), StrOf(p, "fileName", ""), StrOf(p, "base64", "")));

            case "bug/import":
                return ToNode(Svc.BugImport(Auth(method, p), StrOf(p, "path", ""), StrOf(p, "fileName", ""), StrOf(p, "base64", ""),
                    p?["selected"]?.Deserialize<List<BugScopeSel>>(J) ?? new List<BugScopeSel>()));

            case "bug/batches":
                return ToNode(Svc.BugBatches(Auth(method, p), p?["page"]?.GetValue<int>() ?? 1, p?["pageSize"]?.GetValue<int>() ?? 20));

            case "bug/batchDeleteMany":
                return ToNode(Svc.BugBatchDeleteMany(Auth(method, p), Strs(p, "ids")));

            case "bug/batchInserted":
                return ToNode(Svc.BugBatchInserted(Auth(method, p), Str(p, "id")));

            case "bug/batchDelete":
                return ToNode(Svc.BugBatchDelete(Auth(method, p), Str(p, "id")));

            case "bug/list":
                return ToNode(Svc.BugPage(Auth(method, p), p?["page"]?.GetValue<int>() ?? 1, p?["pageSize"]?.GetValue<int>() ?? 20,
                    Strs(p, "statuses"), Strs(p, "severities"), Strs(p, "types"), StrOf(p, "handler", ""),
                    StrOf(p, "projectId", ""), Strs(p, "scenarioNames"), StrOf(p, "keyword", ""),
                    p?["days"]?.GetValue<int>() ?? 0, StrOf(p, "phase", ""), Strs(p, "ids"), Strs(p, "handlers"),
                    Strs(p, "projects"), Strs(p, "systems")));

            case "bug/get":
                return ToNode(Svc.BugGet(Auth(method, p), Str(p, "id")));

            case "bug/update":
                return ToNode(Svc.BugUpdate(Auth(method, p), Str(p, "id"),
                    p?["localNote"]?.GetValue<string>() ?? "", p?["testPhase"]?.GetValue<string>() ?? "",
                    p?["manualVerdict"]?.GetValue<string>(), p?["manualVerdictNote"]?.GetValue<string>()));

            case "bug/verdictOptions":
                Auth(method, p);
                return ToNode(Svc.BugVerdictOptions());

            case "bug/options":
                return ToNode(Svc.BugOptions(Auth(method, p)));

            case "bug/stats":
                return ToNode(Svc.BugStats(Auth(method, p), p?["days"]?.GetValue<int>() ?? 0, Strs(p, "scenarioNames"),
                    Strs(p, "projects"), Strs(p, "systems")));

            case "bug/report":
                return ToNode(Svc.BugReport(Auth(method, p), StrOf(p, "from", ""), StrOf(p, "to", ""),
                    Strs(p, "scenarios"), Strs(p, "projects"), Strs(p, "systems"),
                    BoolOf(p, "fetchDetail", false), StrOf(p, "path", ""), p?["maxDetail"]?.GetValue<int>() ?? 200));

            case "bug/daily":
                return ToNode(Svc.BugDaily(Auth(method, p), StrOf(p, "scenario", ""), Strs(p, "projects"),
                    Strs(p, "systems"), StrOf(p, "groupBy", "project"), StrOf(p, "from", ""), StrOf(p, "to", "")));

            case "bug/pullConfig":
                return ToNode(Svc.BugPullConfig(Auth(method, p)));

            case "bug/pullSave":
                return ToNode(Svc.BugPullSave(Auth(method, p), StrOf(p, "baseUrl", ""), StrOf(p, "bearerToken", ""),
                    p?["pageNum"]?.GetValue<int>() ?? 1, p?["pageSize"]?.GetValue<int>() ?? 10000, StrOf(p, "bpName", ""),
                    p?["autoEnabled"]?.GetValue<bool>() ?? false, p?["autoMinutes"]?.GetValue<int>() ?? 5,
                    StrOf(p, "detailUrl", ""), StrOf(p, "loginUser", ""), StrOf(p, "loginPwd", "")));

            case "bug/pullRelogin":
                return ToNode(Svc.BugPullRelogin(Auth(method, p)));

            case "bug/pullParseUrl":
                return ToNode(Svc.BugPullParseUrl(Auth(method, p), p?["url"]?.GetValue<string>() ?? ""));

            case "bug/pullParseCurl":
                return ToNode(Svc.BugPullParseCurl(Auth(method, p), p?["curl"]?.GetValue<string>() ?? ""));

            case "bug/pullStart":
                return ToNode(Svc.BugPullStart(Auth(method, p)));

            case "bug/pullStatus":
                return ToNode(Svc.BugPullStatus(Auth(method, p), StrOf(p, "jobId", "")));

            case "bug/dictList":
                return ToNode(Svc.BugDictList(Auth(method, p)));

            case "bug/dictSave":
                return ToNode(Svc.BugDictSave(Auth(method, p), StrOf(p, "id", ""), StrOf(p, "kind", ""),
                    StrOf(p, "code", ""), StrOf(p, "label", ""), p?["sortNo"]?.GetValue<int>() ?? 100));

            case "bug/dictImport":
                return ToNode(Svc.BugDictImport(Auth(method, p), StrOf(p, "kind", ""), p?["text"]?.GetValue<string>() ?? ""));

            case "bug/dictDelete":
                return ToNode(Svc.BugDictDelete(Auth(method, p), Str(p, "id")));

            case "bug/pullLog":
                return ToNode(Svc.BugPullLog(Auth(method, p), p?["maxKb"]?.GetValue<int>() ?? 64));

            case "bug/pullProbe":
                return ToNode(Svc.BugPullProbe(Auth(method, p)));

            /* ---------------- 数据备份 / 数据清理 / 索引维护（管理员） ---------------- */
            case "backup/tables":
                return ToNode(Svc.BackupTables(Auth(method, p)));

            case "backup/purgeStart":
                return ToNode(Svc.PurgeStart(Auth(method, p), Strs(p, "tables"),
                    IntOf(p, "months", 12), p?["dryRun"]?.GetValue<bool>() ?? false));

            case "backup/purgeStatus":
                return ToNode(Svc.PurgeStatus(Auth(method, p), StrOf(p, "jobId", "")));

            case "index/check":
                return ToNode(Svc.IndexCheck(Auth(method, p)));

            case "index/optimize":
                return ToNode(Svc.IndexOptimize(Auth(method, p), p?["dryRun"]?.GetValue<bool>() ?? false));

            case "audit/import":
                return ToNode(Svc.AuditImport(Auth(method, p), p?["text"]?.GetValue<string>() ?? "",
                    p?["replace"]?.GetValue<bool>() ?? false,
                    p?["includeBills"]?.GetValue<bool>() ?? true, p?["includeAudit"]?.GetValue<bool>() ?? true,
                    StrOf(p, "path", "")));

            /* ---------------- 审核库导入/导出 ---------------- */
            /* ---------------- 流程申请配置 ---------------- */
            case "pipeline/list":
                return ToNode(new { pipelines = Svc.Pipelines(Auth(method, p), p?["all"]?.GetValue<bool>() ?? false) });

            case "pipeline/save":
                return ToNode(Svc.SavePipeline(Auth(method, p), StrOf(p, "id", ""), StrOf(p, "name", ""),
                    StrOf(p, "moduleCode", ""), StrOf(p, "moduleName", ""), Strs(p, "envIds"),
                    p?["enabled"]?.GetValue<bool>() ?? true, StrOf(p, "remark", ""), Strs(p, "moduleCodes"),
                    p?["sortNo"]?.GetValue<int>() ?? 100));

            case "pipeline/delete":
                return ToNode(Svc.DeletePipeline(Auth(method, p), Str(p, "id")));

            /* ---------------- 批量下发（环境链） ---------------- */
            case "rollout/check":
                return ToNode(Svc.CheckRollout(Auth(method, p), Strs(p, "envIds"),
                    p?["moduleCode"]?.GetValue<string>() ?? "", p?["sql"]?.GetValue<string>() ?? "", EnvModules(p)));

            case "rollout/create":
                return ToNode(Svc.CreateRollout(Auth(method, p),
                    p?["title"]?.GetValue<string>() ?? "", Strs(p, "envIds"), p?["moduleCode"]?.GetValue<string>() ?? "",
                    Strs(p, "tables"), p?["sql"]?.GetValue<string>() ?? "", p?["rollbackSql"]?.GetValue<string>() ?? "",
                    p?["reason"]?.GetValue<string>() ?? "", p?["submit"]?.GetValue<bool>() ?? true, EnvModules(p), StrOf(p, "source", "batch"),
                    p?["splitByModule"]?.GetValue<bool>() ?? false));

            case "rollout/list":
                // 批量申请列表同样服务端分页（默认 100 条/页）
                return ToNode(Svc.RolloutPage(Auth(method, p),
                    p?["scope"]?.GetValue<string>() ?? "mine", p?["keyword"]?.GetValue<string>() ?? "",
                    p?["page"]?.GetValue<int>() ?? 1, p?["pageSize"]?.GetValue<int>() ?? 50));

            case "rollout/get":
                return ToNode(Svc.GetRollout(Auth(method, p), Str(p, "id")));

            case "rollout/abort":
                return ToNode(Svc.AbortRollout(Auth(method, p), Str(p, "id"), p?["comment"]?.GetValue<string>() ?? ""));

            case "rollout/skip":
                return ToNode(Svc.SkipChild(Auth(method, p), Str(p, "requestId"), p?["comment"]?.GetValue<string>() ?? ""));

            /* ---------------- 文件导出 ---------------- */
            case "file/export":
            {
                Auth(method, p);
                var files = p?["files"]?.AsArray() ?? new JsonArray();
                var written = new List<string>();
                foreach (var f in files)
                {
                    string path = f?["path"]?.GetValue<string>() ?? "";
                    string content = f?["content"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("导出路径为空");
                    if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("导出路径必须是绝对路径: " + path);
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext != ".sql" && ext != ".md" && ext != ".txt" && ext != ".json") throw new InvalidOperationException("只允许导出 .sql/.md/.txt/.json 文件: " + path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, content, new UTF8Encoding(false));
                    written.Add(path);
                }
                return ToNode(new { written });
            }

            default:
                throw new InvalidOperationException("未知方法: " + method);
        }
    }

    /// <summary>诊断日志：写 &lt;插件数据目录&gt;/sidecar.log（DBX 里看不到 sidecar 的 stderr，只能落文件）。</summary>
    internal static void Log(string msg)
    {
        try
        {
            string path = Path.Combine(Store.PluginDir, "sidecar.log");
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 512 * 1024) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch { /* 日志失败绝不影响协议 */ }
    }

    /// <summary>取会话；若该用户被要求“首次登录改密码”，除改密/退出/查看自身外一律拦住。</summary>
    static Session Auth(string method, JsonNode? p)
    {
        var s = Svc.Require(Token(p));
        if (s.User.MustChangePwd
            && method != "auth/changePassword" && method != "auth/logout" && method != "auth/me")
            throw new InvalidOperationException("首次登录（或管理员重置过密码）需要先修改密码，改完才能使用其他功能");
        Svc.RequireMinVersion();   // 强制更新：本机版本低于最低要求时，登录后的所有操作都被拦下
        return s;
    }

    /// <summary>
    /// 逐环境的选择：[{envId, moduleCode, dbNames:[...]}]。
    /// moduleCode 决定打哪个模块的库；dbNames 可选，给定时只对这几个库下发（空 = 该模块全部库）。
    /// </summary>
    static Dictionary<string, EnvPick>? EnvModules(JsonNode? p)
    {
        var arr = p?["envModules"] as JsonArray;
        if (arr == null || arr.Count == 0) return null;
        var map = new Dictionary<string, EnvPick>();
        foreach (var it in arr)
        {
            var eid = it?["envId"]?.GetValue<string>() ?? "";
            var mod = it?["moduleCode"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(eid)) continue;
            var pick = new EnvPick { Module = mod };
            if (it?["dbNames"] is JsonArray dbs)
                foreach (var d in dbs) { var dv = d?.GetValue<string>() ?? ""; if (!string.IsNullOrWhiteSpace(dv)) pick.DbNames.Add(dv); }
            if (!string.IsNullOrWhiteSpace(mod) || pick.DbNames.Count > 0) map[eid] = pick;
        }
        return map.Count == 0 ? null : map;
    }

    static string Token(JsonNode? p) => p?["token"]?.GetValue<string>() ?? "";

    static string StrOf(JsonNode? p, string key, string def)
    {
        var v = p?[key];
        if (v == null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) return def;
        return v.GetValue<string>();
    }

    static bool BoolOf(JsonNode? p, string key, bool def)
    {
        var v = p?[key];
        if (v == null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) return def;
        try { return v.GetValue<bool>(); } catch { }
        string t = v.ToString();
        if (t.Equals("1", StringComparison.OrdinalIgnoreCase) || t.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Equals("0", StringComparison.OrdinalIgnoreCase) || t.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        return def;
    }

    static int IntOf(JsonNode? p, string key, int def)
    {
        var v = p?[key];
        if (v == null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) return def;
        if (v.GetValueKind() == System.Text.Json.JsonValueKind.Number) return v.GetValue<int>();
        return int.TryParse(v.GetValue<string>(), out int n) ? n : def;
    }

    /// <summary>审核库连接信息：直接给字段，或放在 params.connection 对象里。</summary>
    static StoreConfig CfgOf(JsonNode? p, string defaultProvider)
    {
        var c = p?["connection"] ?? p;
        return new StoreConfig
        {
            Provider = StrOf(c, "provider", defaultProvider),
            Host = StrOf(c, "host", "").Trim(),
            Port = IntOf(c, "port", 3306),
            Username = StrOf(c, "username", "").Trim(),
            Database = StrOf(c, "database", "").Trim(),
            ConnectionId = StrOf(c, "connectionId", ""),
            ConnectionName = StrOf(c, "connectionName", ""),
            SqlitePath = StrOf(c, "sqlitePath", ""),
            AutoCreateDatabase = c?["autoCreateDatabase"]?.GetValue<bool>() ?? true,
        };
    }

    /// <summary>审核库连接的口令：只认 connection.password（顶层的 password 是用户登录口令）。</summary>
    static string? ConnPasswordOf(JsonNode? p)
    {
        var v = p?["connection"]?["password"];
        if (v == null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) return null;
        string s = v.GetValue<string>();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>口令：优先 params.password，其次 params.connection.password。</summary>
    static string? PasswordOf(JsonNode? p)
    {
        var v = p?["password"];
        if (v == null) v = p?["connection"]?["password"];
        if (v == null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) return null;
        string s = v.GetValue<string>();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    static List<string> Strs(JsonNode? p, string key)
    {
        var list = new List<string>();
        var arr = p?[key]?.AsArray();
        if (arr != null)
            foreach (var x in arr)
                if (x != null && x.GetValueKind() != System.Text.Json.JsonValueKind.Null)
                    list.Add(x.GetValue<string>());
        return list;
    }
    static string Str(JsonNode? p, string key)
    {
        var v = p?[key];
        if (v == null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) throw new InvalidOperationException("缺少参数: " + key);
        return v.GetValue<string>();
    }
    static JsonNode? ToNode(object o) => JsonSerializer.SerializeToNode(o, J);
}
