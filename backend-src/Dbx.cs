using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace SqlChangeRequest;

/// <summary>
/// Reads the connections the user already saved in DBX (the plugin API exposes neither
/// credentials nor a SQL execution channel), and opens MySQL connections for them.
/// </summary>
public sealed class DbxStore
{
    public string StorePath { get; }
    public string DataDir { get; }

    public DbxStore(string? overrideDir = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            DataDir = overrideDir!;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            DataDir = Path.Combine(appData, "com.dbx.app");
            if (!Directory.Exists(DataDir))
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                DataDir = Path.Combine(local, "com.dbx.app");
            }
        }
        StorePath = Path.Combine(DataDir, "dbx.db");
    }

    public sealed class ConnectionInfo
    {
        public string Id = "";
        public string Name = "";
        public string DbType = "";
        public string Host = "";
        public int Port;
        public string Username = "";
        public string? Database;
        public string? UrlParams;
        public string? PluginId;
        public bool HasPassword;
        public bool Supported => DbType == "mysql";
        /// <summary>DBX 侧栏里的分组路径（"01.DEV1 开发环境" / "A / B"）；没分组为空。</summary>
        public string Group = "";
        /// <summary>侧栏里的显示顺序（越小越前）。</summary>
        public int Order = 9999;
    }

    List<ConnectionInfo>? _cache;
    DateTime _cacheAt;

    public List<ConnectionInfo> Connections(bool refresh = false)
    {
        if (!refresh && _cache != null && (DateTime.UtcNow - _cacheAt).TotalSeconds < 20) return _cache;
        var list = new List<ConnectionInfo>();
        if (!File.Exists(StorePath))
        {
            // 本机没有 DBX 存储（未用过 DBX / 数据目录不同）：按“无本机连接”处理，
            // 不要在解析目标时报错 —— 环境里存了口令的场景本来就不依赖本机连接。
            Console.Error.WriteLine("[dbx] store not found: " + StorePath + "（按无本机连接处理）");
            _cache = list;
            _cacheAt = DateTime.UtcNow;
            return list;
        }
        try
        {
            using var cn = new SqliteConnection($"Data Source={StorePath};Mode=ReadOnly;Cache=Shared");
            cn.Open();
            var secrets = new Dictionary<string, bool>();
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = "select connection_id, key from connection_secrets";
                try { using var r = cmd.ExecuteReader(); while (r.Read()) secrets[r.GetString(0) + "|" + r.GetString(1)] = true; }
                catch (Exception ex) { Console.Error.WriteLine("[dbx] secrets: " + ex.Message); }
            }
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = "select id, config_json from connections";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string id = r.GetString(0);
                    string json = r.GetString(1);
                    var d = JsonDocument.Parse(json).RootElement;
                    string Get(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var ci = new ConnectionInfo
                    {
                        Id = Get("id") is { Length: > 0 } gid ? gid : id,
                        Name = Get("name"),
                        DbType = Get("db_type"),
                        Host = Get("host"),
                        Username = Get("username"),
                        Database = d.TryGetProperty("database", out var dbv) && dbv.ValueKind == JsonValueKind.String ? dbv.GetString() : null,
                        UrlParams = Get("url_params"),
                        PluginId = d.TryGetProperty("plugin_id", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() : null,
                    };
                    if (d.TryGetProperty("port", out var pv2) && pv2.TryGetInt32(out int port)) ci.Port = port;
                    ci.HasPassword = secrets.ContainsKey(id + "|password") || secrets.ContainsKey(ci.Id + "|password");
                    list.Add(ci);
                }
            }

            // DBX 的「分组」不在 connections 表里，而是侧栏布局 sidebar_layout.layout_json：
            //   { groups:[{id,name}], order:[ {type:'connection',id}, {type:'group',id,children:[...]} ] }
            // 这里把它还原成「连接 → 分组路径 + 排序」，界面上才能按分组层级显示。
            try
            {
                var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);
                var groupOf = new Dictionary<string, string>(StringComparer.Ordinal);
                var orderOf = new Dictionary<string, int>(StringComparer.Ordinal);
                int seq = 0;
                using (var g = cn.CreateCommand())
                {
                    g.CommandText = "select layout_json from sidebar_layout limit 1";
                    var js = g.ExecuteScalar() as string;
                    if (!string.IsNullOrWhiteSpace(js))
                    {
                        using var doc = JsonDocument.Parse(js);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("groups", out var gs) && gs.ValueKind == JsonValueKind.Array)
                            foreach (var gr in gs.EnumerateArray())
                            {
                                string gid2 = gr.TryGetProperty("id", out var i2) ? i2.GetString() ?? "" : "";
                                string gnm = gr.TryGetProperty("name", out var n2) ? n2.GetString() ?? "" : "";
                                if (gid2.Length > 0) groupNames[gid2] = gnm;
                            }
                        if (root.TryGetProperty("order", out var ord) && ord.ValueKind == JsonValueKind.Array)
                            Walk(ord, "");
                    }
                }
                void Walk(JsonElement arr, string prefix)
                {
                    foreach (var node in arr.EnumerateArray())
                    {
                        string type = node.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                        if (type == "connection")
                        {
                            string cid = node.TryGetProperty("id", out var i3) ? i3.GetString() ?? "" : "";
                            if (cid.Length > 0) { groupOf[cid] = prefix; orderOf[cid] = seq++; }
                        }
                        else if (type == "group")
                        {
                            string gid3 = node.TryGetProperty("id", out var i4) ? i4.GetString() ?? "" : "";
                            string gnm = groupNames.TryGetValue(gid3, out var nm3) && !string.IsNullOrWhiteSpace(nm3) ? nm3 : "（未命名分组）";
                            string path = string.IsNullOrWhiteSpace(prefix) ? gnm : prefix + " / " + gnm;
                            if (node.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
                                Walk(ch, path);
                        }
                    }
                }
                foreach (var ci in list)
                {
                    if (groupOf.TryGetValue(ci.Id, out var gp)) ci.Group = gp;
                    if (orderOf.TryGetValue(ci.Id, out var od)) ci.Order = od;
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("[dbx] groups: " + ex.Message.Split('\n')[0]); }

        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[dbx] " + ex.Message);
            throw new InvalidOperationException("无法读取 DBX 连接配置 (" + StorePath + "): " + ex.Message);
        }
        // 按侧栏顺序排（不在布局里的排最后）
        _cache = list.OrderBy(c => c.Order).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _cacheAt = DateTime.UtcNow;
        return _cache;
    }

    /// <summary>Resolve a saved connection by DBX connection id.</summary>
    public (ConnectionInfo info, string password) WithPassword(string connectionId)
    {
        var ci = Connections().FirstOrDefault(c => c.Id == connectionId)
                 ?? throw new InvalidOperationException("未找到 DBX 连接: " + connectionId);
        return (ci, PasswordOf(ci));
    }

    /// <summary>
    /// 把“目标身份（地址+端口+账号）”解析成本机的一条 DBX 保存连接（含口令）。
    /// 顺序：① 本机映射（用户显式指定）→ ② 按 地址:端口[:账号] 自动匹配 → ③ 旧配置的连接名兜底。
    /// 共享审核库里只存目标身份，所以每个人机器上的连接名不同也能各自解析到自己的凭据。
    /// </summary>
    public (ConnectionInfo info, string password, string how) Resolve(string host, int port, string? user,
                                                                      string? hintName, IDictionary<string, string>? aliases)
    {
        var list = Connections();
        if (port <= 0) port = 3306;
        string Key(string h, int p, string u) => $"{h}:{p}" + (string.IsNullOrWhiteSpace(u) ? "" : ":" + u);
        string Name(ConnectionInfo c) => string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name;

        // ① 本机映射（最优先：用户在本机明确指定了“这个目标用我哪个连接”）
        if (aliases != null && !string.IsNullOrWhiteSpace(host))
        {
            foreach (var key in new[] { Key(host, port, user ?? ""), $"{host}:{port}", host })
            {
                if (aliases.TryGetValue(key, out var nm) && !string.IsNullOrWhiteSpace(nm))
                {
                    var hit = list.FirstOrDefault(c => string.Equals(Name(c), nm, StringComparison.OrdinalIgnoreCase) || string.Equals(c.Id, nm, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) return Checked(hit, $"本机映射 {key} → {Name(hit)}");
                    throw new InvalidOperationException(
                        $"本机映射 {key} 指向的连接「{nm}」在本机 DBX 里不存在。请到「设置 → 本机连接映射」重新指定。" +
                        $"当前本机连接：{Describe(list)}");
                }
            }
        }

        // ② 按地址+端口(+账号)自动匹配
        if (!string.IsNullOrWhiteSpace(host))
        {
            var byHost = list.Where(c => string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) && (c.Port <= 0 ? 3306 : c.Port) == port).ToList();
            var exact = byHost.FirstOrDefault(c => string.IsNullOrWhiteSpace(user) || string.Equals(c.Username, user, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return Checked(exact, $"按 {host}:{port} 自动匹配到本机连接 {Name(exact)}");
            // 账号不同但有同地址连接：仍然提示清楚，而不是含糊“找不到”
            if (byHost.Count > 0)
                throw new InvalidOperationException(
                    $"本机有指向 {host}:{port} 的连接，但账号不一致（环境要求 {user}，本机是 {string.Join("、", byHost.Select(c => c.Username))}）。" +
                    $"请到「设置 → 本机连接映射」把 {host}:{port} 指到你要用的那条连接。");
        }

        // ③ 旧配置兜底：按连接名
        if (!string.IsNullOrWhiteSpace(hintName))
        {
            var hit = list.FirstOrDefault(c => string.Equals(Name(c), hintName, StringComparison.OrdinalIgnoreCase))
                      ?? list.FirstOrDefault(c => Name(c).Contains(hintName!, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return Checked(hit, $"按连接名（旧配置）{hintName} 匹配到 {Name(hit)}");
        }

        throw new InvalidOperationException(
            $"本机 DBX 里找不到指向 {host}:{port}" + (string.IsNullOrWhiteSpace(user) ? "" : $"（账号 {user}）") + " 的连接。" +
            "请在 DBX 里新建该连接，或到「设置 → 本机连接映射」为它指定一个本机连接。" +
            $"当前本机连接：{Describe(list)}");
    }

    /// <summary>命中的连接必须带口令，否则给出口令相关的明确提示（而不是让上层报登录失败）。</summary>
    (ConnectionInfo info, string password, string how) Checked(ConnectionInfo hit, string how)
    {
        string pw = PasswordOf(hit);
        if (string.IsNullOrEmpty(pw))
            throw new InvalidOperationException(
                $"本机连接「{(string.IsNullOrWhiteSpace(hit.Name) ? hit.Id : hit.Name)}」没有保存口令：请在 DBX 里重新编辑该连接并保存口令（{hit.Host}:{hit.Port}/{hit.Username}），" +
                "或在「设置 → 本机连接映射」里改指到另一条已存口令的连接。");
        return (hit, pw, how);
    }

    static string Describe(List<ConnectionInfo> list)
        => list.Count == 0 ? "（无）" : string.Join("、", list.Select(c => $"{c.Name}（{c.Host}:{c.Port}/{c.Username}）"));

    /// <summary>直接用「地址+端口+账号+口令」建连（口令来自环境配置里加密保存的那份）——不依赖本机 DBX 连接。</summary>
    public (ConnectionInfo info, string password, string how) Direct(string host, int port, string user, string password)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new InvalidOperationException("环境没有配置数据库地址");
        if (string.IsNullOrWhiteSpace(user)) throw new InvalidOperationException("环境没有配置数据库账号");
        var ci = new ConnectionInfo
        {
            Id = "direct", Name = $"{user}@{host}:{(port <= 0 ? 3306 : port)}",
            Host = host, Port = port <= 0 ? 3306 : port, Username = user, HasPassword = !string.IsNullOrEmpty(password),
        };
        return (ci, password, "用环境配置里保存的口令（不依赖本机连接）");
    }

    /// <summary>Resolve 的便捷同步版本（供调用方直接给 host/port/user）。</summary>
    public (ConnectionInfo info, string password, string how) ByTarget(string host, int port, string? user, string? hintName, IDictionary<string, string>? aliases, string? fallbackName = null)
    {
        if (string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(fallbackName))
        {
            var (ci, pw) = ByName(fallbackName);
            return (ci, pw, "按连接名 " + fallbackName);
        }
        return Resolve(host ?? "", port, user, hintName, aliases);
    }

    /// <summary>Resolve a saved connection by its display name (env tables store the name, not the id).</summary>
    public (ConnectionInfo info, string password) ByName(string name)
    {
        var list = Connections();
        var ci = list.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                 ?? list.FirstOrDefault(c => c.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                 ?? throw new InvalidOperationException($"执行机上没有名为「{name}」的 DBX 连接，请先在本机 DBX 里新建该连接（环境表按连接名解析执行凭据）");
        return (ci, PasswordOf(ci));
    }

    string PasswordOf(ConnectionInfo ci)
    {
        string pw = "";
        using var cn = new SqliteConnection($"Data Source={StorePath};Mode=ReadOnly;Cache=Shared");
        cn.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "select secret from connection_secrets where (connection_id=@id or connection_id=@id2) and key='password' limit 1";
        var p1 = cmd.CreateParameter(); p1.ParameterName = "@id"; p1.Value = ci.Id; cmd.Parameters.Add(p1);
        var p2 = cmd.CreateParameter(); p2.ParameterName = "@id2"; p2.Value = ci.Id; cmd.Parameters.Add(p2);
        var o = cmd.ExecuteScalar();
        if (o != null && o != DBNull.Value) pw = Convert.ToString(o) ?? "";
        return pw;
    }

    public static MySqlConnection Open(ConnectionInfo ci, string password, string? database = null)
    {
        var b = new MySqlConnectionStringBuilder
        {
            Server = ci.Host,
            Port = (uint)(ci.Port <= 0 ? 3306 : ci.Port),
            UserID = ci.Username,
            Password = password,
            Database = string.IsNullOrWhiteSpace(database) ? null : database,
            ConnectionTimeout = 10,
            CharacterSet = "utf8mb4",
            AllowUserVariables = true,
        };
        try
        {
            if (!string.IsNullOrWhiteSpace(ci.UrlParams))
                b = new MySqlConnectionStringBuilder(b.ConnectionString + ci.UrlParams);
        }
        catch { /* ignore malformed extra params */ }
        var cn = new MySqlConnection(b.ConnectionString);
        cn.Open();
        return cn;
    }

    public static List<string> Databases(string host, int port, string user, string pw, string? urlParams)
    {
        using var cn = Open(new ConnectionInfo { Host = host, Port = port, Username = user, UrlParams = urlParams }, pw);
        var list = new List<string>();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "select schema_name from information_schema.schemata where schema_name not in ('information_schema','mysql','performance_schema','sys') order by schema_name";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }
}
