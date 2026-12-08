namespace SqlChangeRequest.TraceTools;

/// <summary>一张参与分析的表：角色决定它怎么被用（接入日志 / 步骤日志 / 配置 / 落账…）。</summary>
public sealed class TablePlanEntry
{
    public string Key = "";
    public string Role = "";
    public string Db = "";
    public string Table = "";
    public string MatchColumn = "";
    public bool Enabled = true;
    public string Note = "";
}

public static class Roles
{
    public const string InLog = "in-log";
    public const string RunLog = "run-log";
    public const string InSub = "in-sub";
    public const string RunSub = "run-sub";
    public const string ServiceIn = "service-in";
    public const string InvokeDef = "invoke-def";
    public const string SwRoute = "sw-route";
    public const string BizLog = "biz-log";

    public static readonly string[] All = { InLog, RunLog, InSub, RunSub, ServiceIn, InvokeDef, SwRoute, BizLog };

    public static string Cn(string role) => role switch
    {
        InLog => "接入层交易日志",
        RunLog => "执行层步骤日志",
        InSub => "接入层报文子表",
        RunSub => "执行层报文子表",
        ServiceIn => "服务接入配置",
        InvokeDef => "服务调用配置",
        SwRoute => "切换过渡路由配置",
        BizLog => "业务层落账日志",
        _ => role,
    };

    /// <summary>该角色的匹配列是否只能按“单个值”查（配置表按服务码，逐步骤查）。</summary>
    public static bool PerStep(string role) => role is ServiceIn or InvokeDef or SwRoute;
}

/// <summary>
/// 交易 trace 的配置。搬进 sqlcr 后**不再**包含审核库/DBX 连接信息 —— 环境与目标由 sqlcr
/// 「环境管理」提供；这里只保留引擎自己要的参数（表名角色、源码根目录、报告目录、上限）。
/// 落盘位置：&lt;sqlcr 插件数据目录&gt;/trace-config.json（见 TraceConfig.cs）。
/// </summary>
public sealed class Settings
{
    /// <summary>兜底库清单（界面没传库时用；通常为空 —— 库范围由 sqlcr 环境决定）。</summary>
    public List<string> Databases = new();
    /// <summary>默认 false：库范围按环境/界面勾选执行；true 才忽略勾选做全库扫描。</summary>
    public bool ScanAllDatabases = false;
    public List<TablePlanEntry> Tables = new();
    /// <summary>本地源码根目录（代码/流程解析用；不配就只查数据，不做源码定位）。</summary>
    public List<string> SourceRoots = new()
    {
        @"D:\code\project",
        @"D:\600-code\jrbank",
        @"C:\Users\zhanght\aps-decompile",
    };
    public string ExportDir = "";

    public int MaxSteps = 500;
    public bool TraceCode = true;

    public static List<TablePlanEntry> DefaultTables() => new()
    {
        new TablePlanEntry { Key = "in-log", Role = Roles.InLog, Table = "tb_online_in_log", MatchColumn = "trans_track_no", Note = "交易级接入日志，按交易跟踪号定位" },
        new TablePlanEntry { Key = "run-log", Role = Roles.RunLog, Table = "tb_online_run_log", MatchColumn = "trans_track_no", Note = "步骤级运行日志，step_no 有序" },
        new TablePlanEntry { Key = "in-sub", Role = Roles.InSub, Table = "tb_online_in_log_sub", MatchColumn = "trans_track_no", Note = "接入层请求/响应报文，只有登记模式为 2/3 才有数据" },
        new TablePlanEntry { Key = "run-sub", Role = Roles.RunSub, Table = "tb_online_run_log_sub", MatchColumn = "trans_track_no", Note = "执行层请求/响应报文，同上" },
        new TablePlanEntry { Key = "service-in", Role = Roles.ServiceIn, Table = "tp_online_service_in", MatchColumn = "internal_service_code", Note = "服务登记：事务模式 / 登记模式 / 实现类 / 超时" },
        new TablePlanEntry { Key = "invoke-def", Role = Roles.InvokeDef, Table = "tp_service_invoke_definition", MatchColumn = "internal_service_code", Note = "服务调用与路由：目标系统号 / url" },
        new TablePlanEntry { Key = "sw-route", Role = Roles.SwRoute, Table = "kapp_sw_service_definition", MatchColumn = "internal_service_code", Note = "切换过渡路由（sw_route_type=1 表示直通老核心）" },
        new TablePlanEntry { Key = "biz-log", Role = Roles.BizLog, Table = "kapb_txn_log", MatchColumn = "glbl_rung_num", Note = "业务层交易日志，核对是否真正落账" },
    };
}

/// <summary>分析结果里的通用行：任意表的任意列都能装下（列名 → 值）。</summary>
public sealed class DbRow
{
    public string Db = "";
    public string Table = "";
    public Dictionary<string, object?> V = new();
}

public sealed class ColumnDef
{
    public string Name = "";
    public string Type = "";
    public string Comment = "";
    public string Value = "";
}

public sealed class TableDoc
{
    public string Db = "";
    public string Table = "";
    public string Role = "";
    public string Purpose = "";
    public int RowCount;
    public bool Counted;                  // 行数是否真的查到了（0 行 ≠ 没查）
    public bool HasValue;                 // 本交易在这张表里有没有取到值
    public List<ColumnDef> Columns = new();
}

public sealed class CodeHit
{
    public string Class = "";
    public string ForService = "";
    public string Kind = "";
    public string Path = "";
    public int Line;
    public string Note = "";
    public string Method = "";
    public int MethodLine;
    public string MethodNote = "";
}

public sealed class ServiceCfg
{
    public string Db = "";
    public string SystemId = "";
    public string ApplicationName = "";
    public string ExternalServiceCode = "";
    public string InternalServiceCode = "";
    public string ImplId = "";
    public string ServiceCategory = "";
    public string BusinessServiceType = "";
    public string TxnMode = "";
    public string RegisterComLogMode = "";
    public string Timeout = "";
    public string EnableFlag = "";
    public string FunctionDesc = "";
    public string TargetSystemId = "";
    public string ServiceUrl = "";
    public string InvokerType = "";
    public string ExternalSvcApplicationId = "";
    public string MockFlag = "";
    public string SwRouteType = "";
    public string DefImplClassName = "";
    public string ServiceExecType = "";
}

public sealed class StepInfo
{
    public string Db = "";
    public int StepNo;
    public string ServiceCode = "";
    public string Bundle = "";
    public string Method = "";
    public string ImplId = "";
    public string TargetSystemId = "";
    public string TargetApplication = "";
    public string BranchTxnStatus = "";
    public string BranchTxnStatusText = "";
    public string ResponseCode = "";
    public string ResponseInfo = "";
    public string ResponseTypeCode = "";
    public string ServiceAccessStartTime = "";
    public string CreateTime = "";
    public string UpdateTime = "";
    public long? ElapsedMs;
    public string CustNo = "";
    public string ShardId = "";
    public bool? Outbound;
    public bool? LocalInvokeFlag;
    public string ForceRouteFlag = "";
    public string NullRouteResultFlag = "";
    public string RouteKey = "";
    public string RouteRaw = "";
    public string BusiAdditionalData = "";   // run_log.busi_additional_data（业务附加信息，常为 JSON）
    public string AdditionalData = "";
    public string ServiceCallSeqNo = "";
    public ServiceCfg? Config;
    public List<CodeHit> Code = new();
    public string RouteCheck = "";
    public bool Failed;
}

public sealed class FlowNode
{
    public int Seq;
    public string Kind = "";
    public string Id = "";
    public string Name = "";
    public string ServiceName = "";
    public string Method = "";
    public string Condition = "";
    public int? StepNo;
    public string StepNos = "";
    public string Db = "";
    public string Status = "";   // executed-ok / executed-fail / not-executed / not-tracked
    public string StatusText = "";
    public string ResponseCode = "";
    public string ResponseInfo = "";
}

public sealed class FlowView
{
    public string Code = "";
    public string File = "";
    public bool Matched;
    public string How = "";
    public List<FlowNode> Nodes = new();
    public List<string> Candidates = new();
    public string Note = "";
}

public sealed class Finding
{
    public string Level = "info";   // info / warn / error
    public string Title = "";
    public string Detail = "";
    public List<string> Evidence = new();
}

public sealed class QueryLog
{
    public string Db = "";
    public string Sql = "";
    public long Ms;
    public int Rows;
    public string Error = "";
}

public sealed class TxnSummary
{
    public string TransTrackNo = "";
    public string GlobalBusinessTrackNo = "";
    public string SystemId = "";
    public string ApplicationName = "";
    public string ExternalServiceCode = "";
    public string InternalServiceCode = "";
    public string TransCode = "";
    public string ServiceTypeCode = "";
    public string ServiceTypeText = "";
    public string Status = "";
    public string StatusText = "";
    public string GlobalTxnStatus = "";
    public string GlobalTxnStatusText = "";
    public string ResponseTypeCode = "";
    public string ResponseCode = "";
    public string ResponseInfo = "";
    public string PartitionDate = "";
    public string TransReceptionTime = "";
    public string StartSystemId = "";
    public string SendSystemId = "";
    public string TargetSystemId = "";
    public long? ElapsedMs;
    public string TxcExecutionStatus = "";
    public string InstanceId = "";
    public string ZoneId = "";
    public string DataCenterId = "";
    public string CreateTime = "";
    public string TxnTime = "";            // 交易发生时间（trans_reception_time 归一成 2026-08-05 15:27:32.336）
    public string TxnEndTime = "";         // 发生时间 + elapsed_time
    public string TxnCodeCore = "";        // 核心交易码（如 2265）
    public string ThirdPartyTxnCode = "";  // 渠道交易码
    public string TxnName = "";            // 交易名称（如 大额存单认购）
    public string TxnMode = "";            // 事务模式 R/A/C/D（取自交易自己的服务登记行）
    public string TxnModeText = "";
    public string ConfirmFailStrategy = "";
    public string ConfirmStrategy = "";
    public string ServiceCategory = "";
    public string FunctionDesc = "";
    public string RegistryDb = "";
    public string RegistryId = "";
    public string BreakStep = "";          // 首断点（第 N 步 · 服务码）
    public int KapbRows;                   // 核心业务日志留痕行数
    public bool Succeeded;
    public string Verdict = "";
}

public sealed class BizRow
{
    public string Db = "";
    public Dictionary<string, object?> V = new();
}

public sealed class SubProbe
{
    public string Db = "";
    public string Table = "";
    public int Rows;
    public string Note = "";
}

/// <summary>某个库里 tp_online_service_in 的登记规模与 system_id。</summary>
public sealed class RegistryStat
{
    public string Db = "";
    public long Rows;
    public List<string> SystemIds = new();
}

/// <summary>登记表的维度分布（system_id / txn_mode / register_com_log_mode …）。</summary>
public sealed class DistRow
{
    public string Dimension = "";
    public string Value = "";
    public string ValueText = "";
    public long Count;
}

/// <summary>同一交易码下“APS 日志 ↔ 核心业务日志”的匹配统计与成功样本对照。</summary>
public sealed class BizMatch
{
    public string TxnCode = "";
    public string Partition = "";
    public long Total, Ok, Fail, OkMatched, FailMatched;
    public string SampleTtn = "";
    public string SampleKind = "";          // 样本是成功笔(success)还是失败笔(fail)
    public string SampleTime = "";
    public string SampleElapsed = "";
    public int SampleSteps;
    public DbRow? SampleInLog;
    public List<DbRow> SampleRunLog = new();
    public BizRow? SampleBiz;
    public List<DiffRow> Diff = new();      // 断点步骤在“失败笔 / 成功笔”上的差异
    public string OutcomeNote = "";         // 对照口径说明（哪边是本笔）
    public string Note = "";
}

/// <summary>断点步骤的失败笔 vs 成功笔对照行。</summary>
public sealed class DiffRow
{
    public string Item = "";
    public string Fail = "";
    public string Ok = "";
}

public sealed class Analysis
{
    public bool Ok = true;
    public string RunId = "";
    public string StartedAt = "";
    public long ElapsedMs;
    public string TransTrackNo = "";
    public string InputKind = "";        // trans-track-no / global-business-track-no
    public string ConnectionId = "";
    public string ConnectionName = "";
    public string Target = "";           // host:port/user
    public List<string> Databases = new();
    public List<string> DatabasesScanned = new();
    public bool ScanAll;                       // 本次是不是全库扫描（未勾选具体库）
    public List<TablePlanEntry> TablePlan = new();
    public bool CodeTrace;               // 本次分析是否解析了代码流程
    public bool Found;
    public TxnSummary Txn = new();
    public List<DbRow> EntryRows = new();
    public List<DbRow> InLogRows = new();
    public List<StepInfo> Steps = new();
    public List<DbRow> RunLogRows = new();
    public FlowView Flow = new();
    public List<CodeHit> Code = new();
    public List<ServiceCfg> ServiceCfg = new();
    public List<DbRow> InvokeCfg = new();
    public List<DbRow> SwRouteCfg = new();
    public List<BizRow> BizRows = new();
    public List<SubProbe> SubProbes = new();
    public List<TableDoc> Tables = new();
    public List<Finding> Findings = new();
    public List<QueryLog> Queries = new();
    public List<RegistryStat> Registry = new();
    public List<DistRow> RegistryDist = new();
    public BizMatch BizMatch = new();
    public List<string> Warnings = new();
    public Dictionary<string, string> Stats = new();
    public string SourceNote = "";
}
