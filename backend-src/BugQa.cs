using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SqlChangeRequest;

/// <summary>缺陷源表的一行（列名与平台导出表头一一对应）。</summary>
public sealed class BugRow
{
    public string BugNo = "", TestType = "", ProjectName = "", FoundSystem = "", BelongSystem = "";
    public string Description = "", Submitter = "", Severity = "", CreatedAtSrc = "", Status = "";
    public string Handler = "", Title = "", TestScenario = "", BugType = "", CloseNote = "", Solution = "";
    public string SrcId = "";
    public string UpdatedAtSrc = "";          // 平台“最近更新时间”（判断当天关闭/解决用）          // 平台内部 bugId：拼“在浏览器打开”的详情链接要用
}

/// <summary>表格选择的导入范围：项目 + 场景。</summary>
public sealed class BugScopeSel
{
    public string ProjectName { get; set; } = "";
    public string ScenarioName { get; set; } = "";
}

/// <summary>
/// 缺陷管理（测试域）：导入 / 列表 / 分析 / 内网拉取。
/// 业务从 upstream-pt 的 qa_* 域整体搬过来，表统一改成 bug_ 前缀、主键改 32 位随机串
/// （审核库双方言：MySQL 共享库 + SQLite 单机库都能跑），建表语句写在 Store.Schema 里，
/// 由「库结构自检 / 增量升级」自动补齐，不需要手工执行 DDL。
/// </summary>
public sealed partial class Service
{
    const string BugHeaders = "缺陷编号|测试类型|所属项目|发现系统|所属系统|描述|提交人|严重等级|创建时间|状态|处理人|缺陷标题|测试场景|缺陷类型|结项缺陷说明|解决方案";

    /* ================= 文件解析 ================= */

    static (List<string> Headers, List<BugRow> Rows) BugReadRows(string path, string base64)
    {
        byte[] bytes;
        if (!string.IsNullOrWhiteSpace(base64)) bytes = BugXlsx.FromBase64(base64);
        else
        {
            string p = (path ?? "").Trim().Trim('"');
            if (p.Length == 0) throw new InvalidOperationException("请填写 Excel 的完整路径（或先用文件选择上传小文件）");
            if (!File.Exists(p)) throw new InvalidOperationException("文件不存在：" + p);
            bytes = File.ReadAllBytes(p);
        }
        return BugReadRowsBytes(bytes);
    }

    static (List<string> Headers, List<BugRow> Rows) BugReadRowsBytes(byte[] bytes)
    {
        var grid = BugXlsx.ReadFirstSheet(bytes);
        if (grid.Count == 0) throw new InvalidOperationException("工作表为空");
        var expect = BugHeaders.Split('|');
        var headers = grid[0].Select(x => (x ?? "").Trim()).ToList();
        for (int i = 0; i < expect.Length; i++)
        {
            string got = i < headers.Count ? headers[i] : "";
            // 表头比预期少（尾列空）不算错；只要前 9 列对得上就能导
            if (got != expect[i] && i < 9)
                throw new InvalidOperationException($"表头第 {i + 1} 列应为「{expect[i]}」，实际为「{got}」——请用缺陷平台导出的原始表格");
        }
        var rows = new List<BugRow>();
        for (int r = 1; r < grid.Count; r++)
        {
            var cells = grid[r];
            string Get(int i) => i < cells.Length ? (cells[i] ?? "") : "";
            string bugNo = Get(0).Trim();
            if (bugNo.Length == 0) continue;      // 空行/小计行跳过
            rows.Add(new BugRow
            {
                BugNo = bugNo,
                TestType = Get(1).Trim(),
                ProjectName = Get(2).Trim(),
                FoundSystem = Get(3).Trim(),
                BelongSystem = Get(4).Trim(),
                Description = Get(5),
                Submitter = Get(6).Trim(),
                Severity = Get(7).Trim(),
                CreatedAtSrc = BugXlsx.AsDateTimeText(Get(8)),
                Status = Get(9).Trim(),
                Handler = Get(10).Trim(),
                Title = Get(11),
                TestScenario = Get(12).Trim(),
                BugType = Get(13).Trim(),
                CloseNote = Get(14),
                Solution = Get(15),
            });
        }
        return (headers, rows);
    }

    static string BugProjectName(string s)
    {
        string t = (s ?? "").Trim();
        return t.Length == 0 ? "未指定项目" : t;
    }

    static string BugScenarioName(string s)
    {
        string t = (s ?? "").Trim();
        return t.Length == 0 ? "未指定场景" : t;
    }

    /* ================= 预览 ================= */

    public object BugPreview(Session s, string path, string fileName, string base64)
    {
        var (headers, rows) = BugReadRows(path, base64);
        using var cn = Store.Open();
        var projects = AuditStore.Query(cn, "select id, name from bug_project");
        var projByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects) projByName[AuditStore.S(p, "name")] = AuditStore.S(p, "id");
        var scen = AuditStore.Query(cn, "select project_id, name from bug_scenario")
            .Select(x => AuditStore.S(x, "project_id") + "\u0001" + AuditStore.S(x, "name"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 项目 → 场景 → 行数
        var tree = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            string p = BugProjectName(r.ProjectName), sc = BugScenarioName(r.TestScenario);
            if (!tree.TryGetValue(p, out var inner)) tree[p] = inner = new SortedDictionary<string, int>(StringComparer.Ordinal);
            inner[sc] = inner.TryGetValue(sc, out var n) ? n + 1 : 1;
        }

        int newProjects = 0, newScenarios = 0;
        var scopes = new List<object>();
        foreach (var (pname, inner) in tree)
        {
            bool pNew = !projByName.ContainsKey(pname);
            if (pNew) newProjects++;
            string? pid = pNew ? null : projByName[pname];
            var scenList = new List<object>();
            int pRows = 0;
            foreach (var (sname, cnt) in inner)
            {
                pRows += cnt;
                bool sNew = pid == null || !scen.Contains(pid + "\u0001" + sname);
                if (sNew) newScenarios++;
                scenList.Add(new { name = sname, rowCount = cnt, isNew = sNew });
            }
            scopes.Add(new { name = pname, rowCount = pRows, isNew = pNew, scenarios = scenList });
        }

        int existingBugs = 0;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in rows.Select(x => x.BugNo).Distinct().Chunk(400).ToList())
        {
            var ps = chunk.Select((v, i) => ("@b" + i, (object?)v)).ToArray();
            var sql = "select bug_no from bug_defect where bug_no in (" + string.Join(",", chunk.Select((_, i) => "@b" + i)) + ")";
            foreach (var row in AuditStore.Query(cn, sql, ps)) existing.Add(AuditStore.S(row, "bug_no"));
        }
        existingBugs = rows.Count(x => existing.Contains(x.BugNo));

        string name = string.IsNullOrWhiteSpace(fileName)
            ? (string.IsNullOrWhiteSpace(path) ? "upload.xlsx" : Path.GetFileName(path.Trim().Trim('"')))
            : fileName;
        return new
        {
            fileName = name,
            headers,
            totalRows = rows.Count,
            sample = rows.Take(5).Select(BugRowDto),
            newProjects, newScenarios, existingBugs,
            scopes,
        };
    }

    static object BugRowDto(BugRow r) => new
    {
        bugNo = r.BugNo, testType = r.TestType, projectName = r.ProjectName, foundSystem = r.FoundSystem,
        belongSystem = r.BelongSystem, description = r.Description, submitter = r.Submitter, severity = r.Severity,
        createdAtSrc = r.CreatedAtSrc, status = r.Status, handler = r.Handler, title = r.Title,
        testScenario = r.TestScenario, bugType = r.BugType, closeNote = r.CloseNote, solution = r.Solution,
    };

    /* ================= 导入 ================= */

    public object BugImport(Session s, string path, string fileName, string base64, List<BugScopeSel>? selected)
    {
        var (_, rows) = BugReadRows(path, base64);
        string name = string.IsNullOrWhiteSpace(fileName)
            ? (string.IsNullOrWhiteSpace(path) ? "upload.xlsx" : Path.GetFileName(path.Trim().Trim('"')))
            : fileName;
        var picked = (selected ?? new List<BugScopeSel>())
            .Where(x => !string.IsNullOrWhiteSpace(x.ProjectName))
            .Select(x => BugProjectName(x.ProjectName) + "\u0001" + BugScenarioName(x.ScenarioName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (picked.Count == 0) throw new InvalidOperationException("请至少勾选一个项目场景再导入");

        var filtered = rows.Where(r => picked.Contains(BugProjectName(r.ProjectName) + "\u0001" + BugScenarioName(r.TestScenario))).ToList();
        int skipped = rows.Count - filtered.Count;
        if (filtered.Count == 0) throw new InvalidOperationException("所选项目场景里一行都没有，检查一下勾选范围");

        using var cn = Store.Open();
        bool isMySql = Store.IsMySql;
        string now = Now();
        string batchId = AuditStore.NewId("qb");
        AuditStore.Exec(cn,
            "insert into bug_import_batch (id, file_name, total, inserted, updated, failed, skipped, status, create_by, created_at) values (@id,@f,@t,0,0,0,@sk,'running',@by,@at)",
            ("@id", batchId), ("@f", Clip(name, 300)), ("@t", filtered.Count), ("@sk", skipped), ("@by", s.User.Username), ("@at", now));

        var errors = new List<string>();
        int inserted = 0, updated = 0, failed = 0;
        var projCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scenCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 一次性取出已存在的缺陷编号（避免逐行 select）
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in filtered.Select(x => x.BugNo).Distinct().Chunk(400).ToList())
        {
            var ps = chunk.Select((v, i) => ("@b" + i, (object?)v)).ToArray();
            var sql = "select bug_no from bug_defect where bug_no in (" + string.Join(",", chunk.Select((_, i) => "@b" + i)) + ")";
            foreach (var row in AuditStore.Query(cn, sql, ps)) existing.Add(AuditStore.S(row, "bug_no"));
        }

        var prepared = new List<(BugRow Row, string Pid, string Sid)>();
        for (int i = 0; i < filtered.Count; i++)
        {
            var r = filtered[i];
            try
            {
                string pid = BugEnsureProject(cn, projCache, r.ProjectName, now);
                string sid = BugEnsureScenario(cn, scenCache, pid, r.TestScenario, now);
                prepared.Add((r, pid, sid));
            }
            catch (Exception ex)
            {
                failed++;
                if (errors.Count < 50) errors.Add($"第 {i + 2} 行 {r.BugNo}：{ex.Message.Split('\n')[0]}");
            }
        }

        foreach (var (r, pid, sid) in prepared)
            if (existing.Contains(r.BugNo)) updated++; else inserted++;

        try
        {
            BugUpsertRows(cn, isMySql, prepared, batchId, now, errors);
        }
        catch (Exception ex)
        {
            failed += prepared.Count;
            inserted = updated = 0;
            errors.Add("批量写入失败：" + ex.Message.Split('\n')[0]);
        }

        string remark = skipped > 0 ? $"未选范围跳过 {skipped} 行" : "";
        // 记下“本次新增了哪些”，界面点「新增 N」直接弹清单
        var ids = CollectChangedIds(cn, prepared.Select(x => (x.Row, x.Pid, x.Sid)).ToList(), existing);
        AuditStore.Exec(cn,
            "update bug_import_batch set inserted=@i, updated=@u, failed=@f, status=@st, remark=@rm, inserted_ids=@ids where id=@id",
            ("@i", inserted), ("@u", updated), ("@f", failed), ("@st", failed > 0 && inserted + updated == 0 ? "failed" : "done"),
            ("@rm", Clip(remark, 300)), ("@ids", BugIdsJson(ids.Inserted)), ("@id", batchId));
        RebuildBugDim(cn);
        Audit(cn, s.User.Username, "bugImport", Clip(name, 200),
            $"导入缺陷 {filtered.Count} 行：新增 {inserted}、更新 {updated}、失败 {failed}、跳过 {skipped}");

        return new
        {
            batchId, fileName = name, total = filtered.Count, inserted, updated, failed, skipped, errors,
            insertedIds = ids.Inserted, updatedIds = ids.Updated,
        };
    }

    /// <summary>MySQL 走多值 upsert（一次 100 行），SQLite 逐行 upsert（本机文件库没有往返成本）。</summary>
    /// <summary>单行 upsert（select id → insert/update）：两种方言都能跑，也是 MySQL 批量失败时的兜底。</summary>
    static void BugUpsertOne(System.Data.Common.DbConnection cn, BugRow r, string pid, string sid, string batchId, string now)
    {
        var old = AuditStore.Scalar(cn, "select id from bug_defect where bug_no=@b", ("@b", Clip(r.BugNo, 64)));
        if (old != null)
        {
            AuditStore.Exec(cn,
                @"update bug_defect set project_id=@p, scenario_id=@sc, batch_id=@b, test_type=@tt, found_system=@fs,
                    belong_system=@bs, title=@ti, description=@de, submitter=@su, severity=@se, status=@st, handler=@ha,
                    bug_type=@bt, close_note=@cn, solution=@so, created_at_src=@ca, src_id=@si, updated_at_src=@us, updated_at=@up where id=@id",
                ("@p", pid), ("@sc", sid), ("@b", batchId), ("@tt", Clip(r.TestType, 64)), ("@fs", Clip(r.FoundSystem, 200)),
                ("@bs", Clip(r.BelongSystem, 200)), ("@ti", Clip(r.Title, 500)), ("@de", Clip(r.Description, 20000)),
                ("@su", Clip(r.Submitter, 100)), ("@se", Clip(r.Severity, 40)), ("@st", Clip(r.Status, 64)),
                ("@ha", Clip(r.Handler, 64)), ("@bt", Clip(r.BugType, 128)), ("@cn", Clip(r.CloseNote, 20000)),
                ("@so", Clip(r.Solution, 20000)), ("@ca", Clip(r.CreatedAtSrc, 32)), ("@si", Clip(r.SrcId, 64)),
                ("@us", Clip(r.UpdatedAtSrc, 32)), ("@up", now), ("@id", old));
            return;
        }
        AuditStore.Exec(cn,
            @"insert into bug_defect (id, bug_no, project_id, scenario_id, batch_id, test_type, found_system, belong_system,
                title, description, submitter, severity, status, handler, bug_type, close_note, solution, created_at_src,
                src_id, updated_at_src, local_note, pm_project_id, pm_module_id, test_phase, imported_at, updated_at)
              values (@id,@bn,@p,@sc,@b,@tt,@fs,@bs,@ti,@de,@su,@se,@st,@ha,@bt,@cn,@so,@ca,@si,@us,'','','','',@im,@up)",
            ("@id", AuditStore.NewId("bd")), ("@bn", Clip(r.BugNo, 64)), ("@p", pid), ("@sc", sid), ("@b", batchId),
            ("@tt", Clip(r.TestType, 64)), ("@fs", Clip(r.FoundSystem, 200)), ("@bs", Clip(r.BelongSystem, 200)),
            ("@ti", Clip(r.Title, 500)), ("@de", Clip(r.Description, 20000)), ("@su", Clip(r.Submitter, 100)),
            ("@se", Clip(r.Severity, 40)), ("@st", Clip(r.Status, 64)), ("@ha", Clip(r.Handler, 64)),
            ("@bt", Clip(r.BugType, 128)), ("@cn", Clip(r.CloseNote, 20000)), ("@so", Clip(r.Solution, 20000)),
            ("@ca", Clip(r.CreatedAtSrc, 32)), ("@si", Clip(r.SrcId, 64)), ("@us", Clip(r.UpdatedAtSrc, 32)),
            ("@im", now), ("@up", now));
    }

    static void BugUpsertRows(System.Data.Common.DbConnection cn, bool isMySql, List<(BugRow Row, string Pid, string Sid)> rows,
        string batchId, string now, List<string> errors)
    {
        if (!isMySql)
        {
            foreach (var (r, pid, sid) in rows)
            {
                try { BugUpsertOne(cn, r, pid, sid, batchId, now); }
                catch (Exception ex)
                {
                    if (errors.Count < 50) errors.Add(r.BugNo + "：" + ex.Message.Split('\n')[0]);
                }
            }
            return;
        }

        foreach (var chunk in rows.Chunk(100))
        {
            var ps = new List<(string, object?)>();
            var sb = new StringBuilder();
            sb.Append(@"insert into bug_defect (id, bug_no, project_id, scenario_id, batch_id, test_type, found_system, belong_system,
                        title, description, submitter, severity, status, handler, bug_type, close_note, solution, created_at_src,
                        src_id, updated_at_src, local_note, pm_project_id, pm_module_id, test_phase, imported_at, updated_at) values ");
            for (int i = 0; i < chunk.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append($"(@id{i},@bn{i},@p{i},@sc{i},@b{i},@tt{i},@fs{i},@bs{i},@ti{i},@de{i},@su{i},@se{i},@st{i},@ha{i},@bt{i},@cn{i},@so{i},@ca{i},@si{i},@us{i},'',@pp{i},@pm{i},@tp{i},@im{i},@up{i})");
                var (r, pid, sid) = chunk[i];
                ps.Add(("@id" + i, AuditStore.NewId("bd")));
                ps.Add(("@bn" + i, Clip(r.BugNo, 64)));
                ps.Add(("@p" + i, pid));
                ps.Add(("@sc" + i, sid));
                ps.Add(("@b" + i, batchId));
                ps.Add(("@tt" + i, Clip(r.TestType, 64)));
                ps.Add(("@fs" + i, Clip(r.FoundSystem, 200)));
                ps.Add(("@bs" + i, Clip(r.BelongSystem, 200)));
                ps.Add(("@ti" + i, Clip(r.Title, 500)));
                ps.Add(("@de" + i, Clip(r.Description, 20000)));
                ps.Add(("@su" + i, Clip(r.Submitter, 100)));
                ps.Add(("@se" + i, Clip(r.Severity, 40)));
                ps.Add(("@st" + i, Clip(r.Status, 64)));
                ps.Add(("@ha" + i, Clip(r.Handler, 64)));
                ps.Add(("@bt" + i, Clip(r.BugType, 128)));
                ps.Add(("@cn" + i, Clip(r.CloseNote, 20000)));
                ps.Add(("@so" + i, Clip(r.Solution, 20000)));
                ps.Add(("@ca" + i, Clip(r.CreatedAtSrc, 32)));
                ps.Add(("@si" + i, Clip(r.SrcId, 64)));
                ps.Add(("@us" + i, Clip(r.UpdatedAtSrc, 32)));
                ps.Add(("@pp" + i, DBNull.Value));       // pm_* / test_phase 保留原值（upsert 不覆盖）
                ps.Add(("@pm" + i, DBNull.Value));
                ps.Add(("@tp" + i, DBNull.Value));
                ps.Add(("@im" + i, now));
                ps.Add(("@up" + i, now));
            }
            sb.Append(@" on duplicate key update
                project_id=values(project_id), scenario_id=values(scenario_id), batch_id=values(batch_id),
                test_type=values(test_type), found_system=values(found_system), belong_system=values(belong_system),
                title=values(title), description=values(description), submitter=values(submitter), severity=values(severity),
                status=values(status), handler=values(handler), bug_type=values(bug_type), close_note=values(close_note),
                solution=values(solution), created_at_src=values(created_at_src), src_id=values(src_id),
                updated_at_src=values(updated_at_src), updated_at=values(updated_at)");
            try
            {
                AuditStore.Exec(cn, sb.ToString(), ps.ToArray());
            }
            catch (Exception exBatch)
            {
                // 批量语句挂了不能整批丢：退回逐行写，把真正有问题的那几行单独记下来
                if (errors.Count < 50)
                    errors.Add("批量写入失败（" + exBatch.Message.Split('\n')[0] + "），已改为逐行重试 " + chunk.Length + " 行");
                foreach (var (r, pid, sid) in chunk)
                {
                    try { BugUpsertOne(cn, r, pid, sid, batchId, now); }
                    catch (Exception ex)
                    {
                        if (errors.Count < 50) errors.Add(r.BugNo + "：" + ex.Message.Split('\n')[0]);
                    }
                }
            }
        }
    }

    /// <summary>按 bug_no 回查记录 id，并按“本次新增/更新”分开（界面点数字看清单用）。</summary>
    static (List<string> Inserted, List<string> Updated) CollectChangedIds(System.Data.Common.DbConnection cn,
        IEnumerable<(BugRow Row, string Pid, string Sid)> prepared, HashSet<string> existing)
    {
        var list = prepared.ToList();
        var idByNo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in list.Select(x => x.Row.BugNo).Distinct().Chunk(400))
        {
            if (chunk.Length == 0) continue;
            var ps = chunk.Select((v, i) => ("@b" + i, (object?)v)).ToArray();
            var sql = "select id, bug_no from bug_defect where bug_no in (" + string.Join(",", chunk.Select((_, i) => "@b" + i)) + ")";
            foreach (var row in AuditStore.Query(cn, sql, ps))
                idByNo[AuditStore.S(row, "bug_no")] = AuditStore.S(row, "id");
        }
        var inserted = list.Where(x => !existing.Contains(x.Row.BugNo))
            .Select(x => idByNo.TryGetValue(x.Row.BugNo, out var v) ? v : "").Where(v => v.Length > 0).Distinct().ToList();
        var updated = list.Where(x => existing.Contains(x.Row.BugNo))
            .Select(x => idByNo.TryGetValue(x.Row.BugNo, out var v) ? v : "").Where(v => v.Length > 0).Distinct().ToList();
        return (inserted, updated);
    }

    static string BugIdsJson(List<string> ids) => System.Text.Json.JsonSerializer.Serialize(ids ?? new List<string>());

    static string BugEnsureProject(System.Data.Common.DbConnection cn, Dictionary<string, string> cache, string name, string now)
    {
        string key = BugProjectName(name);
        if (cache.TryGetValue(key, out var hit)) return hit;
        var o = AuditStore.Scalar(cn, "select id from bug_project where name=@n", ("@n", key));
        string id;
        if (o != null) id = Convert.ToString(o) ?? "";
        else
        {
            id = AuditStore.NewId("bp");
            AuditStore.Exec(cn, "insert into bug_project (id, name, created_at, updated_at) values (@id,@n,@a,@a)",
                ("@id", id), ("@n", key), ("@a", now));
        }
        cache[key] = id;
        return id;
    }

    static string BugEnsureScenario(System.Data.Common.DbConnection cn, Dictionary<string, string> cache, string projectId, string name, string now)
    {
        string sname = BugScenarioName(name);
        string key = projectId + "\u0001" + sname;
        if (cache.TryGetValue(key, out var hit)) return hit;
        var o = AuditStore.Scalar(cn, "select id from bug_scenario where project_id=@p and name=@n", ("@p", projectId), ("@n", sname));
        string id;
        if (o != null) id = Convert.ToString(o) ?? "";
        else
        {
            id = AuditStore.NewId("bs");
            AuditStore.Exec(cn, "insert into bug_scenario (id, project_id, name, created_at, updated_at) values (@id,@p,@n,@a,@a)",
                ("@id", id), ("@p", projectId), ("@n", sname), ("@a", now));
        }
        cache[key] = id;
        return id;
    }

    /* ================= 批次 ================= */

    public object BugBatches(Session s, int page, int pageSize)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 200) pageSize = 20;
        using var cn = Store.Open();
        int total = Conv(AuditStore.Scalar(cn, "select count(*) from bug_import_batch"));
        int pages = (int)Math.Ceiling(total / (double)pageSize);
        if (pages < 1) pages = 1;
        var rows = AuditStore.Query(cn,
            "select * from bug_import_batch order by created_at desc" + AuditStore.Limit(pageSize, (page - 1) * pageSize));
        var batches = rows.Select(r => new
        {
            id = AuditStore.S(r, "id"),
            batchNo = AuditStore.S(r, "batch_no"),
            fileName = AuditStore.S(r, "file_name"),
            total = AuditStore.I(r, "total"),
            inserted = AuditStore.I(r, "inserted"),
            updated = AuditStore.I(r, "updated"),
            failed = AuditStore.I(r, "failed"),
            skipped = AuditStore.I(r, "skipped"),
            status = AuditStore.S(r, "status"),
            createBy = AuditStore.S(r, "create_by"),
            createdAt = AuditStore.S(r, "created_at"),
            remark = AuditStore.S(r, "remark"),
            hasInserted = AuditStore.S(r, "inserted_ids").Length > 2,
        }).ToList();
        return new { batches, total, page, pages, pageSize };
    }

    /// <summary>某批次“本次新增”的记录 id（界面点「新增 N」弹清单用；最多 500 条）。</summary>
    public object BugBatchInserted(Session s, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少批次 id");
        using var cn = Store.Open();
        string json = AuditStore.S(AuditStore.Query(cn, "select inserted_ids from bug_import_batch where id=@id", ("@id", id))
            .FirstOrDefault() ?? new Dictionary<string, object?>(), "inserted_ids");
        var ids = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
                ids = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch { }
        return new { ids = ids.Take(500).ToList(), total = ids.Count };
    }

    public object BugBatchDelete(Session s, string id)
    {
        RequireAdmin(s);
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少批次 id");
        using var cn = Store.Open();
        if (AuditStore.Scalar(cn, "select id from bug_import_batch where id=@id", ("@id", id)) == null)
            throw new InvalidOperationException("批次不存在（可能已被删除）");
        int defects = AuditStore.ExecCount(cn, "delete from bug_defect where batch_id=@id", ("@id", id));
        AuditStore.Exec(cn, "delete from bug_import_batch where id=@id", ("@id", id));
        int scen = AuditStore.ExecCount(cn,
            "delete from bug_scenario where id not in (select scenario_id from bug_defect where scenario_id<>'')");
        int proj = AuditStore.ExecCount(cn,
            "delete from bug_project where id not in (select project_id from bug_scenario) and id not in (select project_id from bug_defect where project_id<>'')");
        Audit(cn, s.User.Username, "bugBatchDelete", id, $"删除批次：缺陷 {defects} 行、场景 {scen} 个、项目 {proj} 个");
        return new { deletedDefects = defects, deletedScenarios = scen, deletedProjects = proj };
    }

    /// <summary>批量删除导入批次（连同该批次导入的缺陷；清理孤立场景/项目一次到位）。</summary>
    public object BugBatchDeleteMany(Session s, List<string>? ids)
    {
        RequireAdmin(s);
        var want = (ids ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (want.Count == 0) throw new InvalidOperationException("没有选中要删除的批次");
        using var cn = Store.Open();
        int batches = 0, defects = 0;
        foreach (var id in want)
        {
            if (AuditStore.Scalar(cn, "select id from bug_import_batch where id=@id", ("@id", id)) == null) continue;
            defects += AuditStore.ExecCount(cn, "delete from bug_defect where batch_id=@id", ("@id", id));
            AuditStore.Exec(cn, "delete from bug_import_batch where id=@id", ("@id", id));
            batches++;
        }
        int scen = AuditStore.ExecCount(cn,
            "delete from bug_scenario where id not in (select scenario_id from bug_defect where scenario_id<>'')");
        int proj = AuditStore.ExecCount(cn,
            "delete from bug_project where id not in (select project_id from bug_scenario) and id not in (select project_id from bug_defect where project_id<>'')");
        Audit(cn, s.User.Username, "bugBatchDelete", string.Join(",", want), $"批量删除批次 {batches} 个：缺陷 {defects} 行、场景 {scen} 个、项目 {proj} 个");
        return new { ok = true, batches, deletedDefects = defects, deletedScenarios = scen, deletedProjects = proj };
    }

    /* ================= 列表 ================= */

    public object BugPage(Session s, int page, int pageSize, List<string>? statuses, List<string>? severities,
        List<string>? types, string handler, string projectId, List<string>? scenarioNames, string keyword, int days,
        string phase, List<string>? ids = null, List<string>? handlers = null, List<string>? projects = null,
        List<string>? systems = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 200) pageSize = 20;
        using var cn = Store.Open();
        string where = " where 1=1";
        var ps = new List<(string, object?)>();
        void InList(List<string>? vals, string col, string prefix)
        {
            var v = (vals ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (v.Count == 0) return;
            where += " and " + col + " in (" + string.Join(",", v.Select((_, i) => "@" + prefix + i)) + ")";
            for (int i = 0; i < v.Count; i++) ps.Add(("@" + prefix + i, v[i]));
        }
        if (ids != null && ids.Count > 0)
        {
            var want = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(500).ToList();
            where += " and d.id in (" + string.Join(",", want.Select((_, i) => "@idf" + i)) + ")";
            for (int i = 0; i < want.Count; i++) ps.Add(("@idf" + i, want[i]));
        }
        InList(statuses, "d.status", "st");
        InList(severities, "d.severity", "sv");
        InList(types, "d.bug_type", "bt");
        // 处理人支持多选：选了“未指定”就带上 handler 为空/空串的记录
        var handlerList = (handlers ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (handlerList.Count == 0 && !string.IsNullOrWhiteSpace(handler)) handlerList.Add(handler);
        if (handlerList.Count > 0)
        {
            var named = handlerList.Where(x => x != "未指定").ToList();
            var parts = new List<string>();
            if (named.Count > 0)
            {
                parts.Add("d.handler in (" + string.Join(",", named.Select((_, i) => "@ha" + i)) + ")");
                for (int i = 0; i < named.Count; i++) ps.Add(("@ha" + i, named[i]));
            }
            if (handlerList.Contains("未指定")) parts.Add("(d.handler is null or trim(d.handler)='')");
            if (parts.Count > 0) where += " and (" + string.Join(" or ", parts) + ")";
        }
        if (!string.IsNullOrWhiteSpace(projectId)) { where += " and d.project_id=@pid"; ps.Add(("@pid", projectId)); }
        var sysList = (systems ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (sysList.Count > 0)
        {
            where += " and d.belong_system in (" + string.Join(",", sysList.Select((_, i) => "@sy" + i)) + ")";
            for (int i = 0; i < sysList.Count; i++) ps.Add(("@sy" + i, sysList[i]));
        }
        var projList = (projects ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (projList.Count > 0)
        {
            where += " and p.name in (" + string.Join(",", projList.Select((_, i) => "@pj" + i)) + ")";
            for (int i = 0; i < projList.Count; i++) ps.Add(("@pj" + i, projList[i]));
        }
        InList(scenarioNames, "s.name", "sn");
        if (!string.IsNullOrWhiteSpace(phase)) { where += " and coalesce(d.test_phase,'')=@ph"; ps.Add(("@ph", phase)); }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            where += " and (d.bug_no like @kw or d.title like @kw or d.description like @kw or d.submitter like @kw)";
            ps.Add(("@kw", "%" + keyword.Trim() + "%"));
        }
        if (days > 0)
        {
            where += " and d.created_at_src>=@since";
            ps.Add(("@since", DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd 00:00:00")));
        }

        string from = " from bug_defect d left join bug_project p on d.project_id=p.id left join bug_scenario s on d.scenario_id=s.id";
        int total = Conv(AuditStore.Scalar(cn, "select count(*)" + from + where, ps.ToArray()));
        int pages = (int)Math.Ceiling(total / (double)pageSize);
        if (pages < 1) pages = 1;
        var ps2 = new List<(string, object?)>(ps);
        ps2.Add(("@lim", pageSize));
        ps2.Add(("@off", (page - 1) * pageSize));
        var rows = AuditStore.Query(cn,
            "select d.*, coalesce(p.name,'') as project_name, coalesce(s.name,'') as scenario_name" + from + where +
            " order by d.created_at_src desc, d.id desc limit @lim offset @off", ps2.ToArray());
        var labels = BugLabels(cn);
        var items = rows.Select(x => BugItem(x, labels)).ToList();
        bool anyFilter = (statuses?.Count ?? 0) + (severities?.Count ?? 0) + (types?.Count ?? 0) + (scenarioNames?.Count ?? 0)
                         + (handlers?.Count ?? 0) + (ids?.Count ?? 0) > 0
                         || !string.IsNullOrWhiteSpace(keyword) || days > 0;
        if (anyFilter)
            BugLog("list st=[" + string.Join(",", statuses ?? new List<string>()) + "] sv=[" + string.Join(",", severities ?? new List<string>())
                + "] tp=[" + string.Join(",", types ?? new List<string>()) + "] sc=[" + string.Join(",", scenarioNames ?? new List<string>())
                + "] hd=[" + string.Join(",", handlers ?? new List<string>()) + "] kw=" + keyword + " days=" + days + " -> total=" + total);
        return new { items, total, page, pages, pageSize };
    }

    /// <summary>编码字典（平台把状态/等级回的是 10701、10601 这种码，界面要显示中文）。</summary>
    static Dictionary<string, string> BugLabels(System.Data.Common.DbConnection cn)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            BugSeedDict(cn);          // 内置字典先补缺（只插缺的，不动用户改过的名字）
            foreach (var r in AuditStore.Query(cn, "select kind, code, label from bug_dict"))
            {
                string k = AuditStore.S(r, "kind"), c = AuditStore.S(r, "code"), l = AuditStore.S(r, "label");
                if (k.Length == 0 || c.Length == 0 || l.Length == 0) continue;
                map[k + "|" + c] = l;
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[bugdict] " + ex.Message.Split('\n')[0]); }
        return map;
    }

    /// <summary>
    /// 缺陷平台的内置数据字典（现场给的原始清单）。首次使用自动写入 bug_dict：
    /// **只补缺不覆盖** —— 用户改过的中文名不会被升级冲掉。
    /// </summary>
    static readonly (string Kind, string Code, string Label, int Sort)[] BugDictDefaults = new[]
    {
            ("status", "10701", "待确认", 1),
            ("status", "10702", "待解决", 2),
            ("status", "10703", "待复测", 3),
            ("status", "10704", "已拒绝", 4),
            ("status", "10705", "重新打开", 5),
            ("status", "10706", "已关闭", 6),
            ("status", "10707", "已延期", 7),
            ("status", "10708", "已废弃", 8),
            ("severity", "10602", "轻微", 1),
            ("severity", "10601", "一般", 2),
            ("severity", "10603", "严重", 3),
            ("severity", "10604", "致命", 4),
            ("type", "10801", "优化建议类", 1),
            ("type", "10812", "财务错误类", 2),
            ("type", "10802", "界面显示类", 3),
            ("type", "10803", "流程逻辑类", 4),
            ("type", "10804", "功能缺陷类", 5),
            ("type", "10805", "异常场景类", 6),
            ("type", "10806", "历史遗留类", 7),
            ("type", "10807", "数据错误类", 8),
            ("type", "10816", "需求变更类", 9),
            ("type", "10808", "环境问题类", 10),
            ("type", "10809", "格式打印类", 11),
            ("type", "10813", "人工渗透类", 12),
            ("type", "10814", "代码规则类", 13),
            ("type", "10815", "提示错误类", 14),
            ("type", "10820", "代码审计类", 15),
            ("type", "10821", "系统漏扫类", 16),
            ("type", "10823", "基础环境类", 17),
            ("type", "10824", "应用程序类", 18),
            ("type", "10826", "版本问题类", 19),
            ("type", "10828", "接口验证类", 20),
            ("type", "10829", "敏捷验证类", 21),
            ("type", "10830", "生产风险反馈类", 22),
            ("type", "10831", "投产异常事件", 23),
            ("type", "10832", "投产事故", 24),
    };

    static readonly ConcurrentDictionary<string, bool> BugSeeded = new();

    /// <summary>把内置字典补进 bug_dict（缺哪条插哪条，幂等；每个审核库每进程跑一次）。</summary>
    static void BugSeedDict(System.Data.Common.DbConnection cn)
    {
        string key;
        try { key = (cn.Database ?? "") + "|" + cn.GetType().Name; } catch { key = "db"; }
        if (BugSeeded.ContainsKey(key)) return;
        try
        {
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in AuditStore.Query(cn, "select kind, code from bug_dict"))
                have.Add(AuditStore.S(r, "kind") + "|" + AuditStore.S(r, "code"));
            int added = 0;
            foreach (var (kind, code, label, sort) in BugDictDefaults)
            {
                if (have.Contains(kind + "|" + code)) continue;
                AuditStore.Exec(cn,
                    "insert into bug_dict (id, kind, code, label, sort_no, created_at, created_by) values (@id,@k,@c,@l,@s,@at,'builtin')",
                    ("@id", AuditStore.NewId("bw")), ("@k", kind), ("@c", code), ("@l", label), ("@s", sort), ("@at", Now()));
                added++;
            }
            if (added > 0) Console.Error.WriteLine("[bugdict] seeded " + added + " 条内置映射");
            BugSeeded[key] = true;
        }
        catch (Exception ex) { Console.Error.WriteLine("[bugdict] seed failed: " + ex.Message.Split('\n')[0]); }
    }

    static string BugLabelOf(Dictionary<string, string> labels, string kind, string code)
    {
        code = (code ?? "").Trim();
        if (code.Length == 0) return "";
        return labels.TryGetValue(kind + "|" + code, out var v) && v.Length > 0 ? v : code;
    }

    static object BugItem(Dictionary<string, object?> r, Dictionary<string, string> labels) => new
    {
        id = AuditStore.S(r, "id"),
        bugNo = AuditStore.S(r, "bug_no"),
        title = AuditStore.S(r, "title"),
        description = AuditStore.S(r, "description"),
        projectName = AuditStore.S(r, "project_name"),
        scenarioName = AuditStore.S(r, "scenario_name"),
        projectId = AuditStore.S(r, "project_id"),
        scenarioId = AuditStore.S(r, "scenario_id"),
        testType = AuditStore.S(r, "test_type"),
        testTypeLabel = BugLabelOf(labels, "testtype", AuditStore.S(r, "test_type")),
        foundSystem = AuditStore.S(r, "found_system"),
        belongSystem = AuditStore.S(r, "belong_system"),
        submitter = AuditStore.S(r, "submitter"),
        severity = AuditStore.S(r, "severity"),
        status = AuditStore.S(r, "status"),
        statusLabel = BugLabelOf(labels, "status", AuditStore.S(r, "status")),
        severityLabel = BugLabelOf(labels, "severity", AuditStore.S(r, "severity")),
        typeLabel = BugLabelOf(labels, "type", AuditStore.S(r, "bug_type")),
        handler = AuditStore.S(r, "handler"),
        bugType = AuditStore.S(r, "bug_type"),
        closeNote = AuditStore.S(r, "close_note"),
        solution = AuditStore.S(r, "solution"),
        createdAtSrc = AuditStore.S(r, "created_at_src"),
        srcId = AuditStore.S(r, "src_id"),
        updatedAtSrc = AuditStore.S(r, "updated_at_src"),
        localNote = AuditStore.S(r, "local_note"),
        manualVerdict = AuditStore.S(r, "manual_verdict"),
        manualVerdictLabel = BugManualVerdictLabel(AuditStore.S(r, "manual_verdict")),
        manualVerdictNote = AuditStore.S(r, "manual_verdict_note"),
        testPhase = AuditStore.S(r, "test_phase"),
        importedAt = AuditStore.S(r, "imported_at"),
        updatedAt = AuditStore.S(r, "updated_at"),
    };

    public object BugGet(Session s, string id)
    {
        using var cn = Store.Open();
        var rows = AuditStore.Query(cn,
            "select d.*, coalesce(p.name,'') as project_name, coalesce(s.name,'') as scenario_name from bug_defect d " +
            "left join bug_project p on d.project_id=p.id left join bug_scenario s on d.scenario_id=s.id where d.id=@id",
            ("@id", id));
        if (rows.Count == 0) throw new InvalidOperationException("缺陷不存在（可能已被删除）");
        return BugItem(rows[0], BugLabels(cn));
    }

    public object BugUpdate(Session s, string id, string localNote, string phase,
        string? manualVerdict = null, string? manualVerdictNote = null)
    {
        // Null means omitted (old clients); empty explicitly clears. Validate before any write.
        if (manualVerdict != null && manualVerdict.Length > 0 &&
            !BugVerdictRules.Any(r => r.Code == manualVerdict))
            throw new InvalidOperationException("无效的人工定性编码（仅支持 D1-D7、R1-R2、X1-X6）");
        using var cn = Store.Open();
        int n = AuditStore.ExecCount(cn,
            "update bug_defect set local_note=@n, test_phase=@p, updated_at=@u, " +
            "manual_verdict=coalesce(@v,manual_verdict), manual_verdict_note=coalesce(@vn,manual_verdict_note) where id=@id",
            ("@n", localNote ?? ""), ("@p", phase ?? ""), ("@u", Now()), ("@id", id),
            ("@v", manualVerdict), ("@vn", manualVerdictNote));
        if (n == 0) throw new InvalidOperationException("缺陷不存在（可能已被删除）");
        Audit(cn, s.User.Username, "bugUpdate", id, "维护本地备注 / 测试阶段 / 人工定性");
        return new { ok = true };
    }

    string BugBaseUrl(System.Data.Common.DbConnection cn)
    {
        try { return BugLoadPullCfg(cn).BaseUrl; } catch { return "http://db.example.com"; }
    }

    string BugDetailTemplate(System.Data.Common.DbConnection cn)
    {
        try
        {
            var cfg = BugLoadPullCfg(cn);
            return string.IsNullOrWhiteSpace(cfg.DetailUrl) ? BugDefaultDetailUrl(cfg.BaseUrl) : cfg.DetailUrl;
        }
        catch { return BugDefaultDetailUrl(""); }
    }

    /// <summary>
    /// 重建筛选维度计数表（status/severity/type/testtype/handler）：导入后跑一次。
    /// 目的是让「筛选选项」不再每次对 bug_defect 做 distinct 全表扫描（数据量一大就是几十万行的扫描）。
    /// </summary>
    static void RebuildBugDim(System.Data.Common.DbConnection cn)
    {
        try
        {
            string now = Now();
            // 老数据没有“所属系统”的，用“发现系统”补一次（平台没给 belong 字段时就是这个情况）
            try
            {
                AuditStore.Exec(cn,
                    "update bug_defect set belong_system = found_system " +
                    "where (belong_system is null or belong_system='') and found_system is not null and found_system<>''");
            }
            catch (Exception ex) { Console.Error.WriteLine("[bugdim] backfill belong_system failed: " + ex.Message.Split('\n')[0]); }
            AuditStore.Exec(cn, "delete from bug_dim");
            AuditStore.Exec(cn,
                "insert into bug_dim (id, kind, value, cnt, updated_at) values (@id,'__total','', (select count(*) from bug_defect), @at)",
                ("@id", AuditStore.NewId("dm")), ("@at", now));
            foreach (var (col, kind) in new[] { ("status", "status"), ("severity", "severity"),
                                                ("bug_type", "type"), ("test_type", "testtype"), ("handler", "handler") })
            {
                var rows = AuditStore.Query(cn,
                    $"select {col} as v, count(*) as c from bug_defect where {col} is not null and {col}<>'' group by {col}");
                foreach (var r in rows)
                {
                    string v = AuditStore.S(r, "v");
                    if (v.Length == 0) continue;
                    AuditStore.Exec(cn,
                        "insert into bug_dim (id, kind, value, cnt, updated_at) values (@id,@k,@v,@c,@at)",
                        ("@id", AuditStore.NewId("dm")), ("@k", kind), ("@v", Clip(v, 118)),
                        ("@c", AuditStore.I(r, "c")), ("@at", now));
                }
            }
            // 项目维度（缺陷表里的项目名）
            foreach (var (kind, sql) in new[]
            {
                ("project", "select p.name as v, count(*) as c from bug_defect d left join bug_project p on d.project_id=p.id " +
                            "where p.name is not null and p.name<>'' group by p.name"),
                ("system", "select coalesce(d.belong_system,'') as v, count(*) as c from bug_defect d " +
                           "where d.belong_system is not null and d.belong_system<>'' group by d.belong_system"),
            })
            {
                foreach (var r in AuditStore.Query(cn, sql))
                {
                    string v = AuditStore.S(r, "v");
                    if (v.Length == 0) continue;
                    AuditStore.Exec(cn, "insert into bug_dim (id, kind, value, cnt, updated_at) values (@id,@k,@v,@c,@at)",
                        ("@id", AuditStore.NewId("dm")), ("@k", kind), ("@v", Clip(v, 118)),
                        ("@c", AuditStore.I(r, "c")), ("@at", now));
                }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("[bugdim] rebuild failed: " + ex.Message.Split('\n')[0]); }
    }

    public object BugOptions(Session s)
    {
        using var cn = Store.Open();
        List<object> projects, systems;
        var dimProjects = new List<(string Value, int Cnt)>();
        var dimSystems = new List<(string Value, int Cnt)>();
        try
        {
            foreach (var r in AuditStore.Query(cn, "select value, cnt from bug_dim where kind='system' order by cnt desc"))
                dimSystems.Add((AuditStore.S(r, "value"), AuditStore.I(r, "cnt")));
        }
        catch { }
        systems = dimSystems.Select(x => (object)new { value = x.Value, label = x.Value, count = x.Cnt }).ToList();
        try
        {
            foreach (var r in AuditStore.Query(cn, "select value, cnt from bug_dim where kind='project' order by cnt desc"))
                dimProjects.Add((AuditStore.S(r, "value"), AuditStore.I(r, "cnt")));
        }
        catch { }
        projects = dimProjects.Count > 0
            ? dimProjects.Select(x => (object)new { id = x.Value, name = x.Value, count = x.Cnt }).ToList()
            : AuditStore.Query(cn, "select id, name from bug_project order by name")
                .Select(r => (object)new { id = AuditStore.S(r, "id"), name = AuditStore.S(r, "name"), count = 0 }).ToList();
        var scenarios = AuditStore.Query(cn, "select * from bug_scenario order by name")
            .Select(r => new { id = AuditStore.S(r, "id"), projectId = AuditStore.S(r, "project_id"), name = AuditStore.S(r, "name") }).ToList();
        var labels = BugLabels(cn);
        // 选项 = 维度计数表(bug_dim，几十行) ∪ 字典(bug_dict)：
        // 不再对 bug_defect 做 distinct 全表扫描（那是随行数线性增长的）。
        var dimMap = new Dictionary<string, List<(string Value, int Cnt)>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // 老库第一次用：维度表是空的就先建一次（之后只在导入时重建）
            int dimCount = Conv(AuditStore.Scalar(cn, "select count(*) from bug_dim") ?? 0);
            if (dimCount == 0 && Conv(AuditStore.Scalar(cn, "select count(*) from bug_defect") ?? 0) > 0)
                RebuildBugDim(cn);
            foreach (var r in AuditStore.Query(cn, "select kind, value, cnt from bug_dim order by kind, value"))
            {
                string k = AuditStore.S(r, "kind");
                if (!dimMap.TryGetValue(k, out var list)) dimMap[k] = list = new List<(string, int)>();
                list.Add((AuditStore.S(r, "value"), AuditStore.I(r, "cnt")));
            }
        }
        catch { }
        List<object> Col(string col, string kind)
        {
            var vals = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (dimMap.TryGetValue(kind, out var dims))
                foreach (var (v0, _) in dims)
                    if (v0.Length > 0 && seen.Add(v0)) vals.Add(v0);
            foreach (var kv in labels)
            {
                int i = kv.Key.IndexOf('|');
                if (i <= 0) continue;
                if (!string.Equals(kv.Key.Substring(0, i), kind, StringComparison.OrdinalIgnoreCase)) continue;
                string code = kv.Key.Substring(i + 1);
                if (code.Length > 0 && seen.Add(code)) vals.Add(code);
            }
            return vals.Select(v => (object)new { value = v, label = BugLabelOf(labels, kind, v) }).ToList();
        }
        List<object> Unmapped(string col, string kind)
            => (dimMap.TryGetValue(kind, out var dims) ? dims.Select(x => x.Value) : new List<string>())
                .Where(v => v.Length > 0)
                .Where(v => BugLabelOf(labels, kind, v) == v)
                .Select(v => (object)new { kind, code = v }).ToList();
        var phases = new List<string>();     // 测试阶段不是主筛选，留空即可（用时按关键字搜）
        return new
        {
            projects, systems, scenarios,
            statuses = Col("status", "status"), severities = Col("severity", "severity"),
            types = Col("bug_type", "type"), testTypes = Col("test_type", "testtype"),
            handlers = Col("handler", "handler"), phases,
            unmapped = Unmapped("status", "status").Concat(Unmapped("severity", "severity"))
                .Concat(Unmapped("bug_type", "type")).Concat(Unmapped("test_type", "testtype")).ToList(),
            detailUrl = BugDetailTemplate(cn),
            baseUrl = BugBaseUrl(cn),
            total = dimMap.TryGetValue("__total", out var tot) && tot.Count > 0 ? tot[0].Cnt
                    : Conv(AuditStore.Scalar(cn, "select count(*) from bug_defect")),
        };
    }

    /* ================= 缺陷日报 ================= */

    /// <summary>
    /// 缺陷日报：按「场景 + 项目（可多选）+ 当天/时间段」汇总。
    /// 口径：
    ///  · 累计 = 选定场景/项目下**全部**缺陷，不按时间过滤；
    ///  · 当天新增 = 平台创建时间(bPublishTime→created_at_src)在区间；
    ///  · 当天已关闭/待解决 = 当前状态 + 平台更新时间(bUpdateTime→updated_at_src)在区间（缺失退回创建时间）。
    /// </summary>
    public object BugDaily(Session s, string scenario, List<string>? projects, List<string>? systems,
        string groupBy, string from, string to)
    {
        DateTime f, t;
        if (!DateTime.TryParse(from, out f)) f = DateTime.Today;
        if (!DateTime.TryParse(to, out t)) t = f;
        if (t < f) { var x = f; f = t; t = x; }
        string fs = f.ToString("yyyy-MM-dd") + " 00:00:00", ts = t.ToString("yyyy-MM-dd") + " 23:59:59";
        using var cn = Store.Open();
        var labels = BugLabels(cn);

        string scn = (scenario ?? "").Trim();
        var projSel = (projects ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var where = " where 1=1";
        var ps = new List<(string, object?)>();
        if (scn.Length > 0) { where += " and s.name=@scn"; ps.Add(("@scn", scn)); }
        if (projSel.Count > 0)
        {
            where += " and p.name in (" + string.Join(",", projSel.Select((_, i) => "@pj" + i)) + ")";
            for (int i = 0; i < projSel.Count; i++) ps.Add(("@pj" + i, projSel[i]));
        }
        var sysSel = (systems ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (sysSel.Count > 0)
        {
            where += " and d.belong_system in (" + string.Join(",", sysSel.Select((_, i) => "@sy" + i)) + ")";
            for (int i = 0; i < sysSel.Count; i++) ps.Add(("@sy" + i, sysSel[i]));
        }
        bool bySystem = string.Equals((groupBy ?? "").Trim(), "system", StringComparison.OrdinalIgnoreCase);
        string dimName = bySystem ? "所属系统" : "项目";

        // 一次取回需要的列，内存里按 项目/状态 汇总
        var rows = AuditStore.Query(cn,
            "select coalesce(p.name,'(未指定项目)') as pn, coalesce(nullif(d.belong_system,''),'(未指定系统)') as sy, " +
            "coalesce(d.status,'') as st, " +
            "coalesce(d.created_at_src,'') as ca, coalesce(nullif(d.updated_at_src,''), d.created_at_src, '') as ua " +
            "from bug_defect d left join bug_project p on d.project_id=p.id " +
            "left join bug_scenario s on d.scenario_id=s.id" + where, ps.ToArray());

        int totalAll = 0, newAll = 0, closedIn = 0, todoIn = 0;
        var byStatus = new Dictionary<string, int>(StringComparer.Ordinal);
        var perProject = new Dictionary<string, (int Total, Dictionary<string, int> St, int New, int Closed, int Todo)>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            string pn = AuditStore.S(r, "pn"), st = AuditStore.S(r, "st");
            if (bySystem) pn = AuditStore.S(r, "sy");        // 分组维度：按项目 / 按所属系统
            string ca = AuditStore.S(r, "ca"), ua = AuditStore.S(r, "ua");
            bool createdIn = ca.Length >= 10 && ca.CompareTo(fs) >= 0 && ca.CompareTo(ts) <= 0;
            bool updatedIn = ua.Length >= 10 && ua.CompareTo(fs) >= 0 && ua.CompareTo(ts) <= 0;
            totalAll++;
            byStatus[st] = (byStatus.TryGetValue(st, out var a) ? a : 0) + 1;
            if (createdIn) newAll++;
            if (updatedIn && st == "10706") closedIn++;
            if (updatedIn && st == "10702") todoIn++;

            if (!perProject.TryGetValue(pn, out var agg))
                perProject[pn] = agg = (0, new Dictionary<string, int>(StringComparer.Ordinal), 0, 0, 0);
            agg.Total++;
            agg.St[st] = (agg.St.TryGetValue(st, out var b) ? b : 0) + 1;
            if (createdIn) agg.New++;
            if (updatedIn && st == "10706") agg.Closed++;
            if (updatedIn && st == "10702") agg.Todo++;
            perProject[pn] = agg;
        }
        int St(Dictionary<string, int> m, string code) => m.TryGetValue(code, out var v) ? v : 0;

        string rangeLabel = f.Date == t.Date ? f.ToString("yyyyMMdd") : f.ToString("yyyyMMdd") + "-" + t.ToString("yyyyMMdd");
        var lines = new List<string> { rangeLabel, "场景：" + (scn.Length > 0 ? scn : "全部场景") };
        if (bySystem)
            lines.Add("所属系统：" + (sysSel.Count > 0 ? string.Join("、", sysSel) : "全部系统"));
        else
            lines.Add("项目：" + (projSel.Count > 0 ? string.Join("、", projSel) : "全部项目"));
        lines.Add($"截止到当下共 {totalAll}个bug，关闭{St(byStatus, "10706")}个，废弃{St(byStatus, "10708")}个，" +
                  $"拒绝{St(byStatus, "10704")}个，复测{St(byStatus, "10703")}个，待解决{St(byStatus, "10702")}个；");
        foreach (var kv in perProject.OrderByDescending(x => x.Value.Total))
            lines.Add($"{kv.Key}：共 {kv.Value.Total}个，关闭{St(kv.Value.St, "10706")}个，废弃{St(kv.Value.St, "10708")}个，" +
                      $"拒绝{St(kv.Value.St, "10704")}个，复测{St(kv.Value.St, "10703")}个，待解决{St(kv.Value.St, "10702")}个；" +
                      $"当天新增{kv.Value.New}个，已关闭{kv.Value.Closed}个，待解决{kv.Value.Todo}个；");
        lines.Add($"当天新增{newAll}个，已关闭{closedIn}个，待解决{todoIn}个；");

        return new
        {
            scenario = scn, projects = projSel, systems = sysSel, groupBy = bySystem ? "system" : "project",
            dimName, from = f.ToString("yyyy-MM-dd"), to = t.ToString("yyyy-MM-dd"), rangeLabel,
            asOf = Now(),
            all = new
            {
                total = totalAll, closed = St(byStatus, "10706"), discarded = St(byStatus, "10708"),
                rejected = St(byStatus, "10704"), retest = St(byStatus, "10703"), todo = St(byStatus, "10702"),
                byStatus = byStatus.OrderByDescending(kv => kv.Value)
                    .Select(kv => new { code = kv.Key, label = BugLabelOf(labels, "status", kv.Key), count = kv.Value }).ToList(),
            },
            period = new { newAll, closed = closedIn, todo = todoIn },
            groups = perProject.OrderByDescending(x => x.Value.Total).Select(kv => new
            {
                name = kv.Key, total = kv.Value.Total,
                closed = St(kv.Value.St, "10706"), discarded = St(kv.Value.St, "10708"),
                rejected = St(kv.Value.St, "10704"), retest = St(kv.Value.St, "10703"), todo = St(kv.Value.St, "10702"),
                newIn = kv.Value.New, closedIn = kv.Value.Closed, todoIn = kv.Value.Todo,
            }).ToList(),
            text = string.Join("\n", lines),
        };
    }

    /* ================= 编码字典 ================= */

    public object BugDictList(Session s)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        using var cn = Store.Open();
        var labels = BugLabels(cn);
        var rows = AuditStore.Query(cn, "select * from bug_dict order by kind, sort_no, code")
            .Select(r => new
            {
                id = AuditStore.S(r, "id"), kind = AuditStore.S(r, "kind"), code = AuditStore.S(r, "code"),
                label = AuditStore.S(r, "label"), sortNo = AuditStore.I(r, "sort_no"),
            }).ToList();
        // 数据里出现过、但还没起中文名的编码：让用户直接在这里补
        var observed = new List<object>();
        foreach (var (col, kind) in new[] { ("status", "status"), ("severity", "severity"), ("bug_type", "type"), ("test_type", "testtype") })
            foreach (var r in AuditStore.Query(cn, $"select distinct {col} as v from bug_defect where {col} is not null and {col}<>'' order by {col}"))
            {
                string v = AuditStore.S(r, "v");
                if (v.Length == 0) continue;
                if (labels.ContainsKey(kind + "|" + v)) continue;
                observed.Add(new { kind, code = v });
            }
        return new { rows, observed };
    }

    public object BugDictSave(Session s, string id, string kind, string code, string label, int sortNo)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        kind = (kind ?? "").Trim().ToLowerInvariant();
        if (kind != "status" && kind != "severity" && kind != "type" && kind != "testtype")
            throw new InvalidOperationException("类型只能是 status / severity / type / testtype");
        code = (code ?? "").Trim();
        if (code.Length == 0) throw new InvalidOperationException("编码不能为空");
        label = (label ?? "").Trim();
        if (label.Length == 0) throw new InvalidOperationException("中文名不能为空");
        using var cn = Store.Open();
        sortNo = sortNo <= 0 ? 100 : sortNo;
        if (string.IsNullOrWhiteSpace(id))
        {
            var exist = AuditStore.Scalar(cn, "select id from bug_dict where kind=@k and code=@c", ("@k", kind), ("@c", code));
            if (exist != null) id = Convert.ToString(exist) ?? "";
        }
        if (string.IsNullOrWhiteSpace(id))
            AuditStore.Exec(cn, "insert into bug_dict (id, kind, code, label, sort_no, created_at, created_by) values (@id,@k,@c,@l,@s,@at,@by)",
                ("@id", AuditStore.NewId("bw")), ("@k", kind), ("@c", code), ("@l", Clip(label, 80)), ("@s", sortNo),
                ("@at", Now()), ("@by", s.User.Username));
        else
            AuditStore.Exec(cn, "update bug_dict set kind=@k, code=@c, label=@l, sort_no=@s where id=@id",
                ("@k", kind), ("@c", code), ("@l", Clip(label, 80)), ("@s", sortNo), ("@id", id));
        Audit(cn, s.User.Username, "bugDictSave", kind + ":" + code, "编码字典：" + label);
        return new { ok = true };
    }

    /// <summary>
    /// 批量导入编码→中文：一行一条，支持 `10705=待处理` / `10705,待处理` / `10705\t待处理`。
    /// 用于把平台字典一次性贴进来（不用一条条点）。
    /// </summary>
    public object BugDictImport(Session s, string kind, string text)
    {
        RequireAdmin(s);
        kind = (kind ?? "").Trim().ToLowerInvariant();
        if (kind != "status" && kind != "severity" && kind != "type" && kind != "testtype")
            throw new InvalidOperationException("类型只能是 status / severity / type / testtype");
        using var cn = Store.Open();
        int saved = 0, skipped = 0;
        foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            string[] parts = line.Split(new[] { '=', ',', '\t', '，' }, 2);
            if (parts.Length < 2) { skipped++; continue; }
            string code = parts[0].Trim(), label = parts[1].Trim();
            if (code.Length == 0 || label.Length == 0) { skipped++; continue; }
            var exist = AuditStore.Scalar(cn, "select id from bug_dict where kind=@k and code=@c", ("@k", kind), ("@c", code));
            if (exist == null)
                AuditStore.Exec(cn, "insert into bug_dict (id, kind, code, label, sort_no, created_at, created_by) values (@id,@k,@c,@l,@s,@at,@by)",
                    ("@id", AuditStore.NewId("bw")), ("@k", kind), ("@c", code), ("@l", Clip(label, 80)), ("@s", saved + 1),
                    ("@at", Now()), ("@by", s.User.Username));
            else
                AuditStore.Exec(cn, "update bug_dict set label=@l where id=@id", ("@l", Clip(label, 80)), ("@id", Convert.ToString(exist) ?? ""));
            saved++;
        }
        Audit(cn, s.User.Username, "bugDictImport", kind, $"批量导入映射 {saved} 条（跳过 {skipped} 行）");
        return new { ok = true, saved, skipped };
    }

    public object BugDictDelete(Session s, string id)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        using var cn = Store.Open();
        int n = AuditStore.ExecCount(cn, "delete from bug_dict where id=@id", ("@id", id));
        if (n == 0) throw new InvalidOperationException("字典项不存在");
        Audit(cn, s.User.Username, "bugDictDelete", id, "");
        return new { ok = true };
    }

    /* ================= 分析 ================= */

    static string? BugSince(int days) => days > 0 ? DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd 00:00:00") : null;

    static (string Sql, List<(string, object?)> Ps) BugStatWhere(int days, List<string>? scenarioNames, bool needScenarioJoin,
        List<string>? projects = null, List<string>? systems = null)
    {
        var ps = new List<(string, object?)>();
        string sql = "";
        var since = BugSince(days);
        if (since != null) { sql += " and d.created_at_src>=@since"; ps.Add(("@since", since)); }
        var names = (scenarioNames ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (names.Count > 0 && needScenarioJoin)
        {
            sql += " and s.name in (" + string.Join(",", names.Select((_, i) => "@sn" + i)) + ")";
            for (int i = 0; i < names.Count; i++) ps.Add(("@sn" + i, names[i]));
        }
        var sysNames = (systems ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (sysNames.Count > 0)
        {
            sql += " and d.belong_system in (" + string.Join(",", sysNames.Select((_, i) => "@sy" + i)) + ")";
            for (int i = 0; i < sysNames.Count; i++) ps.Add(("@sy" + i, sysNames[i]));
        }
        // 项目筛选：挂在 d.id 上的子查询，不必改每个分组查询的 FROM
        var projs = (projects ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (projs.Count > 0)
        {
            sql += " and d.id in (select d2.id from bug_defect d2 join bug_project p2 on d2.project_id=p2.id where p2.name in (" +
                   string.Join(",", projs.Select((_, i) => "@pj" + i)) + "))";
            for (int i = 0; i < projs.Count; i++) ps.Add(("@pj" + i, projs[i]));
        }
        return (sql, ps);
    }

    public object BugStats(Session s, int days, List<string>? scenarioNames, List<string>? projects = null,
        List<string>? systems = null)
    {
        using var cn = Store.Open();
        bool hasSc = (scenarioNames ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x));
        string joinFrom = " from bug_defect d left join bug_scenario s on d.scenario_id=s.id ";
        string plainFrom = " from bug_defect d ";

        var (w1, p1) = BugStatWhere(days, scenarioNames, hasSc, projects, systems);
        int total = Conv(AuditStore.Scalar(cn, "select count(*)" + (hasSc ? joinFrom : plainFrom) + " where 1=1" + w1, p1.ToArray()));

        var labels = BugLabels(cn);
        List<object> Group(string col, string kind)
        {
            var (w, ps) = BugStatWhere(days, scenarioNames, hasSc, projects, systems);
            string from = hasSc ? joinFrom : plainFrom;
            string c = hasSc ? "d." + col : "d." + col;
            var rows = AuditStore.Query(cn,
                $"select coalesce({c},'未知') as name, count(*) as cnt" + from + " where 1=1" + w +
                $" group by {c} order by cnt desc", ps.ToArray());
            return rows.Select(r =>
            {
                string code = AuditStore.S(r, "name");
                return (object)new { name = BugLabelOf(labels, kind, code), code, count = AuditStore.I(r, "cnt") };
            }).ToList();
        }
        var byStatus = Group("status", "status");
        var bySeverity = Group("severity", "severity");
        var byBugType = Group("bug_type", "type");

        var (wp, pp) = BugStatWhere(days, scenarioNames, hasSc, projects, systems);
        string projFrom = hasSc
            ? " from bug_defect d left join bug_project p on d.project_id=p.id left join bug_scenario s on d.scenario_id=s.id "
            : " from bug_defect d left join bug_project p on d.project_id=p.id ";
        var byProject = AuditStore.Query(cn,
                "select coalesce(p.name,'未知') as name, count(*) as cnt" + projFrom + " where 1=1" + wp +
                " group by p.name order by cnt desc limit 20", pp.ToArray())
            .Select(r => (object)new { name = AuditStore.S(r, "name"), count = AuditStore.I(r, "cnt") }).ToList();

        var (ws, pss) = BugStatWhere(days, scenarioNames, true, projects, systems);
        var byScenario = AuditStore.Query(cn,
                "select coalesce(s.name,'未知') as name, count(*) as cnt " + joinFrom + " where 1=1" + ws +
                " group by s.name order by cnt desc limit 50", pss.ToArray())
            .Select(r => (object)new { name = AuditStore.S(r, "name"), count = AuditStore.I(r, "cnt") }).ToList();

        var (wt, pt) = BugStatWhere(days, scenarioNames, hasSc, projects, systems);
        var trendRows = AuditStore.Query(cn,
            "select substr(d.created_at_src,1,10) as d, count(*) as cnt " + (hasSc ? joinFrom : plainFrom) +
            " where d.created_at_src is not null and length(d.created_at_src)>=10" + wt +
            " group by substr(d.created_at_src,1,10) order by d desc limit 90", pt.ToArray());
        var trend = trendRows.Select(r => new { date = AuditStore.S(r, "d"), count = AuditStore.I(r, "cnt") }).ToList();
        trend.Reverse();

        // 处理人 × 状态：一屏看清“谁手上还有多少没关”
        var (wh, ph) = BugStatWhere(days, scenarioNames, true, projects, systems);
        var cells = AuditStore.Query(cn,
                "select coalesce(nullif(trim(d.handler),''),'未指定') as handler, coalesce(nullif(trim(d.status),''),'未知') as status, count(*) as cnt " +
                joinFrom + " where 1=1" + wh + " group by handler, status order by handler, status", ph.ToArray());
        var statusCodes = cells.Select(r => AuditStore.S(r, "status")).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        var statusCols = statusCodes.Select(c => BugLabelOf(labels, "status", c)).ToList();   // 表头显示中文
        var byHandler = new SortedDictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var r in cells)
        {
            string h = AuditStore.S(r, "handler"), st = AuditStore.S(r, "status");
            string label = BugLabelOf(labels, "status", st);
            if (!byHandler.ContainsKey(h)) byHandler[h] = new Dictionary<string, int>(StringComparer.Ordinal);
            byHandler[h][label] = AuditStore.I(r, "cnt");
        }
        var handlerRows = byHandler.Select(kv => new
        {
            handler = kv.Key,
            total = kv.Value.Values.Sum(),
            statusCounts = kv.Value,
        }).OrderByDescending(x => x.total).ThenBy(x => x.handler, StringComparer.Ordinal).ToList();
        int handlerTotal = handlerRows.Sum(x => x.total);

        return new
        {
            days, total,
            byStatus, bySeverity, byBugType, byProject, byScenario, trend,
            handler = new { total = handlerTotal, statusColumns = statusCols, statusColumnCodes = statusCodes, rows = handlerRows },
        };
    }

    /* ================= 内网拉取 ================= */

    /// <summary>自动拉取配置（**本机**私有，不写共享审核库）：避免每台装了插件的机器都去拉。</summary>
    sealed class BugAutoCfg
    {
        public bool Enabled = false;          // 默认关闭
        public int Minutes = 10;              // 默认 10 分钟
        public string Operator = "";           // 开启人（显示名（用户名）），自动拉取的留痕用
        public string UpdatedAt = "";
    }

    string BugAutoCfgPath => Path.Combine(Store.PluginDir, "pull-auto.json");

    BugAutoCfg BugLoadAutoCfg()
    {
        var cfg = new BugAutoCfg();
        try
        {
            string p = BugAutoCfgPath;
            if (!File.Exists(p)) return cfg;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
            var r = doc.RootElement;
            if (r.TryGetProperty("enabled", out var en)) cfg.Enabled = en.GetBoolean();
            if (r.TryGetProperty("minutes", out var mi)) cfg.Minutes = mi.GetInt32();
            if (r.TryGetProperty("operator", out var op)) cfg.Operator = op.GetString() ?? "";
            if (r.TryGetProperty("updatedAt", out var up)) cfg.UpdatedAt = up.GetString() ?? "";
            if (cfg.Minutes <= 0) cfg.Minutes = 10;
        }
        catch (Exception ex) { Console.Error.WriteLine("[bugauto] read failed: " + ex.Message.Split('\n')[0]); }
        return cfg;
    }

    void BugSaveAutoCfg(BugAutoCfg cfg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BugAutoCfgPath) ?? ".");
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                enabled = cfg.Enabled, minutes = cfg.Minutes, @operator = cfg.Operator, updatedAt = cfg.UpdatedAt,
            });
            File.WriteAllText(BugAutoCfgPath, json);
        }
        catch (Exception ex) { Console.Error.WriteLine("[bugauto] write failed: " + ex.Message.Split('\n')[0]); }
    }

    sealed class BugPullCfg
    {
        public string BaseUrl = "http://db.example.com";
        public string BearerToken = "";
        public int PageNum = 1;
        public int PageSize = 10000;
        public string BpName = "";
        public string DetailUrl = "";        // 详情页链接模板（支持 {base} {bugId} {bugNo}）
        public int AutoEnabled = 0;          // 1 = 定时自动拉取
        public int AutoMinutes = 5;          // 间隔（分钟，最小 1）
        public string LoginUser = "";        // 平台登录账号（可选：token 失效时自动续期用）
        public string LoginPwd = "";         // 平台登录口令（本机/审核库加密保存，不落明文）
        public string LastRunAt = "";
        public string LastState = "";        // done / error
        public string LastResult = "";
    }

    static BugPullCfg BugLoadPullCfg(System.Data.Common.DbConnection cn)
    {
        var cfg = new BugPullCfg();
        var rows = AuditStore.Query(cn, "select * from bug_config where id='pull'");
        if (rows.Count == 0) return cfg;
        var r = rows[0];
        cfg.BaseUrl = AuditStore.S(r, "base_url");
        if (cfg.BaseUrl.Length == 0) cfg.BaseUrl = "http://db.example.com";
        string enc = AuditStore.S(r, "token_enc");
        if (enc.Length > 0)
        {
            try { cfg.BearerToken = Secrets.UnprotectShared(enc); } catch { cfg.BearerToken = ""; }
        }
        cfg.PageNum = AuditStore.I(r, "page_num") > 0 ? AuditStore.I(r, "page_num") : 1;
        cfg.PageSize = AuditStore.I(r, "page_size") > 0 ? AuditStore.I(r, "page_size") : 10000;
        cfg.BpName = AuditStore.S(r, "bp_name");
        cfg.DetailUrl = AuditStore.S(r, "detail_url");
        cfg.AutoEnabled = AuditStore.I(r, "auto_enabled");
        cfg.AutoMinutes = AuditStore.I(r, "auto_minutes") > 0 ? AuditStore.I(r, "auto_minutes") : 5;
        cfg.LoginUser = AuditStore.S(r, "login_user");
        string pwdEnc = AuditStore.S(r, "login_pwd_enc");
        if (pwdEnc.Length > 0) { try { cfg.LoginPwd = Secrets.UnprotectShared(pwdEnc); } catch { cfg.LoginPwd = ""; } }
        cfg.LastRunAt = AuditStore.S(r, "last_run_at");
        cfg.LastState = AuditStore.S(r, "last_state");
        cfg.LastResult = AuditStore.S(r, "last_result");
        return cfg;
    }

    static void BugSavePullCfg(System.Data.Common.DbConnection cn, BugPullCfg cfg, Session s)
    {
        string enc = string.IsNullOrWhiteSpace(cfg.BearerToken) ? "" : Secrets.ProtectShared(cfg.BearerToken);
        string now = Now();
        string pwdEnc2 = string.IsNullOrWhiteSpace(cfg.LoginPwd) ? "" : Secrets.ProtectShared(cfg.LoginPwd);
        if (AuditStore.Scalar(cn, "select id from bug_config where id='pull'") == null)
            AuditStore.Exec(cn,
                "insert into bug_config (id, base_url, token_enc, page_num, page_size, bp_name, auto_enabled, auto_minutes, updated_at, updated_by, login_user, login_pwd_enc) values ('pull',@b,@t,@pn,@ps,@bp,@ae,@am,@at,@by,@lu,@lp)",
                ("@b", cfg.BaseUrl), ("@t", enc), ("@pn", cfg.PageNum), ("@ps", cfg.PageSize), ("@bp", cfg.BpName),
                ("@ae", cfg.AutoEnabled), ("@am", cfg.AutoMinutes), ("@at", now), ("@by", s.User.Username),
                ("@lu", cfg.LoginUser), ("@lp", pwdEnc2));
        else
            AuditStore.Exec(cn,
                "update bug_config set base_url=@b, token_enc=@t, page_num=@pn, page_size=@ps, bp_name=@bp, auto_enabled=@ae, auto_minutes=@am, updated_at=@at, updated_by=@by, login_user=@lu, login_pwd_enc=@lp where id='pull'",
                ("@b", cfg.BaseUrl), ("@t", enc), ("@pn", cfg.PageNum), ("@ps", cfg.PageSize), ("@bp", cfg.BpName),
                ("@ae", cfg.AutoEnabled), ("@am", cfg.AutoMinutes), ("@at", now), ("@by", s.User.Username),
                ("@lu", cfg.LoginUser), ("@lp", pwdEnc2));
    }

    /// <summary>默认详情页地址（现场实测）：/test/defect/bugDetail?bugId=…&bNo=…&fresh=true</summary>
    static string BugDefaultDetailUrl(string baseUrl)
        => (string.IsNullOrWhiteSpace(baseUrl) ? "http://db.example.com" : baseUrl.TrimEnd('/'))
           + "/test/defect/bugDetail?bugId={bugId}&bNo={bugNo}&fresh=true";

    static string BugMaskToken(string token)
    {
        string t = (token ?? "").Trim();
        if (t.Length == 0) return "";
        if (t.Length <= 12) return "********";
        return t.Substring(0, 6) + "…" + t.Substring(t.Length - 4);
    }

    public object BugPullConfig(Session s)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        using var cn = Store.Open();
        EnsureBugConfigColumns(cn);      // 老库没有自动拉取那几列时先补上，否则 select 会报 Unknown column
        var cfg = BugLoadPullCfg(cn);
        return new
        {
            baseUrl = cfg.BaseUrl,
            pageNum = cfg.PageNum,
            pageSize = cfg.PageSize,
            bpName = cfg.BpName,
            tokenSet = cfg.BearerToken.Length > 0,
            tokenPreview = BugMaskToken(cfg.BearerToken),
            autoEnabled = BugLoadAutoCfg().Enabled ? 1 : 0,
            autoMinutes = BugLoadAutoCfg().Minutes,
            autoOperator = BugLoadAutoCfg().Operator,
            loginUser = cfg.LoginUser,
            loginPwdSet = cfg.LoginPwd.Length > 0,
            autoRelogin = (cfg.LoginUser.Length > 0 && cfg.LoginPwd.Length > 0),
            autostart = BugAutostartState(),
            autoLocal = true,
            lastRunAt = cfg.LastRunAt,
            lastState = cfg.LastState,
            lastResult = cfg.LastResult,
        };
    }

    public object BugPullSave(Session s, string baseUrl, string bearerToken, int pageNum, int pageSize, string bpName,
        bool autoEnabled = false, int autoMinutes = 5, string detailUrl = "", string loginUser = "", string loginPwd = "")
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        EnsureBugConfigColumns(cn);
        var cfg = BugLoadPullCfg(cn);
        cfg.BaseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(cfg.BaseUrl)) throw new InvalidOperationException("内网地址不能为空");
        string t = (bearerToken ?? "").Trim();
        // 空 = 保留原 Token；界面回填的是打了码的预览串，不能当新 Token 存进去
        if (t.Length > 0 && !t.Contains('…') && t != "********")
        {
            if (t.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) t = t.Substring(7).Trim();
            cfg.BearerToken = t;
        }
        cfg.PageNum = Math.Max(1, pageNum);
        cfg.PageSize = Math.Max(1, pageSize);
        cfg.BpName = (bpName ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(detailUrl)) cfg.DetailUrl = Clip(detailUrl.Trim(), 400);
        cfg.LoginUser = (loginUser ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(loginPwd) && loginPwd != "********") cfg.LoginPwd = loginPwd;
        // 自动拉取开关：写**本机**文件（不进共享审核库，避免每台机器都在拉）
        var auto = BugLoadAutoCfg();
        auto.Enabled = autoEnabled;
        auto.Minutes = autoMinutes > 0 ? Math.Min(autoMinutes, 1440) : 10;
        if (auto.Enabled) auto.Operator = UserLabel(s.User.Username, s.User.DisplayName);
        auto.UpdatedAt = Now();
        BugSaveAutoCfg(auto);
        BugSavePullCfg(cn, cfg, s);
        BugSyncAutostart(auto.Enabled);
        // 开启 → 立刻把后台拉取进程拉起来（关掉则由它自己在下个循环退出）
        if (auto.Enabled) EnsureAutoPullDaemon();
        Audit(cn, s.User.Username, "bugPullSave", cfg.BaseUrl, $"保存内网拉取配置；Token {(cfg.BearerToken.Length > 0 ? "已保存" : "未设置")}");
        return new
        {
            ok = true, baseUrl = cfg.BaseUrl, pageNum = cfg.PageNum, pageSize = cfg.PageSize, bpName = cfg.BpName,
            tokenSet = cfg.BearerToken.Length > 0, autoEnabled = cfg.AutoEnabled, autoMinutes = cfg.AutoMinutes,
        };
    }

    /// <summary>从浏览器「Copy as cURL」里取 baseUrl / Bearer / pageNum / pageSize / bPName（不保存 Cookie 口令）。</summary>
    public object BugPullParseCurl(Session s, string curl)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        // Chrome「Copy as cURL」在 Windows 上有两套转义：cmd 风格（^"、^&、^%^E6…、行尾 ^）与 bash 风格（\"、\ 续行）。
        // 先去掉续行，再把 cmd 的 ^ 全部剥掉 —— 剥完 `^%^E6` 正好还原成 `%E6`、`^&` 还原成 `&`。
        string text = (curl ?? "").Replace("^\r\n", "").Replace("^\n", "").Replace("\\\r\n", "").Replace("\\\n", "");
        text = text.Replace("^", "");
        string lower = text.ToLowerInvariant();
        string token = "";
        int i = lower.IndexOf("authorization:", StringComparison.Ordinal);
        if (i >= 0)
        {
            string rest = text.Substring(i + "authorization:".Length);
            var parts = rest.Split(new[] { ' ', '\t', '\r', '\n', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts)
            {
                string v = p.Trim().TrimEnd('\\');
                if (v.Length == 0) continue;
                if (v.Equals("bearer", StringComparison.OrdinalIgnoreCase) || v == "***" || v == ":") continue;
                token = v;
                break;
            }
        }
        if (token.Length == 0)
        {
            int j = text.IndexOf("Admin-Token=", StringComparison.Ordinal);
            if (j >= 0)
            {
                string rest = text.Substring(j + "Admin-Token=".Length);
                token = rest.Split(new[] { ';', ' ', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            }
        }
        if (token.Length == 0) throw new InvalidOperationException("没找到 Authorization Bearer 或 Admin-Token —— 请在浏览器里「Copy as cURL」后整段粘贴");

        string url = "";
        foreach (var prefix in new[] { "http://", "https://" })
        {
            int k = lower.IndexOf(prefix, StringComparison.Ordinal);
            if (k < 0) continue;
            string rest = text.Substring(k);
            int end = rest.IndexOfAny(new[] { ' ', '"', '\'', '\r', '\n' });
            url = (end > 0 ? rest.Substring(0, end) : rest).TrimEnd('\\');
            break;
        }
        if (url.Length == 0) throw new InvalidOperationException("没找到 http(s) 地址");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new InvalidOperationException("URL 无效：" + url);
        string baseUrl = uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);

        int pageNum = 1, pageSize = 10000;
        string bpName = "";
        var q = uri.Query.TrimStart('?');
        foreach (var kv in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = kv.IndexOf('=');
            string key = idx > 0 ? Uri.UnescapeDataString(kv.Substring(0, idx)) : kv;
            string val = idx > 0 ? Uri.UnescapeDataString(kv.Substring(idx + 1)) : "";
            if (key == "pageNum" && int.TryParse(val, out var a)) pageNum = a;
            else if (key == "pageSize" && int.TryParse(val, out var b)) pageSize = b;
            else if (key == "bPName") bpName = val;
        }
        return new { baseUrl, bearerToken = token, pageNum, pageSize, bpName };
    }

    /// <summary>bug_config 的“后补列”在读写两条路径上自愈（老审核库不用等管理员点升级）。</summary>
    void EnsureBugConfigColumns(System.Data.Common.DbConnection cn)
    {
        try
        {
            bool isMySql = Store.IsMySql;
            string db = Store.Cfg.Database ?? "";
            var cols = AuditStore.ColumnsOf(cn, "bug_config", isMySql, db);
            (string Name, string Def)[] want =
            {
                ("detail_url", "detail_url varchar(400) default ''"),
                ("auto_enabled", "auto_enabled int default 0"),
                ("auto_minutes", "auto_minutes int default 5"),
                ("last_run_at", "last_run_at varchar(32) default ''"),
                ("last_state", "last_state varchar(16) default ''"),
                ("last_result", "last_result varchar(500) default ''"),
                ("login_user", "login_user varchar(64) default ''"),
                ("login_pwd_enc", "login_pwd_enc varchar(400) default ''"),
            };
            foreach (var (name, def) in want)
            {
                if (cols.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase))) continue;
                try
                {
                    AuditStore.Exec(cn, "alter table bug_config add column " + def);
                    BugLog("bug_config add column " + name);
                }
                catch (Exception ex) { BugLog("bug_config add column " + name + " failed: " + ex.Message.Split('\n')[0]); }
            }
        }
        catch (Exception ex) { BugLog("ensure bug_config columns failed: " + ex.Message.Split('\n')[0]); }
    }

    /// <summary>
    /// 粘贴平台缺陷详情地址（如 http://db.example.com/test/defect/bugDetail?bugId=xxx&amp;bNo=BUG-…&amp;fresh=true）
    /// → 抽出 baseUrl 并把这一条的具体值替换成 {bugId}/{bugNo} 占位符，得到可复用的链接模板。
    /// </summary>
    public object BugPullParseUrl(Session s, string url)
    {
        RequireAdmin(s);
        string raw = (url ?? "").Trim();
        if (raw.Length == 0) throw new InvalidOperationException("请粘贴一条缺陷详情页地址");
        if (!raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)) raw = "http://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("URL 格式不对：" + raw);
        string baseUrl = uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);
        string bugId = "", bugNo = "";
        var kept = new List<string>();
        foreach (var kv in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            string k = eq > 0 ? Uri.UnescapeDataString(kv.Substring(0, eq)) : kv;
            string v = eq > 0 ? Uri.UnescapeDataString(kv.Substring(eq + 1)) : "";
            if (string.Equals(k, "bugId", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "bugid", StringComparison.OrdinalIgnoreCase))
            { bugId = v; kept.Add(k + "={bugId}"); }
            else if (string.Equals(k, "bNo", StringComparison.OrdinalIgnoreCase))
            { bugNo = v; kept.Add(k + "={bugNo}"); }
            else kept.Add(eq > 0 ? k + "=" + Uri.EscapeDataString(v) : k);
        }
        if (bugId.Length == 0 && bugNo.Length == 0)
            throw new InvalidOperationException("URL 里没有 bugId / bNo 参数，判断不出详情链接模板");
        string tpl = baseUrl + uri.AbsolutePath + (kept.Count > 0 ? "?" + string.Join("&", kept) : "");
        return new { ok = true, baseUrl, detailUrl = tpl, bugId, bugNo };
    }

    static readonly ConcurrentDictionary<string, BugPullJob> BugPullJobs = new();
    static int BugPullRunning;                     // 0/1：同一时间只允许一个拉取任务（手动或定时）
    static int BugSchemaChecked;                   // 拉取前的幂等结构检查每进程只做一次（MySQL 上每次跑要几十秒）
    static System.Threading.Timer? BugAutoTimer;

    sealed class BugPullJob
    {
        public string State = "running", Message = "准备中…";
        public DateTime StartAt = DateTime.Now;
        public string Error = "";
        public string Trigger = "manual";
        public object? Result;
    }

    public object BugPullStart(Session s)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        // 这里绝不做同步 I/O；真正的活在后台任务里（见 BugStartPullJob）
        if (System.Threading.Interlocked.CompareExchange(ref BugPullRunning, 1, 0) != 0)
            throw new InvalidOperationException("已经有一个拉取任务在跑，等它结束（或看下面的进度）");
        var r = BugStartPullJob(UserLabel(s.User.Username, s.User.DisplayName), "manual", alreadyLocked: true);
        return r;
    }

    /// <summary>建任务并后台执行；返回 {jobId,started}。alreadyLocked=true 表示调用方已占住 BugPullRunning。</summary>
    object BugStartPullJob(string user, string trigger, bool alreadyLocked)
    {
        if (!alreadyLocked && System.Threading.Interlocked.CompareExchange(ref BugPullRunning, 1, 0) != 0)
            return new { jobId = "", started = false, busy = true };
        string jobId = Guid.NewGuid().ToString("N").Substring(0, 12);
        var job = new BugPullJob { Message = "准备中…", Trigger = trigger };
        BugPullJobs[jobId] = job;
        foreach (var k in BugPullJobs.Keys)
            if ((DateTime.Now - BugPullJobs[k].StartAt).TotalHours > 6) BugPullJobs.TryRemove(k, out _);
        Task.Run(() => BugRunPullJob(job, user, trigger));
        return new { jobId, started = true };
    }

    void BugRunPullJob(BugPullJob job, string user, string trigger)
    {
        string mode = "", summary = "";
        try
        {
            if (System.Threading.Interlocked.CompareExchange(ref BugSchemaChecked, 1, 0) == 0)
            {
                job.Message = "检查审核库结构（仅首次）…";
                // 只建本域的 bug_* 表（6 条 create if not exists，约 0.5s）；
                // 跑全量 EnsureSchema 在 MySQL 上要几十秒（每张表查列/建索引），不能放在拉取路径上。
                try
                {
                    using var cn0 = Store.Open();
                    foreach (var ddl in AuditStore.Schema)
                        if (System.Text.RegularExpressions.Regex.IsMatch(ddl, @"create\s+table\s+if\s+not\s+exists\s+bug_",
                                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                            AuditStore.Exec(cn0, ddl);
                }
                catch (Exception exSch) { BugLog("ensure bug tables before pull failed: " + exSch.Message.Split('\n')[0]); }
            }
            job.Message = "读取拉取配置…";
            BugPullCfg cfg;
            using (var cn = Store.Open())
            {
                EnsureBugConfigColumns(cn);
                cfg = BugLoadPullCfg(cn);
            }
            if (cfg.BearerToken.Length == 0)
                throw new InvalidOperationException("还没配置 Bearer Token —— 可以先粘贴 curl 一键解析，或手工填入后保存");
            BugLog($"=== pull start ({trigger}) base={cfg.BaseUrl} bPName={cfg.BpName} pageSize={cfg.PageSize} tokenLen={cfg.BearerToken.Length}");
            job.Message = "拉取缺陷列表（分页 JSON）…";
            List<BugRow> rows;
            string fileName;
            try
            {
                rows = BugFetchListWithRelogin(cfg, msg => job.Message = msg, BugLog);
                mode = "list";
                fileName = "缺陷列表" + (string.IsNullOrWhiteSpace(cfg.BpName) ? "（全部项目）" : "（bPName=" + cfg.BpName.Trim() + "）");
            }
            catch (BugTokenExpiredException) { throw; }     // token 失效就别再去试导出通道了，直接抛给外层
            catch (Exception exList)
            {
                job.Message = "列表接口不可用（" + exList.Message.Split('\n')[0] + "），改用导出 xlsx…";
                BugLog("list failed -> export: " + exList.Message.Split('\n')[0]);
                var (fn, bytes) = BugFetchExport(cfg, msg => job.Message = msg);
                job.Message = "解析 Excel…";
                (_, rows) = BugParseRows(bytes);
                fileName = fn;
                mode = "export";
            }
            if (rows.Count == 0)
                throw new InvalidOperationException(mode == "list"
                    ? "列表接口返回 0 行（检查 bPName 是否写对、Token 是否属于该项目）"
                    : "Excel 没有数据行（检查 pageSize / 筛选是否过窄）");
            job.Message = $"导入 {rows.Count} 行…";
            var import = BugImportRowsDirect(fileName, rows, user);
            job.Result = new { fileName, rowCount = rows.Count, mode, trigger, import };
            job.State = "done";
            summary = $"完成（{(mode == "list" ? "列表接口" : "导出 xlsx")}）：{fileName} 共 {rows.Count} 行（新增 {BugGetInt(import, "inserted")}、更新 {BugGetInt(import, "updated")}、失败 {BugGetInt(import, "failed")}）";
            var errs = import.GetType().GetProperty("errors")?.GetValue(import) as List<string>;
            var firstErr = errs?.FirstOrDefault();
            if (!string.IsNullOrEmpty(firstErr)) summary += "；首个错误：" + Clip(firstErr, 200);
            job.Message = summary;
            BugLog("import " + mode + " -> " + summary);
            if (errs != null) foreach (var e in errs.Take(30)) BugLog("  row-error: " + e);
        }
        catch (BugTokenExpiredException tex)
        {
            job.State = "token_expired";
            job.Error = tex.Message;
            job.Message = "Token 已失效：" + tex.Message + " —— 请重新在浏览器登录后粘贴 curl/token（或在「内网拉取」里填自动登录账号口令，让它自动续期）";
            BugLog("pull TOKEN EXPIRED (" + trigger + "): " + tex.Message);
        }
        catch (Exception ex)
        {
            job.State = "error";
            job.Error = ex.Message;
            job.Message = "拉取失败：" + ex.Message.Split('\n')[0];
            BugLog("pull FAILED (" + trigger + "): " + ex.Message);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref BugPullRunning, 0);
            // 把上次运行结果写回配置，界面能看到“上次自动拉取：xx / 成功或失败原因”
            try
            {
                using var cn2 = Store.Open();
                EnsureBugConfigColumns(cn2);
                AuditStore.Exec(cn2,
                    "update bug_config set last_run_at=@at, last_state=@st, last_result=@rs where id='pull'",
                    ("@at", Now()), ("@st", job.State), ("@rs", Clip(string.IsNullOrEmpty(summary) ? job.Message : summary, 480)));
            }
            catch (Exception ex2) { BugLog("save last run failed: " + ex2.Message.Split('\n')[0]); }
        }
    }

    /// <summary>
    /// 自动拉取改成**独立后台进程**：DBX 一关，侧车就被杀掉，进程内定时器跟着没了 → 没人持续请求，token 就过期。
    /// 做法是再起一个 `exe --auto-pull --dbx-data <同一目录>`，它不依赖 DBX 生命周期，按本机 pull-auto.json 的间隔拉。
    /// 单实例靠命名 Mutex 保证（多开 DBX 不会起出多个拉取进程）。
    /// </summary>
    public void EnsureAutoPullDaemon()
    {
        try
        {
            var cfg = BugLoadAutoCfg();
            BugSyncAutostart(cfg.Enabled);      // 开关状态同步到“开机自启”（重启后也能继续拉，token 才不会掉）
            if (!cfg.Enabled) return;
            // 先看是不是已经在跑（互斥体；Global 没权限会自动降级到 Local）
            bool running = true;
            var probe = BugOpenDaemonMutex(out bool already);
            if (probe != null) { running = false; try { probe.ReleaseMutex(); } catch { } probe.Dispose(); }
            else if (already) running = true;
            if (running) return;

            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0) { BugLog("daemon: 取不到自身 exe 路径，跳过"); return; }
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--auto-pull --dbx-data \"" + Store.DataDir + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            var p = System.Diagnostics.Process.Start(psi);
            BugLog("daemon spawned pid=" + (p?.Id.ToString() ?? "?") + " interval=" + cfg.Minutes + "min operator=" + cfg.Operator);
        }
        catch (Exception ex) { BugLog("daemon spawn failed: " + ex.Message.Split('\n')[0]); }
    }

    public const string BugDaemonMutexName = "Global\\demo_sqlcr_autopull";

    /// <summary>后台拉取进程主循环（--auto-pull 时由 Program 调用；关掉开关后自己退出）。</summary>
    public void RunAutoPullDaemon()
    {
        // 单实例：拿不到互斥体说明已经有一个在跑，直接退出
        var mutex = BugOpenDaemonMutex(out bool dup);
        if (dup)
        {
            BugLog("daemon: 已有一个后台拉取进程在跑，本进程退出");
            return;
        }
        if (mutex == null) BugLog("daemon: 互斥体拿不到（可能没权限），仍继续运行，注意别开多个 DBX");

        try
        {
            BugLog("daemon started; pid=" + Environment.ProcessId);
            while (true)
            {
                try
                {
                    var cfg = BugLoadAutoCfg();
                    if (!cfg.Enabled)
                    {
                        BugLog("daemon: 自动拉取已关闭，进程退出");
                        return;
                    }
                    // 平台会话滑动过期（若依默认 30 分钟不活动即失效、剩余 20 分钟内会续期）：
                    // 间隔最大压到 10 分钟，避免用户填 60 分钟后 token 提前过期。
                    int minutes = Math.Clamp(cfg.Minutes > 0 ? cfg.Minutes : 10, 1, 10);
                    DateTime last;
                    bool hasLast = false;
                    try
                    {
                        using var cn = Store.Open();
                        EnsureBugConfigColumns(cn);
                        var c2 = BugLoadPullCfg(cn);
                        hasLast = DateTime.TryParse(c2.LastRunAt, out last);
                        if (!hasLast) last = DateTime.MinValue;
                        if (!string.IsNullOrWhiteSpace(c2.BearerToken) && c2.BearerToken.Length > 0)
                        {
                            var c3 = c2;
                            if ((DateTime.Now - last).TotalMinutes >= minutes)
                            {
                                BugLog("daemon: 到点拉取（间隔 " + minutes + "min）");
                                RunPullOnce(c3, string.IsNullOrWhiteSpace(cfg.Operator) ? "自动" : cfg.Operator + "（自动）");
                            }
                        }
                    }
                    catch (Exception ex0) { BugLog("daemon tick failed: " + ex0.Message.Split('\n')[0]); }
                }
                catch (Exception ex) { BugLog("daemon loop error: " + ex.Message.Split('\n')[0]); }
                System.Threading.Thread.Sleep(30000);
            }
        }
        finally
        {
            try { mutex?.ReleaseMutex(); } catch { }
            mutex?.Dispose();
        }
    }

    /// <summary>后台进程里跑一次拉取（复用与手动/定时相同的取数+入库逻辑）。</summary>
    void RunPullOnce(BugPullCfg cfg, string operatorLabel)
    {
        string mode = "", summary = "";
        try
        {
            List<BugRow> rows;
            string fileName;
            try
            {
                rows = BugFetchListWithRelogin(cfg, _ => { }, BugLog);
                mode = "list";
                fileName = "缺陷列表" + (string.IsNullOrWhiteSpace(cfg.BpName) ? "（全部项目）" : "（bPName=" + cfg.BpName.Trim() + "）");
            }
            catch (BugTokenExpiredException) { throw; }
            catch (Exception exList)
            {
                BugLog("daemon: list failed -> export: " + exList.Message.Split('\n')[0]);
                var (fn, bytes) = BugFetchExport(cfg, _ => { });
                (_, rows) = BugParseRows(bytes);
                fileName = fn; mode = "export";
            }
            if (rows.Count == 0) throw new InvalidOperationException("接口返回 0 行");
            var import = BugImportRowsDirect(fileName, rows, operatorLabel);
            summary = $"完成（{mode}）：共 {rows.Count} 行（新增 {BugGetInt(import, "inserted")}、更新 {BugGetInt(import, "updated")}、失败 {BugGetInt(import, "failed")}）";
            BugLog("daemon import -> " + summary);
            using var cn = Store.Open();
            AuditStore.Exec(cn, "update bug_config set last_run_at=@at, last_state='done', last_result=@rs where id='pull'",
                ("@at", Now()), ("@rs", Clip(summary, 480)));
        }
        catch (BugTokenExpiredException tex)
        {
            BugLog("daemon: TOKEN EXPIRED — " + tex.Message);
            try
            {
                using var cn = Store.Open();
                AuditStore.Exec(cn, "update bug_config set last_run_at=@at, last_state='token_expired', last_result=@rs where id='pull'",
                    ("@at", Now()), ("@rs", Clip("Token 已失效：" + tex.Message + "（重新粘贴 curl/token，或填自动登录账号口令）", 480)));
            }
            catch { }
        }
        catch (Exception ex)
        {
            BugLog("daemon pull FAILED: " + ex.Message.Split('\n')[0]);
            try
            {
                using var cn = Store.Open();
                AuditStore.Exec(cn, "update bug_config set last_run_at=@at, last_state='error', last_result=@rs where id='pull'",
                    ("@at", Now()), ("@rs", Clip("拉取失败：" + ex.Message, 480)));
            }
            catch { }
        }
    }

    /// <summary>拉取日志尾部（界面直接看/复制，内网用户不用去找文件）。</summary>
    public object BugPullLog(Session s, int maxKb)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        string path = Path.Combine(Store.PluginDir, "bug-pull.log");
        if (!File.Exists(path)) return new { path, exists = false, text = "", bytes = 0 };
        long size = new FileInfo(path).Length;
        int take = Math.Clamp(maxKb <= 0 ? 64 : maxKb, 4, 1024) * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long start = Math.Max(0, size - take);
        fs.Seek(start, SeekOrigin.Begin);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string text = sr.ReadToEnd();
        if (start > 0)
        {
            int nl = text.IndexOf('\n');
            if (nl > 0) text = text.Substring(nl + 1);
        }
        return new { path, exists = true, text, bytes = size };
    }

    static int BugGetInt(object o, string name)
    {
        var p = o.GetType().GetProperty(name);
        return p == null ? 0 : Convert.ToInt32(p.GetValue(o) ?? 0);
    }

    public object BugPullStatus(Session s, string jobId)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        if (!BugPullJobs.TryGetValue(jobId ?? "", out var job))
            return new { state = "lost", message = "任务不存在（后端可能已重启），请重新拉取", error = "", result = (object?)null, elapsedSec = 0 };
        return new
        {
            state = job.State, message = job.Message, error = job.Error, result = job.Result,
            elapsedSec = (int)(DateTime.Now - job.StartAt).TotalSeconds,
        };
    }

    /// <summary>内网拉取的入库路径（不按场景裁剪，整批 upsert）。</summary>
    object BugImportRowsDirect(string fileName, List<BugRow> rows, string user)
    {
        using var cn = Store.Open();
        bool isMySql = Store.IsMySql;
        string now = Now();
        string batchId = AuditStore.NewId("qb");
        AuditStore.Exec(cn,
            "insert into bug_import_batch (id, file_name, total, inserted, updated, failed, skipped, status, create_by, created_at, remark) values (@id,@f,@t,0,0,0,0,'running',@by,@at,'内网拉取')",
            ("@id", batchId), ("@f", Clip(fileName, 300)), ("@t", rows.Count), ("@by", user), ("@at", now));

        var projCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scenCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<(BugRow, string, string)>();
        var errors = new List<string>();
        int failed = 0;
        foreach (var r in rows)
        {
            try
            {
                string pid = BugEnsureProject(cn, projCache, r.ProjectName, now);
                string sid = BugEnsureScenario(cn, scenCache, pid, r.TestScenario, now);
                prepared.Add((r, pid, sid));
            }
            catch (Exception ex)
            {
                failed++;
                if (errors.Count < 50) errors.Add(r.BugNo + "：" + ex.Message.Split('\n')[0]);
            }
        }

        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in prepared.Select(x => x.Item1.BugNo).Distinct().Chunk(400).ToList())
        {
            var ps = chunk.Select((v, i) => ("@b" + i, (object?)v)).ToArray();
            var sql = "select bug_no from bug_defect where bug_no in (" + string.Join(",", chunk.Select((_, i) => "@b" + i)) + ")";
            foreach (var row in AuditStore.Query(cn, sql, ps)) existing.Add(AuditStore.S(row, "bug_no"));
        }
        int inserted = prepared.Count(x => !existing.Contains(x.Item1.BugNo));
        int updated = prepared.Count - inserted;
        try
        {
            BugUpsertRows(cn, isMySql, prepared.Select(x => (x.Item1, x.Item2, x.Item3)).ToList(), batchId, now, errors);
        }
        catch (Exception ex)
        {
            // 批量写挂时不能只留一条 exception：记清楚多少行没写进去 + 原因，界面才能说人话
            failed += prepared.Count;
            inserted = 0;
            updated = 0;
            if (errors.Count < 50) errors.Add("批量写入失败：" + ex.Message.Split('\n')[0] + "（" + prepared.Count + " 行未入库）");
        }

        // 本次新增/更新的记录 id（导入后按 bug_no 回查，供界面“点数字看清单”）
        var changedNos = prepared.Select(x => x.Item1.BugNo).Distinct().ToList();
        var idByNo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in changedNos.Chunk(400))
        {
            var ps = chunk.Select((v, i) => ("@b" + i, (object?)v)).ToArray();
            var sql = "select id, bug_no from bug_defect where bug_no in (" + string.Join(",", chunk.Select((_, i) => "@b" + i)) + ")";
            foreach (var row in AuditStore.Query(cn, sql, ps))
                idByNo[AuditStore.S(row, "bug_no")] = AuditStore.S(row, "id");
        }
        var insertedIds = prepared.Where(x => !existing.Contains(x.Item1.BugNo))
            .Select(x => idByNo.TryGetValue(x.Item1.BugNo, out var v) ? v : "").Where(v => v.Length > 0).Distinct().ToList();
        var updatedIds = prepared.Where(x => existing.Contains(x.Item1.BugNo))
            .Select(x => idByNo.TryGetValue(x.Item1.BugNo, out var v) ? v : "").Where(v => v.Length > 0).Distinct().ToList();

        AuditStore.Exec(cn, "update bug_import_batch set inserted=@i, updated=@u, failed=@f, status='done', inserted_ids=@ids where id=@id",
            ("@i", inserted), ("@u", updated), ("@f", failed), ("@ids", BugIdsJson(insertedIds)), ("@id", batchId));
        RebuildBugDim(cn);
        Audit(cn, user, "bugPullRun", Clip(fileName, 200), $"内网拉取导入 {rows.Count} 行：新增 {inserted}、更新 {updated}、失败 {failed}");
        return new { batchId, total = rows.Count, inserted, updated, failed, skipped = 0, errors, insertedIds, updatedIds };
    }

    static (List<string> Headers, List<BugRow> Rows) BugParseRows(byte[] bytes) => BugReadRowsBytes(bytes);

    /// <summary>带 Bearer + Admin-Token 头的 GET（文本）。内网证书自签，统一放宽校验。</summary>
    static HttpClient BugHttpClient(int seconds = 120)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
            AllowAutoRedirect = true,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(seconds) };
    }

    static string BugHttpGetText(HttpClient http, string url, string token, string accept)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        req.Headers.TryAddWithoutValidation("Cookie", "Admin-Token=" + token);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        using var res = http.Send(req);
        var text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        BugCaptureNewToken(res);            // 有些网关会在响应里刷新 Admin-Token
        if (!res.IsSuccessStatusCode)
        {
            int st = (int)res.StatusCode;
            if (st == 401 || st == 403)
                throw new BugTokenExpiredException($"HTTP {st}：平台拒绝认证（token 已失效或已过期）");
            throw new InvalidOperationException($"HTTP {st}：{Clip(text, 200)}");
        }
        return text;
    }

    static string BugJsonStr(JsonElement el, params string[] names)
    {
        // 取**第一个非空**的候选字段：现场报文里常有一个字段存在但值为空（如 bBelongSysName:""），
        // 老实现“属性存在就返回”会把后面的兜底候选（bSysName/发现系统）全部屏蔽掉，
        // 结果就是“所属系统”整列为空 → 维度表没值 → 界面显示“暂无可选项”。
        foreach (var name in names)
        {
            foreach (var p in el.EnumerateObject())
            {
                if (!string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                string v = p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString() ?? "",
                    JsonValueKind.Number => p.Value.ToString(),
                    JsonValueKind.True => "1",
                    JsonValueKind.False => "0",
                    JsonValueKind.Null or JsonValueKind.Undefined => "",
                    _ => p.Value.ToString(),
                };
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
        }
        return "";
    }

    static int BugJsonInt(JsonElement el, string name)
    {
        foreach (var p in el.EnumerateObject())
        {
            if (!string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var v)) return v;
            if (p.Value.ValueKind == JsonValueKind.String && int.TryParse(p.Value.GetString(), out var s)) return s;
        }
        return -1;
    }

    /// <summary>时间统一成 yyyy-MM-dd HH:mm:ss（接口可能回 ISO 带 T / 带毫秒）。</summary>
    static string BugTime(string s)
    {
        s = (s ?? "").Trim().Replace('T', ' ');
        if (s.Length > 19) s = s.Substring(0, 19);
        return s;
    }

    /// <summary>
    /// 列表接口的一行 → 入库行。字段名按现场实测（bNo/bTitle/bPName/bSysName/bType/bPriority/
    /// bStatus/bCreator/bPrincipal/bPublishTime/bDesc）取，每个目标列给多个候选名，
    /// 平台改了字段名也不会整批失败（只是那一列为空）。
    /// </summary>
    static BugRow BugMapListRow(JsonElement el) => new BugRow
    {
        BugNo = BugJsonStr(el, "bNo", "bCode", "bugNo", "bBugNo", "bNumber").Trim(),
        SrcId = BugJsonStr(el, "bugId", "bId", "id").Trim(),
        // 现场实测字段：bugId,bNo,bBelongTest,bBelongTestNo,bPNo,bPName,bInterationId,bInterationName,
        //              bSysNo,bFindSystem,bFindSysName,…（bStatus/bPriority 是编码，如 10701 / 10601）
        TestType = BugJsonStr(el, "bBelongTest", "bBelongTestName", "bTestType", "testType").Trim(),
        ProjectName = BugJsonStr(el, "bPName", "bPNo", "projectName").Trim(),
        FoundSystem = BugJsonStr(el, "bFindSysName", "bFindSystem", "bSysName", "foundSystem", "bFoundSysName").Trim(),
        // 所属系统：平台的 bBelongSysName/bBelongSystem → bSysName → （没有就退回）发现系统
        BelongSystem = BugJsonStr(el, "bBelongSysName", "bBelongSystem", "bBelongSys", "bSysName", "belongSystem",
                                  "bFindSysName", "bFindSystem", "bFoundSysName").Trim(),
        Description = BugJsonStr(el, "bDesc", "description", "bDescription"),
        Submitter = BugJsonStr(el, "bCreator", "bSubmitter", "creator").Trim(),
        Severity = BugJsonStr(el, "bPriorityName", "bSeverityName", "bPriority", "bSeverity", "priority").Trim(),
        CreatedAtSrc = BugTime(BugJsonStr(el, "bPublishTime", "bCreateTime", "createTime", "publishTime")),
        UpdatedAtSrc = BugTime(BugJsonStr(el, "bUpdateTime", "updateTime", "bModifyTime")),
        Status = BugJsonStr(el, "bStatusName", "bStatusText", "bStatus", "status").Trim(),
        Handler = BugJsonStr(el, "bPrincipal", "bHandler", "principal").Trim(),
        Title = BugJsonStr(el, "bTitle", "bName", "title"),
        TestScenario = BugJsonStr(el, "bTestScenceName", "bTestSceneName", "bSceneName", "bTestScene", "bScenario", "bCaseName", "bInterationName", "bModule").Trim(),
        BugType = BugJsonStr(el, "bTypeName", "bType", "bugType").Trim(),
        CloseNote = BugJsonStr(el, "bCloseNote", "bCloseDesc", "closeNote"),
        Solution = BugJsonStr(el, "bSolution", "bSolveDesc", "solution"),
    };

    /// <summary>
    /// 走列表接口逐页拉（现场实测可用的那条路）：/prod-api/defect/bug/list?pageNum&amp;pageSize&amp;bPName
    /// 返回 {code:200,total,rows:[…]}。翻页到凑满 total 或返回空页为止。
    /// </summary>
    /// <summary>往 sidecar.log 追加一行（拉取链路的原始应答必须留痕，否则只能靠猜）。</summary>
    void BugLog(string msg)
    {
        try
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [bugpull] " + msg + "\n";
            File.AppendAllText(Path.Combine(Store.PluginDir, "sidecar.log"), line);
            // 单独一份拉取日志：内网用户要整份发给开发时，不用在 sidecar.log 里翻
            string p = Path.Combine(Store.PluginDir, "bug-pull.log");
            try
            {
                var fi = new FileInfo(p);
                if (fi.Exists && fi.Length > 8L * 1024 * 1024)
                {
                    string bak = p + ".1";
                    if (File.Exists(bak)) File.Delete(bak);
                    File.Move(p, bak);
                }
            }
            catch { }
            File.AppendAllText(p, line);
        }
        catch { }
    }

    /// <summary>
    /// 从应答里找“行数组”和“总数”。现场接口包裹层次不止一种：
    /// {code,total,rows}（实测）/ {code,data:{total,rows}} / {code,data:[…]} / {rows,total} / {records}。
    /// </summary>
    static bool BugJsonFindRows(JsonElement root, out JsonElement arr, out int total)
    {
        arr = default; total = -1;
        string[] arrKeys = { "rows", "records", "list", "items", "data" };
        foreach (var p in root.EnumerateObject())
        {
            if (string.Equals(p.Name, "total", StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var t)) total = t;
                else if (p.Value.ValueKind == JsonValueKind.String && int.TryParse(p.Value.GetString(), out var t2)) total = t2;
            }
            if (p.Value.ValueKind == JsonValueKind.Array &&
                arrKeys.Any(k => string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase)))
            {
                if (!arr.Equals(default(JsonElement))) continue;
                arr = p.Value;
            }
        }
        if (arr.Equals(default(JsonElement)))
        {
            // 再看一层：data 是个对象，里面还有 rows/records/list
            foreach (var p in root.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var q in p.Value.EnumerateObject())
                {
                    if (string.Equals(q.Name, "total", StringComparison.OrdinalIgnoreCase) && total < 0)
                    {
                        if (q.Value.ValueKind == JsonValueKind.Number && q.Value.TryGetInt32(out var t3)) total = t3;
                        else if (q.Value.ValueKind == JsonValueKind.String && int.TryParse(q.Value.GetString(), out var t4)) total = t4;
                    }
                    if (q.Value.ValueKind == JsonValueKind.Array &&
                        arrKeys.Any(k => string.Equals(q.Name, k, StringComparison.OrdinalIgnoreCase)))
                    {
                        arr = q.Value; break;
                    }
                }
                if (!arr.Equals(default(JsonElement))) break;
            }
        }
        return !arr.Equals(default(JsonElement));
    }

    /// <summary>
    /// 走列表接口逐页拉（现场实测可用的那条路）：/prod-api/defect/bug/list?pageNum&amp;pageSize&amp;bPName
    /// 返回 {code:200,total,rows:[…]}。翻页到凑满 total 或返回空页为止。
    /// </summary>
    static List<BugRow> BugFetchListJson(BugPullCfg cfg, Action<string> progress, Action<string> log = null)
    {
        string baseUrl = cfg.BaseUrl.Trim().TrimEnd('/');
        string token = cfg.BearerToken.Trim();
        const int size = 200;                    // 实测每页 200 稳定；再大会被服务端截断
        var rows = new List<BugRow>();
        int total = -1;
        using var http = BugHttpClient(120);
        for (int page = Math.Max(1, cfg.PageNum), guard = 0; guard < 1000; guard++, page++)
        {
            string url = baseUrl + "/prod-api/defect/bug/list?pageNum=" + page + "&pageSize=" + size;
            if (!string.IsNullOrWhiteSpace(cfg.BpName)) url += "&bPName=" + Uri.EscapeDataString(cfg.BpName.Trim());
            progress($"拉取列表第 {page} 页（已 {rows.Count}{(total > 0 ? " / " + total : "")} 行）…");
            string text = BugHttpGetText(http, url, token, "application/json, text/plain, */*");
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("列表接口返回不是 JSON 对象：" + Clip(text, 300));
            // 现场实际应答是 {"total":197,"rows":[…]} —— 根本没有 code/msg 字段。
            // BugJsonInt 查不到时回 -1，这里把「没有 code」当成成功，只有“有 code 且不是 200”才算失败。
            int code = BugJsonInt(root, "code");
            bool hasArr = BugJsonFindRows(root, out var arr, out var totalFromBody);
            if (total < 0 && totalFromBody > 0) total = totalFromBody;
            log?.Invoke($"GET {url} -> code={code} total={total} 数组={hasArr} len={text.Length} raw={Clip(text, 700)}");
            if (code >= 0 && code != 200)
            {
                string msg = BugJsonStr(root, "msg");
                if (BugIsAuthError(code, msg))
                    throw new BugTokenExpiredException("列表接口 code=" + code + "：" + (msg.Length > 0 ? msg : Clip(text, 200)));
                throw new InvalidOperationException("列表接口返回失败（code=" + code + "）：" + (msg.Length > 0 ? msg : Clip(text, 300)));
            }
            if (!hasArr)
                throw new InvalidOperationException("列表接口没有行数组（rows/records/list/data）：" + Clip(text, 300));
            int got = 0, rawCount = 0;
            foreach (var el in arr.EnumerateArray())
            {
                rawCount++;
                var row = BugMapListRow(el);
                if (row.BugNo.Length == 0) continue;      // 没有缺陷编号的行（表头/小计）跳过
                rows.Add(row);
                got++;
            }
            if (rawCount > 0 && got == 0)
                throw new InvalidOperationException("列表接口返回了 " + rawCount + " 条数据，但一条都没解析出缺陷编号 —— 字段名对不上，原始应答：" + Clip(text, 300));
            if (got == 0) break;                                    // 空页：到底了
            if (total >= 0 && rows.Count >= total) break;            // 凑满
            if (got < size) break;                                   // 最后一页
            System.Threading.Thread.Sleep(150);                      // 别把内网打急
        }
        return rows;
    }

    /// <summary>
    /// 只打第一页、把**原始应答**回给界面：拉不到数据时用它定位（URL/HTTP/业务 code/total/前几条字段）。
    /// 不写库、不改配置。
    /// </summary>
    public object BugPullProbe(Session s)
    {
        RequireAdmin(s);          // 内网拉取 / 编码字典：只有管理员
        using var cn = Store.Open();
        var cfg = BugLoadPullCfg(cn);
        if (cfg.BearerToken.Length == 0) throw new InvalidOperationException("还没配置 Bearer Token —— 先粘 curl 解析或手工填入保存");
        string baseUrl = cfg.BaseUrl.Trim().TrimEnd('/');
        const int size = 200;
        string url = baseUrl + "/prod-api/defect/bug/list?pageNum=" + Math.Max(1, cfg.PageNum) + "&pageSize=" + size;
        if (!string.IsNullOrWhiteSpace(cfg.BpName)) url += "&bPName=" + Uri.EscapeDataString(cfg.BpName.Trim());
        using var http = BugHttpClient(60);
        string text = "";
        try { text = BugHttpGetText(http, url, cfg.BearerToken.Trim(), "application/json, text/plain, */*"); }
        catch (Exception ex)
        {
            BugLog("probe FAILED " + url + " : " + ex.Message.Split('\n')[0]);
            return new { ok = false, url, http = "失败", code = -1, msg = ex.Message, total = -1, rows = 0, sample = (object?)null, rawHead = "", hint = "请求没打通：检查地址/端口/网络（这条机器能不能访问内网）" };
        }
        BugLog("probe " + url + " -> len=" + text.Length + " raw=" + Clip(text, 700));
        int code = -1, total = -1, rawCount = 0;
        object? sample = null;
        string msg2 = "";
        bool hasArr = false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                code = BugJsonInt(root, "code");
                msg2 = BugJsonStr(root, "msg");
                hasArr = BugJsonFindRows(root, out var arr, out var t);
                total = t;
                if (hasArr)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (rawCount == 0)
                        {
                            var mapped = BugMapListRow(el);
                            var props = el.ValueKind == JsonValueKind.Object
                                ? string.Join(",", el.EnumerateObject().Select(x => x.Name))
                                : "(不是对象)";
                            sample = new
                            {
                                bugNo = mapped.BugNo, projectName = mapped.ProjectName, status = mapped.Status,
                                severity = mapped.Severity, handler = mapped.Handler, title = mapped.Title,
                                createdAtSrc = mapped.CreatedAtSrc, fields = props,
                            };
                        }
                        rawCount++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new { ok = false, url, http = "200", code = -1, msg = "应答不是合法 JSON：" + ex.Message, total = -1, rows = 0, sample = (object?)null, rawHead = Clip(text, 800), hint = "多半是 Token 过期后被重定向到登录页（返回 HTML）" };
        }
        // 空页时再打一次“不带 bPName”的请求：区分“筛选写错”还是“本来就没数据”
        object? noFilter = null;
        if (rawCount == 0 && !string.IsNullOrWhiteSpace(cfg.BpName))
        {
            try
            {
                string url2 = baseUrl + "/prod-api/defect/bug/list?pageNum=1&pageSize=" + size;
                string text2 = BugHttpGetText(http, url2, cfg.BearerToken.Trim(), "application/json, text/plain, */*");
                using var d2 = JsonDocument.Parse(text2);
                int c2 = BugJsonInt(d2.RootElement, "code");
                bool has2 = BugJsonFindRows(d2.RootElement, out var arr2, out var t2);
                int n2 = 0;
                if (has2) foreach (var _e in arr2.EnumerateArray()) n2++;
                noFilter = new { url = url2, code = c2, total = t2, rows = n2 };
                BugLog("probe(no filter) " + url2 + " -> code=" + c2 + " total=" + t2 + " rows=" + n2);
            }
            catch (Exception ex) { noFilter = new { error = ex.Message.Split('\n')[0] }; }
        }
        string hint = !hasArr ? "应答里没有行数组，把 rawHead 发我"
            : (code >= 0 && code != 200 ? "业务 code 不是 200：" + msg2
            : (rawCount == 0
                ? (string.IsNullOrWhiteSpace(cfg.BpName)
                    ? "接口返回 200 但这一页是空的：检查 Token 所属项目/权限"
                    : "接口返回 200 但这一页是空的 —— 多半是 bPName 写错（要和项目名/编号片段一致），看下面「不带筛选」那次的结果")
                : ""));
        return new
        {
            ok = (code < 0 || code == 200) && rawCount > 0, url, http = "200",
            code, codePresent = code >= 0, msg = msg2, total, rows = rawCount, sample,
            rawHead = Clip(text, 800), hint, noFilter,
            cfg = new { baseUrl, bpName = cfg.BpName, pageNum = cfg.PageNum, pageSize = cfg.PageSize, tokenPreview = BugMaskToken(cfg.BearerToken), tokenLen = cfg.BearerToken.Length },
        };
    }

    /// <summary>导出 → 下载，返回 (文件名, xlsx 字节)。列表接口不可用时才走这条路。</summary>
    static (string FileName, byte[] Bytes) BugFetchExport(BugPullCfg cfg, Action<string> progress)
    {
        string baseUrl = cfg.BaseUrl.Trim().TrimEnd('/');
        string token = cfg.BearerToken.Trim();
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (a, b, c, d) => true,
            AllowAutoRedirect = true,
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(300) };
        string exportUrl = baseUrl + "/prod-api/defect/bug/export?pageNum=" + cfg.PageNum + "&pageSize=" + cfg.PageSize;
        if (!string.IsNullOrWhiteSpace(cfg.BpName)) exportUrl += "&bPName=" + Uri.EscapeDataString(cfg.BpName.Trim());

        string Send(string url, string accept)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            req.Headers.TryAddWithoutValidation("Cookie", "Admin-Token=" + token);
            req.Headers.TryAddWithoutValidation("Accept", accept);
            using var res = http.Send(req);
            var bytes = res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)res.StatusCode}：{Clip(Encoding.UTF8.GetString(bytes), 200)}");
            if (accept.StartsWith("application/json")) return Encoding.UTF8.GetString(bytes);
            return Convert.ToBase64String(bytes);
        }

        progress("请求导出接口…");
        string json = Send(exportUrl, "application/json, text/plain, */*");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int code = root.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.Number ? cEl.GetInt32() : 0;
        string msg = root.TryGetProperty("msg", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
        if (code != 200) throw new InvalidOperationException("导出接口返回失败：" + (msg.Length > 0 ? msg : Clip(json, 200)));
        string fileName = msg.Length > 0 ? msg : "缺陷数据.xlsx";

        progress("下载 Excel（" + fileName + "）…");
        string dlUrl = baseUrl + "/prod-api/common/download?fileName=" + Uri.EscapeDataString(fileName) + "&delete=true";
        string b64 = Send(dlUrl, "*/*");
        var bytes2 = Convert.FromBase64String(b64);
        if (bytes2.Length < 64) throw new InvalidOperationException("下载内容过短，可能不是 xlsx（Token 是否过期？）");
        return (fileName, bytes2);
    }
}
