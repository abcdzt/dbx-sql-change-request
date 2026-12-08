using System.Data.Common;
using System.Text.Json;

namespace SqlChangeRequest;

public sealed class FlowSnapshot
{
    public int SchemaVersion { get; set; } = 1;
    public string FlowId { get; set; } = "";
    public string FlowNo { get; set; } = "";
    public string Name { get; set; } = "";
    public string ModuleCode { get; set; } = "";
    public string EnvId { get; set; } = "";
    public List<string> ApproverIds { get; set; } = new();
    public List<string> ExecutorIds { get; set; } = new();
    public string Rule { get; set; } = "";
    public int RequiredVotes { get; set; }
    public int ExecutorRequired { get; set; }
    public string Source { get; set; } = "";
    public string CapturedAt { get; set; } = "";
}

public sealed partial class Service
{
    static readonly JsonSerializerOptions SnapshotJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    static FlowSnapshot? ReadSnapshot(Dictionary<string, object?> r)
    {
        if (!r.TryGetValue("flow_snapshot", out var raw) || raw == null || raw == DBNull.Value) return null;
        try
        {
            using var doc = JsonDocument.Parse(Convert.ToString(raw)!);
            var root = doc.RootElement;
            foreach (var key in new[] { "schemaVersion", "flowId", "flowNo", "name", "moduleCode", "envId", "approverIds", "executorIds", "rule", "requiredVotes", "executorRequired", "source", "capturedAt" })
                if (!root.TryGetProperty(key, out _)) throw new FormatException("缺少 " + key);
            var f = JsonSerializer.Deserialize<FlowSnapshot>(root.GetRawText(), SnapshotJson)!;
            if (f.SchemaVersion != 1 || string.IsNullOrWhiteSpace(f.FlowId) || f.EnvId != AuditStore.S(r, "env_id")
                || f.ModuleCode != AuditStore.S(r, "module_code") || f.ApproverIds == null || f.ExecutorIds == null
                || f.ApproverIds.Count == 0 || f.ApproverIds.Any(string.IsNullOrWhiteSpace) || f.ExecutorIds.Any(string.IsNullOrWhiteSpace)
                || f.ApproverIds.Distinct().Count() != f.ApproverIds.Count || f.ExecutorIds.Distinct().Count() != f.ExecutorIds.Count
                || (f.Rule != "all" && f.Rule != "any") || f.RequiredVotes != VotesFor(f.Rule, f.ApproverIds.Count)
                || (f.ExecutorRequired != 0 && f.ExecutorRequired != 1)
                || !new[] { "envModule", "moduleDefault", "envDefault" }.Contains(f.Source) || !DateTime.TryParse(f.CapturedAt, out _))
                throw new FormatException("规则字段无效");
            return f;
        }
        catch (Exception ex) { throw new InvalidOperationException("审批规则快照损坏，已拒绝处理：" + ex.Message); }
    }

    static FlowDto SnapshotFlow(FlowSnapshot f) => new() { Id = f.FlowId, FlowNo = f.FlowNo, Name = f.Name,
        ApproverIds = f.ApproverIds, ApproverNames = f.ApproverIds, ExecutorIds = f.ExecutorIds,
        ExecutorNames = f.ExecutorIds, ExecutorId = f.ExecutorIds.FirstOrDefault() ?? "", Rule = f.Rule,
        RequiredVotes = f.RequiredVotes, Enabled = true };

    FlowDto? RequestFlow(DbConnection cn, Dictionary<string, object?> r, EnvDto? env)
    {
        var snapshot = ReadSnapshot(r);
        if (snapshot != null)
        {
            var frozen = SnapshotFlow(snapshot);
            var ids = snapshot.ApproverIds.Concat(snapshot.ExecutorIds).Distinct().ToList();
            var ps = new List<(string, object?)>();
            var names = AuditStore.Query(cn, "select id,username,display_name from scr_user where id in (" + InParams(ids, "@fu", ps) + ")", ps.ToArray())
                .ToDictionary(u => AuditStore.S(u, "id"), u => u);
            frozen.ApproverNames = frozen.ApproverIds.Select(id => LabelOfUser(id, names)).ToList();
            frozen.ExecutorNames = frozen.ExecutorIds.Select(id => LabelOfUser(id, names)).ToList();
            frozen.ExecutorName = frozen.ExecutorNames.FirstOrDefault() ?? "";
            return frozen;
        }
        var rows = FlowRows(cn);
        return FindFlow(rows, AuditStore.S(r, "flow_id")) ?? (env == null ? null : EffectiveFlow(cn, rows, env,
            AuditStore.S(r, "module_code"), ParseList(AuditStore.S(r, "db_names"))));
    }

    FlowSnapshot CaptureFlow(DbConnection cn, EnvDto env, string moduleCode, List<string> dbNames)
    {
        var dbs = EnvDbsByNames(cn, env, dbNames);
        if (dbs.Count != dbNames.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new InvalidOperationException("目标库不在当前环境配置中，不能冻结审批规则");
        var mods = dbs.Values.Select(d => d.ModuleCode).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
        var declared = SplitModules(moduleCode);
        if (declared.Count > 0 && !declared.OrderBy(x => x).SequenceEqual(mods.OrderBy(x => x)))
            throw new InvalidOperationException("所选模块与目标库不一致，请拆分申请");
        var flows = FlowRows(cn);
        var resolved = new List<(FlowDto Flow, string Source)>();
        foreach (var mod in mods)
        {
            var bound = AuditStore.Query(cn, "select distinct flow_id from scr_env_db where env_id=@e and module_code=@m and flow_id<>''",
                ("@e", env.Id), ("@m", mod)).Select(r => AuditStore.S(r, "flow_id")).Distinct().ToList();
            if (bound.Count > 1) throw new InvalidOperationException("模块库绑定多个流程，请修正配置：" + mod);
            string id = bound.FirstOrDefault() ?? "", source = "envModule";
            if (id.Length == 0)
            {
                id = Convert.ToString(AuditStore.Scalar(cn, "select default_flow_id from scr_module where code=@m", ("@m", mod))) ?? "";
                source = "moduleDefault";
            }
            if (id.Length == 0) { id = env.FlowId; source = "envDefault"; }
            var flow = FindFlow(flows, id);
            if (flow == null || !flow.Enabled || flow.ApproverIds.Count == 0 || flow.RequiredVotes <= 0)
                throw new InvalidOperationException("未配置有效审批流程，不能创建申请：" + env.Code + "/" + mod);
            resolved.Add((flow, source));
        }
        if (resolved.Count == 0) throw new InvalidOperationException("目标库缺少模块，不能冻结审批规则");
        if (resolved.Select(x => x.Flow.Id).Distinct().Count() != 1)
            throw new InvalidOperationException("跨模块审批流程不一致，请拆分申请");
        var first = resolved[0];
        return new FlowSnapshot { FlowId = first.Flow.Id, FlowNo = first.Flow.FlowNo, Name = first.Flow.Name,
            EnvId = env.Id, ModuleCode = moduleCode ?? "", ApproverIds = first.Flow.ApproverIds.Distinct().ToList(),
            ExecutorIds = first.Flow.ExecutorIds.Distinct().ToList(), Rule = first.Flow.Rule,
            RequiredVotes = VotesFor(first.Flow.Rule, first.Flow.ApproverIds.Distinct().Count()), ExecutorRequired = env.ExecutorRequired == 1 ? 1 : 0,
            Source = first.Source, CapturedAt = DateTime.Now.ToString("O") };
    }

    static void ClaimExecution(DbConnection cn, string id)
    {
        int claimed = AuditStore.ExecCount(cn, "update scr_request set status='running', updated_at=@ua where id=@id and status in ('approved','failed')", ("@ua", Now()), ("@id", id));
        if (claimed != 1) throw new InvalidOperationException("该申请正在被执行或状态已变更，请刷新后重试");
    }

    bool CanExecuteRule(Session s, Dictionary<string, object?> r, EnvDto? env, FlowDto? flow)
    {
        var snapshot = ReadSnapshot(r);
        bool executor = HasRole(s, Roles.Executor) || HasRole(s, Roles.Admin);
        int required = snapshot?.ExecutorRequired ?? env?.ExecutorRequired ?? 1;
        return (required == 1 ? executor : executor || AuditStore.S(r, "applicant") == s.User.Username)
            && (flow == null || flow.ExecutorIds.Count == 0 || flow.ExecutorIds.Contains(s.User.Id) || HasRole(s, Roles.Admin));
    }

    string TodoRuleFilter(DbConnection cn, Session s, string scope, List<(string, object?)> ps)
    {
        var ids = new List<string>();
        foreach (var r in AuditStore.Query(cn, "select * from scr_request where status in ('pending','approved') and flow_snapshot is not null"))
        {
            try
            {
                var f = ReadSnapshot(r)!;
                bool allowed = scope == "todo_approve"
                    ? (HasRole(s, Roles.Approver) || HasRole(s, Roles.Admin)) && (f.ApproverIds.Contains(s.User.Id) || HasRole(s, Roles.Admin))
                    : CanExecuteRule(s, r, null, SnapshotFlow(f));
                if (allowed) ids.Add(AuditStore.S(r, "id"));
            }
            catch (InvalidOperationException) { /* Invalid snapshots never become actionable todos. */ }
        }
        return " and (flow_snapshot is null" + (ids.Count == 0 ? "" : " or id in (" + InParams(ids, "@snap", ps) + ")") + ")";
    }

    bool LegacyUsesFlow(DbConnection cn, string id)
    {
        var flows = FlowRows(cn);
        foreach (var r in AuditStore.Query(cn, "select * from scr_request where flow_snapshot is null"))
        {
            if (AuditStore.S(r, "flow_id") == id) return true;
            EnvDto? env = null;
            try { env = LoadEnv(cn, AuditStore.S(r, "env_id")); } catch { }
            if (env != null && (FindFlow(flows, AuditStore.S(r, "flow_id")) ?? EffectiveFlow(cn, flows, env,
                AuditStore.S(r, "module_code"), ParseList(AuditStore.S(r, "db_names"))))?.Id == id) return true;
        }
        return false;
    }

    void RefreshLegacyFlowVotes(DbConnection cn, FlowDto? flow = null, string? envId = null)
    {
        // Only unsnapshotted, unfinished approval work follows the current flow.
        // Preserve SQL, existing votes/actions and status; a config save never approves or executes.
        foreach (var r in AuditStore.Query(cn, "select * from scr_request where flow_snapshot is null and status in ('draft','pending')"))
        {
            if (envId != null && AuditStore.S(r, "env_id") != envId) continue;
            EnvDto? env = null;
            try { env = LoadEnv(cn, AuditStore.S(r, "env_id")); } catch { }
            var resolved = RequestFlow(cn, r, env);
            // A removed binding does not silently waive approval; admin can repair/re-submit explicitly.
            if (resolved == null || (flow != null && resolved.Id != flow.Id)) continue;
            AuditStore.Exec(cn, "update scr_request set required_approvals=@n where id=@id and flow_snapshot is null and status in ('draft','pending')",
                ("@n", resolved.RequiredVotes), ("@id", AuditStore.S(r, "id")));
        }
    }
}
