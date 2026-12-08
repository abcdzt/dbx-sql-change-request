using System.Text;
using System.Text.Json;

namespace SqlChangeRequest.TraceTools;

/// <summary>
/// 交易 trace 的配置存储：**存到 sqlcr 插件自己的数据目录**（AuditStore.PluginDir，
/// 也就是 &lt;--dbx-data&gt;/plugin-data/zhanght.database-change/trace-config.json）。
///
/// 与原插件的区别（刻意为之）：
///  · 不再保存 DBX 连接 id / 审核库地址口令 —— 环境、库、目标统一由 sqlcr「环境管理」解析；
///  · 只保留引擎自己的参数：表名与角色、源码根目录、报告目录、步骤上限、是否默认解析代码。
/// </summary>
public static class TraceConfig
{
    const string FileName = "trace-config.json";

    static readonly JsonSerializerOptions J = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        IncludeFields = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static readonly object Gate = new();
    static Settings? _cache;
    static string _path = "";
    static DateTime _at;

    public static string PathOf(string pluginDir) => Path.Combine(pluginDir, FileName);

    /// <summary>读配置（带 1 秒文件时间缓存；文件被手工改过也会重新加载）。</summary>
    public static Settings Load(string pluginDir)
    {
        string path = PathOf(pluginDir);
        lock (Gate)
        {
            try
            {
                var fi = new FileInfo(path);
                if (_cache != null && _path == path && (!fi.Exists || fi.LastWriteTimeUtc == _at)) return _cache;
                if (fi.Exists)
                {
                    var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path, Encoding.UTF8), J);
                    if (s != null)
                    {
                        if (s.Tables.Count == 0) s.Tables = Settings.DefaultTables();
                        if (s.SourceRoots == null) s.SourceRoots = new List<string>();
                        _cache = s; _path = path; _at = fi.LastWriteTimeUtc;
                        return _cache;
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("[trace] config read failed: " + ex.Message.Split('\n')[0]); }
            _cache = new Settings { Tables = Settings.DefaultTables() };
            _path = path; _at = DateTime.MinValue;
            return _cache;
        }
    }

    public static Settings Save(string pluginDir, Settings incoming)
    {
        if (incoming == null) throw new InvalidOperationException("缺少 settings 参数");
        if (incoming.Tables == null || incoming.Tables.Count == 0) incoming.Tables = Settings.DefaultTables();
        if (incoming.SourceRoots == null) incoming.SourceRoots = new List<string>();
        if (incoming.MaxSteps <= 0) incoming.MaxSteps = 500;
        incoming.SourceRoots = incoming.SourceRoots.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
        incoming.Databases = (incoming.Databases ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
        incoming.Tables = incoming.Tables.Where(t => !string.IsNullOrWhiteSpace(t.Table)).ToList();
        foreach (var t in incoming.Tables)
            if (string.IsNullOrWhiteSpace(t.Role)) t.Role = t.Key;

        string path = PathOf(pluginDir);
        lock (Gate)
        {
            Directory.CreateDirectory(pluginDir);
            File.WriteAllText(path, JsonSerializer.Serialize(incoming, J), new UTF8Encoding(false));
            _cache = incoming; _path = path; _at = new FileInfo(path).LastWriteTimeUtc;
        }
        return incoming;
    }

    /// <summary>界面要显示的「角色」清单（表配置下拉框用）。</summary>
    public static object RoleList() => Roles.All
        .Select(r => new { role = r, label = Roles.Cn(r), perStep = Roles.PerStep(r) })
        .ToList();
}
