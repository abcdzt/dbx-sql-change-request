using MySqlConnector;

namespace SqlChangeRequest.TraceTools;

/// <summary>
/// 交易 trace 引擎的数据源适配层 —— **只做直连**。
///
/// 原插件（txn-trace）自带一个 DbxStore：去读 DBX 自己的连接库（dbx.db）拿地址与口令。
/// 搬进 sqlcr 之后这条路必须断掉：环境、库、地址、账号、口令统一由 sqlcr「环境管理」
/// 解析（Service.LoadEnv / scr_env_db / Service.ResolveTarget），引擎只接受已经解析好的
/// (host, port, user, password, db)，不再自己碰 DBX 连接库。
///
/// 保留 ConnectionInfo 的数据形状（Analyzer 的上千行都用它，改形状代价太大），
/// 但去掉所有读 DBX 存储的代码，只留 Target / Open / Databases。
/// </summary>
public sealed class DbxStore
{
    /// <summary>一个直连目标（不来自 DBX 连接库，由 sqlcr 环境解析出来）。</summary>
    public sealed class ConnectionInfo
    {
        public string Id = "";
        public string Name = "";
        public string DbType = "mysql";
        public string Host = "";
        public int Port;
        public string Username = "";
        public string? Database;
        public bool HasPassword;
        public bool Supported => DbType == "mysql";
        public string Label => string.IsNullOrWhiteSpace(Name) ? Id : Name;
    }

    /// <summary>由「地址+端口+账号」构造一个直连目标；Id 兼作日志里的标识。</summary>
    public static ConnectionInfo Target(string host, int port, string user, string? database = null, string name = "")
    {
        if (string.IsNullOrWhiteSpace(host)) throw new InvalidOperationException("目标没有配置数据库地址");
        if (string.IsNullOrWhiteSpace(user)) throw new InvalidOperationException("目标没有配置数据库账号");
        int p = port <= 0 ? 3306 : port;
        return new ConnectionInfo
        {
            Id = $"direct|{host}:{p}|{user}",
            Name = string.IsNullOrWhiteSpace(name) ? $"{user}@{host}:{p}" : name,
            DbType = "mysql",
            Host = host,
            Port = p,
            Username = user,
            Database = database,
            HasPassword = true,
        };
    }

    /// <summary>按目标开连接（Analyzer 的所有 SQL 都走这里）。</summary>
    public static MySqlConnection Open(ConnectionInfo ci, string password, string? database = null)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = ci.Host,
            Port = (uint)(ci.Port <= 0 ? 3306 : ci.Port),
            UserID = ci.Username,
            Password = password ?? "",
            Database = string.IsNullOrWhiteSpace(database) ? null : database,
            ConnectionTimeout = 10,
            CharacterSet = "utf8mb4",
            AllowUserVariables = true,
        };
        var cn = new MySqlConnection(b.ConnectionString);
        cn.Open();
        return cn;
    }

    /// <summary>适配器：直接拿「地址+端口+账号+口令」开连接，不依赖 DBX 连接 id。</summary>
    public static MySqlConnection DirectOpen(string host, int port, string user, string password, string? database = null)
        => Open(Target(host, port, user, database), password, database);

    /// <summary>列出实例上可见的库（界面“测试连通”与库名归一时用）。</summary>
    public static List<string> Databases(ConnectionInfo ci, string pw)
    {
        using var cn = Open(ci, pw);
        var list = new List<string>();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "select schema_name from information_schema.schemata " +
                          "where schema_name not in ('information_schema','mysql','performance_schema','sys') order by schema_name";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>试连一次，给界面用。</summary>
    public static (bool ok, string message, int databases, long ms) Test(ConnectionInfo ci, string pw)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var dbs = Databases(ci, pw);
            sw.Stop();
            return (true, $"连接正常，可见 {dbs.Count} 个库", dbs.Count, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, ex.Message.Split('\n')[0], 0, sw.ElapsedMilliseconds);
        }
    }
}
