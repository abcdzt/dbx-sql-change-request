using System.Text;

namespace SqlChangeRequest;

/// <summary>
/// 「批量执行分析」：把多张单子的 SQL 合到一起，按 DDL→DML、同表先建后改的顺序排好，
/// 再整体做语法检查 + 预执行，用来判断“这一批能不能一起执行、会不会互相打架”。
/// </summary>
public sealed partial class Service
{
    sealed class BatchStmt
    {
        public int Seq; public string ReqId = "", ReqNo = "", Title = ""; public string Type = "", Kind = "", Target = "", Sql = "";
        public int Order;                       // 原始单内序号
        public bool IsDdl => Kind == "ddl";
    }

    public object BatchAnalyze(Session s, List<string>? ids, string envId, bool dryRun = true, bool allowApproved = false)
    {
        var idList = (ids ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (idList.Count == 0) throw new InvalidOperationException("请先勾选要分析的单子");
        using var cn = Store.Open();
        var env = LoadEnv(cn, envId);
        var rows = new List<Dictionary<string, object?>>();
        foreach (var id in idList)
        {
            var r = LoadRequest(cn, id);
            if (AuditStore.S(r, "env_id") != env.Id) continue;      // 只取这个环境的单
            rows.Add(r);
        }
        if (rows.Count == 0) throw new InvalidOperationException("所选单子里没有属于该环境的");
        // 已审批/已执行/已终止的单子不允许再进批量执行分析，避免重复执行
        // 待我审批：只允许 pending/failed；待执行页（allowApproved）额外允许已批准的 approved，用于批量执行
        var allowedSt = allowApproved ? new[] { "pending", "failed", "approved" } : new[] { "pending", "failed" };
        var blocked = rows.Where(r => !allowedSt.Contains(AuditStore.S(r, "status")))
            .Select(r => $"{AuditStore.S(r, "req_no")}（{AuditStore.S(r, "status")}）").ToList();
        if (blocked.Count > 0)
            throw new InvalidOperationException("以下单子已审批或已执行，不能再做批量执行分析（避免重复执行）：" + string.Join("、", blocked));

        // ① 拆语句 + 标来源
        var stmts = new List<BatchStmt>();
        foreach (var r in rows)
        {
            string reqNo = AuditStore.S(r, "req_no"), title = AuditStore.S(r, "title");
            int order = 0;
            foreach (var st in SqlScript.Split(AuditStore.S(r, "sql_text")))
            {
                stmts.Add(new BatchStmt
                {
                    ReqId = AuditStore.S(r, "id"), ReqNo = reqNo, Title = title, Type = st.Type, Kind = st.Kind,
                    Target = st.Target ?? "", Sql = st.Text, Order = ++order,
                });
            }
        }

        // ② 排序：按「单据提交时间 → 单内语句顺序」从前到后（批量审批、批量执行都按这个顺序推进）
        //    以前是"DDL 先、DML 后"全局重排；跨单重排会把先提交的建表排到后提交的改表之后，现场出过顺序错乱。
        var orderRows = rows.Select(r => new
        {
            Id = AuditStore.S(r, "id"),
            At = AuditStore.S(r, "created_at"),
            No = AuditStore.S(r, "req_no"),
        }).OrderBy(x => x.At, StringComparer.Ordinal).ThenBy(x => x.No, StringComparer.Ordinal).ToList();
        var orderIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < orderRows.Count; i++) orderIdx[orderRows[i].Id] = i;
        var ordered = stmts
            .OrderBy(x => orderIdx.TryGetValue(x.ReqId, out var oi) ? oi : 999)
            .ThenBy(x => x.Order)
            .ToList();

        for (int i = 0; i < ordered.Count; i++) ordered[i].Seq = i + 1;
        string script = string.Join("\n", ordered.Select(x => x.Sql.TrimEnd(';') + ";"));

        // ③ 语法检查（离线）
        var analysis = SqlScript.Analyze(script);
        var issues = analysis.Issues.ToList();

        // ④ 同一张表被多张单改动 → 提示人工确认顺序
        var warnings = new List<string>();
        foreach (var g in ordered.Where(x => x.Target.Length > 0).GroupBy(x => x.Target, StringComparer.OrdinalIgnoreCase))
        {
            var reqs = g.Select(x => x.ReqNo).Distinct().ToList();
            if (reqs.Count > 1) warnings.Add($"表 {g.Key} 被 {reqs.Count} 张单修改：{string.Join("、", reqs)}（已按 DDL→DML 排序，执行前确认业务顺序）");
        }
        var dupCreate = ordered.Where(x => x.Type.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.Target, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
        foreach (var g in dupCreate) warnings.Add($"表 {g.Key} 在 {g.Count()} 张单里都建表：后建的会失败或覆盖，请确认是否重复提单");

        // 时间顺序下的潜在顺序问题：更早的单里是 DML、更晚的单里才是同一张表的 DDL
        foreach (var g in ordered.Where(x => x.Target.Length > 0).GroupBy(x => x.Target, StringComparer.OrdinalIgnoreCase))
        {
            var firstDml = g.FirstOrDefault(x => !x.IsDdl);
            var firstDdl = g.FirstOrDefault(x => x.IsDdl);
            if (firstDml != null && firstDdl != null && firstDml.Seq < firstDdl.Seq)
                warnings.Add($"表 {g.Key}：按提交时间会先执行 DML（{firstDml.ReqNo}），DDL 在更晚的 {firstDdl.ReqNo} 里；" +
                             "若这条 DML 依赖新结构/新字段，请调整两张单的提交顺序或合并处理");
        }

        // ⑤ 预执行：整段脚本按环境的所有目标库跑一遍（DDL 只 PREPARE，DML 真跑后回滚）
        object? dry = null; int errorCount = issues.Count(i => i.Level == "error");
        bool dryClean = false; int dryDbs = 0;
        if (dryRun && errorCount == 0)
        {
            var wanted = rows.SelectMany(r => ParseList(AuditStore.S(r, "db_names")))
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var targets = ResolveDbs(cn, env, wanted.Count > 0 ? wanted : null);
            if (targets.Count > 0)
            {
                var dryRows = DryRunDbs(cn, s, env, targets, analysis.Statements, 0);
                dry = dryRows;
                                var dr = dryRows.OfType<DryRowOut>().ToList();
                                dryDbs = dr.Count;
                                dryClean = dr.Count > 0 && dr.All(x => string.IsNullOrEmpty(x.error)
                                            && x.statements.All(st => st.Status != "error"));
                foreach (var row in dryRows.OfType<DryRowOut>())
                    foreach (var d in row.statements.Where(x => x.Status == "error"))
                    {
                        issues.Add(new SqlIssue(d.Seq, "error", $"预执行：{row.db} 第 {d.Seq} 条跑不通 —— {d.Error}"));
                        errorCount++;
                    }
            }
        }

        // 整批分析全通过 → 给每张单补「脚本检核」留痕：审批前置门槛要求对当前脚本做过
        // ①检查语法 ②SQL 检核（语法 + 预执行），批量分析的结论等价，但必须留下可审计的记录。
        if (dryClean && errorCount == 0)
        {
            string chk = $"批量执行分析：检查语法 0 个语法错误；SQL 检核（语法 + 预执行）预执行发现错误 0 条"
                       + $"（整批 {rows.Count} 张、{dryDbs} 个库，环境 {env.Code}）";
            foreach (var r in rows)
            {
                try { AddAction(cn, AuditStore.S(r, "id"), "check", s, "", chk); }
                catch (Exception ex) { Console.Error.WriteLine("[batchAnalyze] check log: " + ex.Message); }
            }
        }

        return new
        {
            envCode = env.Code, envName = env.Name,
            orders = rows.Select(r => new
            {
                id = AuditStore.S(r, "id"), reqNo = AuditStore.S(r, "req_no"), title = AuditStore.S(r, "title"),
                status = AuditStore.S(r, "status"), createdAt = AuditStore.S(r, "created_at"),
                seq = orderIdx.TryGetValue(AuditStore.S(r, "id"), out var oi2) ? oi2 + 1 : 0,
                stmts = ordered.Count(x => x.ReqId == AuditStore.S(r, "id")),
            }).OrderBy(x => x.seq).ToList(),
            statements = ordered.Select(x => new
            {
                seq = x.Seq, reqNo = x.ReqNo, title = x.Title, type = x.Type, kind = x.Kind, target = x.Target,
                sql = x.Sql, ddl = x.IsDdl,
            }).ToList(),
            script,
            ddlCount = ordered.Count(x => x.IsDdl),
            dmlCount = ordered.Count(x => !x.IsDdl),
            tableCount = ordered.Where(x => x.Target.Length > 0).Select(x => x.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            errorCount, warnings,
            checksRecorded = dryClean && errorCount == 0,
            issues = issues.Select(i => new { seq = i.Seq, level = i.Level, message = i.Message }).ToList(),
            dryRun = dry,
        };
    }

    /// <summary>
    /// 批量审批：只对「本次批量分析通过」的单子逐张记票。
    /// 不自动执行 SQL —— 执行仍需在各单详情页（或后续的批量执行）确认后发起。
    /// </summary>
    public object BatchApprove(Session s, List<string>? ids, string envId, string comment)
    {
        if (!HasRole(s, Roles.Approver) && !HasRole(s, Roles.Admin))
            throw new InvalidOperationException("当前账号没有「审批人」角色");
        var idList = (ids ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (idList.Count == 0) throw new InvalidOperationException("请先勾选要审批的单子");
        using var cn = Store.Open();
        // 按「提交时间 → 单号」从前到后逐张审批，和批量执行的顺序保持一致
        var atOf = new Dictionary<string, string>();
        foreach (var i0 in idList)
        {
            try { atOf[i0] = AuditStore.S(LoadRequest(cn, i0), "created_at"); } catch { atOf[i0] = ""; }
        }
        idList = idList.OrderBy(x => atOf.TryGetValue(x, out var v0) ? v0 : "", StringComparer.Ordinal)
                       .ThenBy(x => x, StringComparer.Ordinal).ToList();
        var env = LoadEnv(cn, envId);
        var items = new List<object>();
        int okN = 0, failN = 0;
        foreach (var id in idList)
        {
            string reqNo = "";
            try
            {
                var r = LoadRequest(cn, id);
                reqNo = AuditStore.S(r, "req_no");
                if (AuditStore.S(r, "env_id") != env.Id)
                {
                    items.Add(new { id, reqNo, ok = false, status = "", message = $"不属于环境 {env.Code}，已跳过" });
                    failN++; continue;
                }
                if (AuditStore.S(r, "status") != "pending")
                {
                    items.Add(new { id, reqNo, ok = false, status = AuditStore.S(r, "status"), message = "当前状态不是待审批，已跳过" });
                    failN++; continue;
                }
                Approve(s, id, comment ?? "");
                var r2 = LoadRequest(cn, id);
                string st = AuditStore.S(r2, "status");
                items.Add(new { id, reqNo, ok = true, status = st, message = st == "approved" ? "已批准，可执行" : "已记票，等待其他审批人" });
                okN++;
            }
            catch (Exception ex)
            {
                items.Add(new { id, reqNo, ok = false, status = "", message = ex.Message });
                failN++;
            }
        }
        return new { ok = failN == 0, approved = okN, failed = failN, items, envCode = env.Code };
    }
}
