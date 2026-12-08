using System.Text;
using SqlChangeRequest.Assoc;

namespace SqlChangeRequest;

/// <summary>
/// 「关联调用」分析的后端（RPC：assoc/config、assoc/upload、assoc/start、assoc/progress）。
///
/// 流程：读对照表（内置 xlsx 或上传的文件）→ 按所选环境解析出全部模块/分片库 →
/// 后台并发查每个库的 tb_online_in_log（不阻塞桥的 120 秒）→ 生成 HTML 报告。
/// 目标库连不通只记该库的错误，不影响其它库。
/// </summary>
public sealed partial class Service
{
    sealed class AssocJob
    {
        public string State = "running";     // running | done | error
        public string Message = "准备中…";
        public int Done, Total;
        public object? Result;
        public string Error = "";
        public DateTime StartAt = DateTime.Now;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AssocJob> AssocJobs = new();

    // 内置对照表解析结果缓存：按 (路径, 修改时间) 失效，界面每次进来问 config 也不用重解 2171 行
    static readonly object AssocSheetGate = new();
    static string _assocSheetPath = "";
    static DateTime _assocSheetAt = DateTime.MinValue;
    static AssocSheetData? _assocSheetCache;

    /* ============================ ① 内置对照表 ============================ */

    /// <summary>读内置对照表的状态（界面上「内置表：… 数据行 N，系统号 M 个」那一行）。</summary>
    public object AssocConfig(Session s)
    {
        string path = AssocDefaultExcel();
        bool exists = File.Exists(path);
        int rows = 0, systems = 0;
        string error = "";
        if (exists)
        {
            try
            {
                var data = AssocSheetCached(path);
                rows = data.DataRows;
                systems = data.Systems.Count;
            }
            catch (Exception ex) { error = ex.Message.Split('\n')[0]; }
        }
        else error = "内置对照表不存在：" + path;
        string aliasText = AssocLoadAliasText();
        return new
        {
            ok = error.Length == 0,
            defaultPath = path,
            sheet = AssocDefaults.SheetName,
            rows,
            systems,
            exists,
            error,
            aliases = aliasText,
            aliasesDefault = AssocDefaultAliases,
        };
    }

    /// <summary>内置对照表的路径：从 sidecar 所在目录往上找 assets/assoc/（插件包里 exe 在 bin/windows-x64）。</summary>
    public static string AssocDefaultExcel()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? loose = null;
        for (int i = 0; i < 7 && dir != null; i++, dir = dir.Parent)
        {
            string assoc = Path.Combine(dir.FullName, "assets", "assoc");
            string exact = Path.Combine(assoc, AssocDefaults.ExcelFile);
            if (File.Exists(exact)) return exact;
            if (loose == null && Directory.Exists(assoc))
            {
                var any = Directory.GetFiles(assoc, "*.xlsx").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (any != null) loose = any;
            }
            // 开发态（dotnet run 于 backend-src）也认得仓库根目录
            if (File.Exists(Path.Combine(dir.FullName, "sqlcr", "assets", "assoc", AssocDefaults.ExcelFile)))
                return Path.Combine(dir.FullName, "sqlcr", "assets", "assoc", AssocDefaults.ExcelFile);
        }
        if (loose != null) return loose;
        return Path.Combine(AppContext.BaseDirectory, "assets", "assoc", AssocDefaults.ExcelFile);
    }

    AssocSheetData AssocSheetCached(string path)
    {
        var fi = new FileInfo(path);
        lock (AssocSheetGate)
        {
            if (_assocSheetCache != null && _assocSheetPath == path && fi.Exists && fi.LastWriteTimeUtc == _assocSheetAt)
                return _assocSheetCache;
            var data = AssocSheet.Read(File.ReadAllBytes(path), AssocDefaults.SheetName);
            _assocSheetCache = data;
            _assocSheetPath = path;
            _assocSheetAt = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;
            return data;
        }
    }

    /* ============================ ② 上传对照表 ============================ */

    /// <summary>上传对照表（base64）：存到插件数据目录，返回落盘路径 + 行数/系统号数。</summary>
    public object AssocUpload(Session s, string fileName, string base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) throw new InvalidOperationException("没有收到文件内容");
        string name = Path.GetFileName((fileName ?? "").Trim().Replace('\\', '/'));
        if (!name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("只支持 .xlsx 对照表（收到：" + (name.Length > 0 ? name : "(无名文件)") + "）");

        byte[] bytes;
        try { bytes = BugXlsx.FromBase64(base64); }
        catch (Exception ex) { throw new InvalidOperationException("文件内容不是合法的 base64：" + ex.Message.Split('\n')[0]); }
        if (bytes.Length < 4096) throw new InvalidOperationException("文件太小（" + bytes.Length + " 字节），不是有效的 xlsx");
        if (bytes.Length > 64 * 1024 * 1024) throw new InvalidOperationException("文件太大（" + (bytes.Length / 1024 / 1024) + "MB），上限 64MB");

        var data = AssocSheet.Read(bytes, AssocDefaults.SheetName);

        var dir = Path.Combine(Store.PluginDir, "assoc");
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        foreach (char ch in name) sb.Append(Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch);
        string path = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + sb.ToString());
        File.WriteAllBytes(path, bytes);
        try
        {
            using var cn = Store.Open();
            Audit(cn, s.User.Username, "assocUpload", name, $"{data.DataRows} 行 / {data.Systems.Count} 个系统号 → {path}");
        }
        catch (Exception ex) { Console.Error.WriteLine("[assoc] audit failed: " + ex.Message.Split('\n')[0]); }

        return new
        {
            ok = true,
            path,
            fileName = name,
            sheet = data.SheetName,
            rows = data.DataRows,
            systems = data.Systems.Count,
            skipped = data.SkippedRows,
            note = data.Note,
        };
    }

    /* ============================ ③ 启动分析 ============================ */

    /// <summary>
    /// 开始分析（后台跑，立刻返回 jobId）。dimsJson 形如
    /// [{"kind":"today"},{"kind":"days","days":7},{"kind":"range","from":"2026-11-01","to":"2026-11-20"}]。
    /// </summary>
    /// <summary>系统号别名文本（每行 `主系统号=别名1,别名2`）；默认 0025 同时统计 00F4。</summary>
    internal const string AssocDefaultAliases = "0025=00F4";
    string AssocAliasPath => Path.Combine(Store.PluginDir, "assoc", "aliases.txt");

    string AssocLoadAliasText()
    {
        try
        {
            if (File.Exists(AssocAliasPath))
            {
                string t = File.ReadAllText(AssocAliasPath);
                if (!string.IsNullOrWhiteSpace(t)) return t.Trim();
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[assoc] read aliases failed: " + ex.Message.Split('\n')[0]); }
        return AssocDefaultAliases;
    }

    void AssocSaveAliasText(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AssocAliasPath)!);
            File.WriteAllText(AssocAliasPath, text, new UTF8Encoding(false));
        }
        catch (Exception ex) { Console.Error.WriteLine("[assoc] save aliases failed: " + ex.Message.Split('\n')[0]); }
    }

    /// <summary>解析别名：`0025=00F4,00F5`，多行或用 `;` 分隔；系统号做前导零归一。</summary>
    public static Dictionary<string, List<string>> AssocParseAliases(string text)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (text ?? "").Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = AssocAnalyzer.NormSys(line.Substring(0, eq).Trim());
            var vals = line.Substring(eq + 1).Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => AssocAnalyzer.NormSys(x.Trim())).Where(x => x.Length > 0 && x != key)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (key.Length == 0 || vals.Count == 0) continue;
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
            foreach (var v in vals) if (!list.Contains(v, StringComparer.OrdinalIgnoreCase)) list.Add(v);
        }
        return map;
    }

    public object AssocStart(Session s, string excelPath, List<string> envCodes, string dimsJson, string timeColumn,
        string aliases = "")
    {
        var dims = AssocParseDims(dimsJson);
        var codes = (envCodes ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (codes.Count == 0) throw new InvalidOperationException("请至少选择一个环境");

        string path = string.IsNullOrWhiteSpace(excelPath) ? AssocDefaultExcel() : excelPath.Trim();
        if (!File.Exists(path)) throw new InvalidOperationException("对照表不存在：" + path);
        var sheet = AssocSheetCached(path);
        if (sheet.Rows.Count == 0) throw new InvalidOperationException("对照表没有可用明细行：" + path);

        // 环境（按环境标识 code 选，界面上传的就是 code）。
        // 注意：这里不能用 Envs()/EnvDbs() —— 它们会把口令密文清空（密文不出后端），
        // 而解析执行目标要拿到环境/库里存的那份口令。
        try { Store.Dbx.Connections(true); } catch (Exception exC) { Console.Error.WriteLine("[assoc] refresh connections failed: " + exC.Message.Split('\n')[0]); }
        using var cn = Store.Open();
        var targets = new List<AssocDbTarget>();
        foreach (var code in codes)
        {
            var envRows = AuditStore.Query(cn, "select * from scr_env where code=@c", ("@c", code));
            if (envRows.Count == 0) throw new InvalidOperationException("环境不存在或已删除：" + code);
            var env = MapEnv(envRows[0]);
            var dbs = AuditStore.Query(cn,
                    "select * from scr_env_db where env_id=@e and enabled=1 order by module_code, shard, db_name",
                    ("@e", env.Id))
                .Select(MapEnvDb).ToList();
            if (dbs.Count == 0)
            {
                targets.Add(new AssocDbTarget
                {
                    EnvCode = env.Code, EnvName = env.Name, DbName = "(该环境没有库)",
                    PreError = "环境 " + env.Code + " 下没有启用中的模块库",
                });
                continue;
            }
            foreach (var d in dbs)
            {
                var t = new AssocDbTarget
                {
                    EnvCode = env.Code,
                    EnvName = env.Name,
                    ModuleCode = d.ModuleCode,
                    ModuleName = d.ModuleName,
                    DbName = d.DbName,
                };
                try
                {
                    var (ci, pw, _) = ResolveTarget(env, d);
                    t.Conn = ci;
                    t.Password = pw;
                }
                catch (Exception ex)
                {
                    t.PreError = ex.Message.Split('\n')[0];   // 只记这个库的错，其余库照查
                }
                targets.Add(t);
            }
        }
        if (targets.Count == 0) throw new InvalidOperationException("所选环境没有可查询的库（请到「环境管理 → 库信息」补全地址与账号）");

        string jobId = Guid.NewGuid().ToString("N").Substring(0, 12);
        var job = new AssocJob { Total = targets.Count, Message = "准备查询 " + targets.Count + " 个库…" };
        AssocJobs[jobId] = job;
        foreach (var k in AssocJobs.Keys)                       // 清理 6 小时前的旧任务
            if ((DateTime.Now - AssocJobs[k].StartAt).TotalHours > 6) AssocJobs.TryRemove(k, out _);

        string aliasText2 = string.IsNullOrWhiteSpace(aliases) ? AssocLoadAliasText() : aliases;
        if (!string.IsNullOrWhiteSpace(aliases)) AssocSaveAliasText(aliasText2);
        var aliasMap = AssocParseAliases(aliasText2);

        var input = new AssocRunInput
        {
            Rows = sheet.Rows,
            Aliases = aliasMap,
            Dims = dims,
            Targets = targets,
            TimeColumn = (timeColumn ?? "").Trim(),
            SourceName = Path.GetFileName(path),
            SheetName = sheet.SheetName,
            MaxParallel = AssocDefaults.MaxParallel,
        };

        Task.Run(() =>
        {
            try
            {
                var result = AssocAnalyzer.Run(input, AssocAnalyzer.QueryOverride,
                    (msg, done, total) => { job.Message = msg; job.Done = done; job.Total = total; });
                string html = AssocReport.Build(result);
                string target = Path.Combine(Store.PluginDir, "assoc-reports",
                    "关联调用分析_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".html");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, "\ufeff" + html, new UTF8Encoding(false));

                job.Result = new
                {
                    path = target,
                    rows = result.Rows,
                    systems = result.Systems,
                    calledSystems = result.CalledSystems,
                    codes = result.Codes,
                    calledCodes = result.CalledCodes,
                    uncalledCodes = result.UncalledCodes,
                    callers = result.Callers.Select(c => new
                    {
                        systemNo = c.SystemNo, callerSystem = c.CallerSystem, codes = c.Codes,
                        calledCodes = c.CalledCodes, uncalledCodes = c.UncalledCodes, ratio = c.Ratio,
                        ok = c.Ok, fail = c.Fail,
                    }).ToList(),
                    ms = result.Ms,
                    perDim = result.PerDim.Select(d => new { label = d.Label, ok = d.Ok, fail = d.Fail }).ToList(),
                    perEnv = result.PerEnv.Select(e => new
                    {
                        code = e.Code,
                        dbs = e.Dbs,
                        hitSystems = e.HitSystems,
                        errors = e.Errors.Select(x => new { db = x.Db, msg = x.Msg }).ToList(),
                    }).ToList(),
                };
                job.Message = "分析完成";
                job.State = "done";
                try
                {
                    using var cn = Store.Open();
                    Audit(cn, s.User.Username, "assocAnalyze", string.Join("、", codes),
                        $"{input.SourceName} → {target}（{result.Rows} 行，已调用系统 {result.CalledSystems}/{result.Systems}）");
                }
                catch (Exception ex) { Console.Error.WriteLine("[assoc] audit failed: " + ex.Message.Split('\n')[0]); }
            }
            catch (Exception ex)
            {
                job.Error = (ex.Message ?? "未知错误").Split('\n')[0];
                job.Message = job.Error;
                job.State = "error";
                Console.Error.WriteLine("[assoc] analyze failed: " + ex);
            }
        });

        return new
        {
            ok = true,
            jobId,
            total = targets.Count,
            rows = sheet.DataRows,
            systems = sheet.Systems.Count,
            dims = dims.Select(d => d.Label).ToList(),
            aliases = aliasMap.Select(kv => kv.Key + "=" + string.Join(",", kv.Value)).ToList(),
            targets = targets.Select(t => new { env = t.EnvCode, db = t.DbName, error = t.PreError }).ToList(),
        };
    }

    /* ============================ ④ 进度 / 结果 ============================ */

    public object AssocProgress(Session s, string jobId)
    {
        if (!AssocJobs.TryGetValue(jobId ?? "", out var job))
            throw new InvalidOperationException("找不到这个分析任务（插件可能重启过），请重新开始分析");
        if (job.State == "error") return new { state = "error", error = job.Error, message = job.Message };
        if (job.State == "done") return new { state = "done", message = job.Message, result = job.Result };
        return new { state = "running", message = job.Message, done = job.Done, total = job.Total };
    }

    /// <summary>解析界面传来的统计维度 JSON（最多三个，至少一个）。</summary>
    public static List<AssocDim> AssocParseDims(string json)
    {
        var dims = new List<AssocDim>();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                        var d = new AssocDim
                        {
                            Kind = StrOfEl(el, "kind"),
                            Days = IntOfEl(el, "days"),
                            From = StrOfEl(el, "from"),
                            To = StrOfEl(el, "to"),
                        };
                        dims.Add(d);
                    }
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("统计维度不是合法的 JSON：" + ex.Message.Split('\n')[0]);
            }
        }
        if (dims.Count == 0) dims.Add(new AssocDim { Kind = "today" });
        if (dims.Count > 3) dims = dims.Take(3).ToList();
        foreach (var d in dims) d.Resolve(DateTime.Now);   // 日期不合法在 start 就报错，不等到后台任务
        return dims;
    }

    static string StrOfEl(System.Text.Json.JsonElement el, string key)
        => el.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    static int IntOfEl(System.Text.Json.JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var v)) return 0;
        if (v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == System.Text.Json.JsonValueKind.String) return int.TryParse(v.GetString(), out int m) ? m : 0;
        return 0;
    }
}