namespace SqlChangeRequest.Panorama;

/// <summary>插件设置（落 settings.json 到插件数据目录）。</summary>
public sealed class Settings
{
    public string ConnectionId = "";
    public List<string> ConnectionIds = new();                 // 勾选的多个连接（新：文件夹式多选）
    public Dictionary<string, List<string>> ConnDatabases = new();  // 每个连接各自的库范围
    public List<string> Databases = new();      // 勾选的分片库，如 deptrd1db..deptrd4db
    /* 审核库（sqlcr 的环境管理）：导入 SCR1: 连接串后存在本机，口令按 DPAPI 加密 */
    public string AuditProvider = "";            // mysql | sqlite，空 = 还没导入连接串
    public string AuditHost = "";
    public int AuditPort = 3306;
    public string AuditUser = "";
    public string AuditDatabase = "";
    public string AuditSqlitePath = "";
    public string AuditPasswordEnc = "";         // dpapi:...
    public string EnvId = "";                    // 上次选中的环境 id

    public string LglPernCode = "9999";         // 法人代码；留空 = 不按法人过滤
    public bool IncludeBackup = false;          // 是否包含 *_0811 之类备份表
    public int MaxRows = 50;                    // 单表明细返回行数上限
    public List<string> Layers = new();         // 默认查询的分层码；空 = 重要层 + (对公时)对公专区
    public bool UseRecSte = true;               // 过滤 rec_ste='0'

    public static Settings Default() => new()
    {
        Databases = new List<string> { "deptrd1db", "deptrd2db", "deptrd3db", "deptrd4db" },
        Layers = new List<string> { "main", "cust", "corp", "state", "detl" },
    };
}

/// <summary>目录里的一张表。</summary>
public sealed class Tbl
{
    public string Name = "";
    public string Cn = "";
    public string Layer = "";
    public string LayerCode = "";
    public bool CorpOnly;
    public bool Important;
}

public sealed class ColMeta
{
    public string Name = "";
    public string Cn = "";        // 原始列注释（可能带几百字枚举说明）
    public string Short = "";     // 表头用短名：截到第一个括号/冒号，最长 24 字
    public string Collation = "";
    public int Ordinal;

    /// <summary>列注释往往带枚举说明（如「币种(AUD-澳大利亚元,CAD-加元,…)」），表头只留前面的短名。</summary>
    public static string ShortOf(string comment)
    {
        if (string.IsNullOrWhiteSpace(comment)) return "";
        var t = comment.Trim();
        int i = t.IndexOfAny(new[] { '(', '（', '：', ':' });
        if (i > 0) t = t.Substring(0, i).Trim();
        if (t.Length == 0) t = comment.Trim();
        return t.Length > 24 ? t.Substring(0, 24) + "…" : t;
    }
}

public sealed class TblMeta
{
    public string Db = "";
    public string Table = "";
    public Dictionary<string, ColMeta> Cols = new(StringComparer.OrdinalIgnoreCase);

    public bool Has(string c) => Cols.ContainsKey(c);
    public ColMeta? Get(string c) => Cols.TryGetValue(c, out var v) ? v : null;
}

/// <summary>解析出来的三个键（外加合约号集合）。</summary>
public sealed class Keys
{
    public string Input = "";
    public string Kind = "";                 // cust / acct / lblty
    public string CustNum = "";
    public string CustName = "";
    public string CustTp = "";
    public string CustTpText = "";
    public bool IsCorp;
    public List<string> CustAccts = new();
    public List<string> LbltyAccts = new();
    public List<string> Ctrcts = new();
    public string HomeDb = "";
    public List<string> Notes = new();
}
