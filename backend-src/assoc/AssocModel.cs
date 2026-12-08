namespace SqlChangeRequest.Assoc;

/// <summary>关联调用功能的固定口径（与界面上的说明一致）。</summary>
public static class AssocDefaults
{
    /// <summary>对照表默认工作表。</summary>
    public const string SheetName = "阶段一差异分析明细";

    /// <summary>目标表（联机交易入参日志）。</summary>
    public const string Table = "tb_online_in_log";

    public const string SysColumn = "start_system_id";
    public const string CodeColumn = "internal_service_code";
    public const string RespColumn = "response_code";

    /// <summary>成功响应码（其它一律计失败）。</summary>
    public const string SuccessCode = "000000";

    /// <summary>对照表文件名（随插件 assets/assoc 发布）。</summary>
    public const string ExcelFile = "新核心改造关联系统组_进度跟踪表.xlsx";

    public const int MaxParallel = 6;
}

/// <summary>
/// 对照表一行：《新核心改造关联系统组_进度跟踪表 / 阶段一差异分析明细》的 A~J 列。
/// K（是否有报文调用）、L 以后是别人的输出列，不读。
/// </summary>
public sealed class AssocRow
{
    public int No;                    // 源表行号（1 基）
    public string SystemNo = "";      // A ESB系统号（对 tb_online_in_log.start_system_id）
    public string CallerSystem = "";  // B 调用方系统名称
    public string OutCode = "";       // C 迁出接口号
    public string OutCodeShort = "";  // D 迁出接口号简称
    public string OutName = "";       // E 迁出接口名称
    public string OutSystem = "";     // F 迁出系统名称
    public string InCodeRaw = "";     // G 迁入接口号（一格可能写多个）
    public string InName = "";        // H 迁入接口名称
    public string InSystem = "";      // I 迁入系统名称
    public string Contact = "";       // J 接口联系人

    /// <summary>G 拆出来的可用接口号（对 internal_service_code）；没有可用号时为空。</summary>
    public List<string> InCodes = new();

    /// <summary>G 列语义（没有接口号时）：废弃 / 保留 / 迁出 / 空(正常接口号)。</summary>
    public string Semantic = "";

    public string InCodeText => string.Join(" / ", InCodes);
}

/// <summary>解析后的对照表。</summary>
public sealed class AssocSheetData
{
    public string SheetName = "";
    public string Note = "";
    public int HeaderRow;        // 表头所在行（1 基）
    public int DataRows;         // 参与分析的明细行数（A 列有系统号）
    public int SkippedRows;      // 跳过：没有 ESB 系统号 / 整行空白
    public List<string> Headers = new();
    public List<AssocRow> Rows = new();
    public List<string> Systems = new();   // 去重后的 ESB 系统号
}

/// <summary>一个统计维度（时间窗口）。界面最多选三个：当天 / 近 N 天 / 日期区间。</summary>
public sealed class AssocDim
{
    public string Kind = "today";   // today | days | range
    public int Days;
    public string From = "";
    public string To = "";
    public string Label = "";
    public DateTime Start;          // 含
    public DateTime End;            // 不含

    /// <summary>把 kind/参数解析成 [Start, End) 与展示用的 label。</summary>
    public void Resolve(DateTime now)
    {
        var today = now.Date;
        switch ((Kind ?? "").Trim().ToLowerInvariant())
        {
            case "days":
                int n = Days < 1 ? 1 : Days;
                if (n > 366) n = 366;
                Start = today.AddDays(-(n - 1));
                End = today.AddDays(1);
                Label = "近" + n + "天";
                break;
            case "range":
                if (!DateTime.TryParse(From, out var f)) throw new InvalidOperationException("日期区间的开始日期不合法：" + From);
                if (!DateTime.TryParse(To, out var t)) throw new InvalidOperationException("日期区间的结束日期不合法：" + To);
                if (t < f) (f, t) = (t, f);
                Start = f.Date;
                End = t.Date.AddDays(1);
                Label = Start.ToString("yyyy-MM-dd") + "~" + t.ToString("yyyy-MM-dd");
                break;
            default:
                Kind = "today";
                Start = today;
                End = today.AddDays(1);
                Label = "当天(" + today.ToString("MM-dd") + ")";
                break;
        }
    }
}

/// <summary>一个要查的目标库（已从 sqlcr 环境管理解析出地址/账号/口令）。</summary>
public sealed class AssocDbTarget
{
    public string EnvCode = "";
    public string EnvName = "";
    public string ModuleCode = "";
    public string ModuleName = "";
    public string DbName = "";
    public DbxStore.ConnectionInfo Conn = new();
    public string Password = "";

    /// <summary>解析目标时就已失败（环境没配地址/账号等）——分析时直接记为该库的错，不发任何 SQL。</summary>
    public string PreError = "";

    public string Key => EnvCode + "/" + DbName + (ModuleCode.Length > 0 ? "(" + ModuleCode + ")" : "");
    public override string ToString() => Key;
}

public sealed class AssocRunInput
{
    public List<AssocRow> Rows = new();
    public List<AssocDim> Dims = new();
    public List<AssocDbTarget> Targets = new();
    public string Table = AssocDefaults.Table;
    public string TimeColumn = "";
    public string SourceName = "";
    public string SheetName = AssocDefaults.SheetName;
    public int MaxParallel = AssocDefaults.MaxParallel;
    public DateTime Now = DateTime.Now;
    public string SysColumn = AssocDefaults.SysColumn;
    public string CodeColumn = AssocDefaults.CodeColumn;
    public string RespColumn = AssocDefaults.RespColumn;

    /// <summary>系统号别名：主系统号 → 额外要一起统计的系统号（如 0025 → 00F4）。键已做前导零归一。</summary>
    public Dictionary<string, List<string>> Aliases = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class AssocDimStat
{
    public string Label = "";
    public long Ok;
    public long Fail;
    public long Total => Ok + Fail;
}

public sealed class AssocDbError
{
    public string Db = "";
    public string Msg = "";
}

/// <summary>一个环境的汇总：查了几个库、命中几个系统号、哪些库报错。</summary>
public sealed class AssocEnvStat
{
    public string Code = "";
    public string Name = "";
    public int Dbs;
    public int HitSystems;
    public List<AssocDbError> Errors = new();
    public List<AssocDimStat> Dims = new();
    public List<string> HitSystemList = new();
}

/// <summary>单个库的结构探测结果（时间列怎么选的、候选有哪些）。</summary>
public sealed class AssocDbProbe
{
    public string EnvCode = "";
    public string DbName = "";
    public bool TableFound;
    public string TimeColumn = "";
    public string Note = "";
    public string Error = "";
    public long Groups;                       // 聚合返回的 (系统号, 接口号) 行数
    public List<string> TimeCandidates = new();
    public List<string> Columns = new();
}

/// <summary>一行对照表的分析结果。</summary>
public sealed class AssocRowResult
{
    public AssocRow Row = new();
    public long[] Ok = Array.Empty<long>();   // 每个维度成功次数
    public long[] All = Array.Empty<long>();  // 每个维度总次数
    public long TotalOk;
    public long TotalAll;
    /// <summary>不限时间的历史累计（用于「调用方维度统计」，不受所选维度限制）。</summary>
    public long EverOk;
    public long EverAll;
    public bool EverCalled => EverAll > 0;
    public HashSet<string> Envs = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Sids = new(StringComparer.OrdinalIgnoreCase);   // 实际命中的 start_system_id（含别名）
    /// <summary>本行里**真正被调用**的接口号（按 internal_service_code 逐个判定，同一行多个接口号不互相连带）。</summary>
    public HashSet<string> CalledCodes = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>已调用 | 已调用(全失败) | 未调用 | 无接口号</summary>
    public string Status = "未调用";
    public long Fail => TotalAll - TotalOk;
}

/// <summary>按调用方（对照表 A 列系统号 + B 列名称）汇总，口径不受统计维度限制。</summary>
public sealed class AssocCallerStat
{
    public string SystemNo = "";
    public string CallerSystem = "";
    public int Codes;          // 该调用方涉及的接口数（去重 internal_service_code）
    public int CalledCodes;    // 历史上被调用过的接口数
    public int UncalledCodes => Math.Max(0, Codes - CalledCodes);
    /// <summary>废弃 / 保留 / 迁出 的接口数（按迁出接口号去重，优先级：废弃 &gt; 保留 &gt; 迁出）。</summary>
    public int Deprecated;
    public int Retained;
    public int Migrated;
    public long Ok;
    public long Fail;
    public double Ratio => Codes == 0 ? 0 : Math.Round(CalledCodes * 100.0 / Codes, 1);
}

/// <summary>整体分析结果（HTML 报告与 assoc/progress 的 result 都从这里取数）。</summary>
public sealed class AssocResult
{
    public string SourceName = "";
    public string SheetName = "";
    public string Table = "";
    public string EnvText = "";
    public string TimeColumnHint = "";
    /// <summary>本次使用的系统号别名（0025=00F4），报告里要写清楚口径。</summary>
    public string AliasText = "";
    public int Rows;
    public int Systems;
    public int CalledSystems;
    /// <summary>接口口径（按 internal_service_code 去重，受所选维度影响）。</summary>
    public int Codes;
    public int CalledCodes;
    public int UncalledCodes;
    /// <summary>调用方维度统计（不受统计维度限制）。</summary>
    public List<AssocCallerStat> Callers = new();
    public long Ms;
    public long OkTotal;
    public long FailTotal;
    public DateTime GeneratedAt = DateTime.Now;
    public List<AssocDimStat> PerDim = new();
    public List<AssocEnvStat> PerEnv = new();
    public List<AssocDbProbe> Probes = new();
    public List<AssocRowResult> Detail = new();
    public List<string> Warnings = new();
    /// <summary>接口号命中但系统号对不上的样本（内部接口被别人调用的线索）。</summary>
    public List<string> SystemMismatch = new();
}