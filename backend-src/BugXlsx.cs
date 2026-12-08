using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace SqlChangeRequest;

/// <summary>
/// 极简 xlsx 读取（只取第一个工作表）：缺陷平台导出的表格是标准 xlsx，
/// 这里手写 zip + sharedStrings + sheet XML 的解析，避免为了一个功能引入 Excel 依赖。
/// 单元格按“文本”取值：数字去掉小数（整数时），日期列遇到 Excel 序列号按 1900 基准转换。
/// </summary>
public static class BugXlsx
{
    /// <summary>读第一个工作表，返回逐行（列按 A..Z 顺序，缺失单元格填空串）。</summary>
    public static List<string[]> ReadFirstSheet(byte[] bytes) => ReadSheet(bytes, null);

    /// <summary>工作簿里所有工作表名（按工作簿内的顺序）。</summary>
    public static List<string> SheetNames(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        return SheetMap(zip).Select(x => x.Name).ToList();
    }

    /// <summary>
    /// 按工作表名读取（忽略大小写与首尾空白）。sheetName 为空取第一个工作表；
    /// 名字找不到时抛异常并列出全部可用工作表名（界面直接展示给用户）。
    /// </summary>
    public static List<string[]> ReadSheet(byte[] bytes, string? sheetName)
    {
        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var sheets = SheetMap(zip);
        if (sheets.Count == 0) throw new InvalidOperationException("工作簿中没有工作表");
        var pick = sheets[0];
        string want = (sheetName ?? "").Trim();
        if (want.Length > 0)
        {
            var hit = sheets.FirstOrDefault(x => x.Name.Trim().Equals(want, StringComparison.OrdinalIgnoreCase));
            if (hit.Path == null)
                hit = sheets.FirstOrDefault(x => x.Name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0);
            if (hit.Path == null)
                throw new InvalidOperationException($"工作簿里没有名为「{want}」的工作表；现有工作表：" + string.Join("、", sheets.Select(x => x.Name)));
            pick = hit;
        }
        return ReadSheetXml(zip, pick.Path);
    }

    /// <summary>读指定工作表的 XML：共享字符串 + 每个 row 的单元格，列按引用还原（缺列填空串）。</summary>
    static List<string[]> ReadSheetXml(ZipArchive zip, string sheetPath)
    {
        var shared = ReadSharedStrings(zip);
        var entry = zip.GetEntry(sheetPath) ?? throw new InvalidOperationException("找不到工作表 XML：" + sheetPath);
        var rows = new List<string[]>();
        using var s = entry.Open();
        var doc = XDocument.Load(s);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        foreach (var rowEl in doc.Descendants(ns + "row"))
        {
            var cells = new List<(int Col, string Text)>();
            int next = 0;
            foreach (var c in rowEl.Elements(ns + "c"))
            {
                int col = next;
                string r = (string?)c.Attribute("r") ?? "";
                if (r.Length > 0) col = ColIndex(r);
                next = col + 1;
                string t = (string?)c.Attribute("t") ?? "";
                string text;
                if (t == "s")
                {
                    int idx = IntOf(c.Element(ns + "v")?.Value);
                    text = idx >= 0 && idx < shared.Count ? shared[idx] : "";
                }
                else if (t == "inlineStr")
                {
                    var isEl = c.Element(ns + "is");
                    text = isEl == null ? "" : string.Concat(isEl.Descendants(ns + "t").Select(x => x.Value));
                }
                else if (t == "str")
                {
                    text = c.Element(ns + "v")?.Value ?? "";
                }
                else
                {
                    text = NumText(c.Element(ns + "v")?.Value ?? "");
                }
                cells.Add((col, text));
            }
            if (cells.Count == 0) { rows.Add(Array.Empty<string>()); continue; }
            int width = cells.Max(x => x.Col) + 1;
            var arr = new string[width];
            for (int i = 0; i < width; i++) arr[i] = "";
            foreach (var (col, text) in cells) if (col >= 0 && col < width) arr[col] = text;
            rows.Add(arr);
        }
        return rows;
    }

    /// <summary>Excel 列名（A、B…AA）→ 0 基下标。</summary>
    static int ColIndex(string cellRef)
    {
        int n = 0;
        foreach (char ch in cellRef)
        {
            if (ch >= 'A' && ch <= 'Z') n = n * 26 + (ch - 'A' + 1);
            else if (ch >= 'a' && ch <= 'z') n = n * 26 + (ch - 'a' + 1);
            else break;
        }
        return n - 1;
    }

    static string NumText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return raw;
        if (Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) < 1e15) return ((long)Math.Round(d)).ToString();
        return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    static int IntOf(string? s) => int.TryParse(s, out var v) ? v : -1;

    static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var e = zip.GetEntry("xl/sharedStrings.xml");
        if (e == null) return list;
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using var s = e.Open();
        var doc = XDocument.Load(s);
        foreach (var si in doc.Descendants(ns + "si"))
            list.Add(string.Concat(si.Descendants(ns + "t").Select(x => x.Value)));
        return list;
    }

    /// <summary>工作表名 → zip 内 XML 路径（按 workbook.xml 顺序；定位失败退化到 xl/worksheets/*.xml）。</summary>
    static List<(string Name, string Path)> SheetMap(ZipArchive zip)
    {
        var list = new List<(string Name, string Path)>();
        try
        {
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            var wb = zip.GetEntry("xl/workbook.xml");
            var rel = zip.GetEntry("xl/_rels/workbook.xml.rels");
            if (wb != null && rel != null)
            {
                XDocument wbd, reld;
                using (var s1 = wb.Open()) wbd = XDocument.Load(s1);
                using (var s2 = rel.Open()) reld = XDocument.Load(s2);
                foreach (var sh in wbd.Descendants(ns + "sheet"))
                {
                    string name = (string?)sh.Attribute("name") ?? "";
                    string? rid = (string?)sh.Attribute(r + "id");
                    if (string.IsNullOrWhiteSpace(name) || rid == null) continue;
                    var target = reld.Descendants().FirstOrDefault(x => (string?)x.Attribute("Id") == rid);
                    string? t = (string?)target?.Attribute("Target");
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    t = t!.Replace('\\', '/').TrimStart('/');
                    while (t.StartsWith("../", StringComparison.Ordinal)) t = t.Substring(3);
                    if (!t.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)) t = "xl/" + t;
                    if (zip.GetEntry(t) == null)   // 个别写入器给的是相对路径
                    {
                        string file = t.Substring(t.LastIndexOf('/') + 1);
                        var alt = zip.Entries.FirstOrDefault(x => x.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                                                                  && x.FullName.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase));
                        if (alt == null) continue;
                        t = alt.FullName;
                    }
                    list.Add((name, t));
                }
            }
        }
        catch { /* 退化到下面的按名查找 */ }
        if (list.Count == 0)
        {
            foreach (var e in zip.Entries
                         .Where(x => x.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
                                     && x.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase))
                list.Add((Path.GetFileNameWithoutExtension(e.FullName), e.FullName));
        }
        return list;
    }

    /// <summary>Excel 序列号（1900 基准）→ yyyy-MM-dd HH:mm:ss；不像日期的值原样返回。</summary>
    public static string AsDateTimeText(string raw)
    {
        string t = (raw ?? "").Trim();
        if (t.Length == 0) return "";
        if (!double.TryParse(t, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return t;
        if (d < 20000 || d > 80000) return t;      // 1954 ~ 2119 之外不当作日期
        try { return DateTime.FromOADate(d).ToString("yyyy-MM-dd HH:mm:ss"); } catch { return t; }
    }

    /// <summary>把 xlsx 字节解码成源表（base64 上传用）。</summary>
    public static byte[] FromBase64(string b64)
    {
        string s = (b64 ?? "").Trim();
        int comma = s.IndexOf(',');
        if (s.StartsWith("data:") && comma > 0) s = s.Substring(comma + 1);   // 兼容 data:...;base64,
        return Convert.FromBase64String(s);
    }

    public static string Utf8(byte[] b) => Encoding.UTF8.GetString(b);
}
