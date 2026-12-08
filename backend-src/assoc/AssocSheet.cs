using System.Text.RegularExpressions;

namespace SqlChangeRequest.Assoc;

/// <summary>
/// 对照表解析：固定读《新核心改造关联系统组_进度跟踪表》的「阶段一差异分析明细」工作表
/// —— 第 1 行是分组合并表头（关联系统 / 迁出系统 / 迁入系统），第 2 行才是真表头，第 3 行起是数据。
/// 列不按固定序号硬读，而是先认表头，认不出来才退化到 A~J 顺序（上传的表可能被插过列/挪过位置）。
/// </summary>
public static class AssocSheet
{
    /// <summary>认得的表头（与 A~J 一一对应）。</summary>
    static readonly string[] HeadKeys =
    {
        "esb系统号", "调用方系统名称", "迁出接口号", "迁出接口号简称", "迁出接口名称",
        "迁出系统名称", "迁入接口号", "迁入接口名称", "迁入系统名称", "接口联系人",
    };

    static readonly Regex SplitRe = new(@"[\s,;，；、/|]+", RegexOptions.Compiled);
    static readonly Regex CodeRe = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]*$", RegexOptions.Compiled);

    /// <summary>读 xlsx（按工作表名）并解析成对照表。</summary>
    public static AssocSheetData Read(byte[] bytes, string? sheetName)
    {
        string want = string.IsNullOrWhiteSpace(sheetName) ? AssocDefaults.SheetName : sheetName!.Trim();
        var grid = BugXlsx.ReadSheet(bytes, want);
        var data = Parse(grid);
        data.SheetName = want;
        return data;
    }

    /// <summary>把工作表网格解析成对照表（表头行自动识别）。</summary>
    public static AssocSheetData Parse(List<string[]> grid)
    {
        var data = new AssocSheetData();
        if (grid.Count == 0) throw new InvalidOperationException("工作表是空的");

        // ① 找表头行：前 6 行里认出列名最多的一行（至少认出一半）
        int headerIdx = -1, best = 0;
        var map = new int[HeadKeys.Length];
        Array.Fill(map, -1);
        for (int r = 0; r < Math.Min(6, grid.Count); r++)
        {
            var m = new int[HeadKeys.Length];
            Array.Fill(m, -1);
            int hits = 0;
            for (int c = 0; c < grid[r].Length; c++)
            {
                int k = HeaderKeyIndex(grid[r][c]);
                if (k >= 0 && m[k] < 0) { m[k] = c; hits++; }
            }
            if (hits > best) { best = hits; headerIdx = r; map = m; }
        }
        if (headerIdx < 0 || best < HeadKeys.Length / 2)
        {
            // 认不出表头：按 A~J 顺序，数据从第 3 行开始（与固定版式一致）
            for (int i = 0; i < map.Length; i++) map[i] = i;
            headerIdx = 1;
            data.Note = "未识别到表头，按 A~J 列顺序读取";
        }
        // 个别列没认出来就按位置补（放在同一序号上，已被占用就跳过）
        for (int i = 0; i < map.Length; i++)
        {
            if (map[i] >= 0) continue;
            bool taken = map.Any(x => x == i);
            if (!taken) map[i] = i;
        }
        data.HeaderRow = headerIdx + 1;

        // ② 表头名（第 2 行为空的格子借第 1 行的分组表头，如「是否有报文调用」）
        for (int i = 0; i < map.Length; i++)
        {
            string h = map[i] >= 0 ? Cell(grid[headerIdx], map[i]) : "";
            if (h.Length == 0 && headerIdx > 0) h = map[i] >= 0 ? Cell(grid[headerIdx - 1], map[i]) : "";
            data.Headers.Add(h.Length > 0 ? h : "列" + (char)('A' + i));
        }

        // ③ 数据行
        var all = new List<AssocRow>();
        for (int r = headerIdx + 1; r < grid.Count; r++)
        {
            var line = grid[r];
            string V(int key) => map[key] >= 0 ? Cell(line, map[key]) : "";
            bool any = false;
            for (int i = 0; i < map.Length; i++) if (V(i).Length > 0) { any = true; break; }
            if (!any) continue;

            var row = new AssocRow
            {
                No = r + 1,
                SystemNo = V(0),
                CallerSystem = V(1),
                OutCode = V(2),
                OutCodeShort = V(3),
                OutName = V(4),
                OutSystem = V(5),
                InCodeRaw = V(6),
                InName = V(7),
                InSystem = V(8),
                Contact = V(9),
            };
            row.InCodes = SplitCodes(row.InCodeRaw);
            row.Semantic = ClassifySemantic(row.InCodeRaw);
            all.Add(row);
        }

        var withSys = all.Where(x => x.SystemNo.Length > 0).ToList();
        if (withSys.Count == 0)
        {
            data.Rows = all;
            data.Note = (data.Note.Length > 0 ? data.Note + "；" : "") + "对照表没有 ESB 系统号，只按接口号匹配";
        }
        else
        {
            data.Rows = withSys;
            data.SkippedRows = all.Count - withSys.Count;
        }
        data.DataRows = data.Rows.Count;
        data.Systems = data.Rows.Select(x => x.SystemNo).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (data.Rows.Count == 0) throw new InvalidOperationException("工作表里没有明细行（表头在第 " + data.HeaderRow + " 行）");
        return data;
    }

    /// <summary>表头单元格 → 字段序号（去空白/换行后精确匹配；认不出返回 -1）。</summary>
    static int HeaderKeyIndex(string? cell)
    {
        string s = NormHead(cell);
        if (s.Length == 0) return -1;
        for (int i = 0; i < HeadKeys.Length; i++) if (s == HeadKeys[i]) return i;
        return -1;
    }

    static string NormHead(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (char.IsWhiteSpace(ch) || ch == '\u3000' || ch == '\u00a0') continue;
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString().Trim();
    }

    static string Cell(string[] line, int col)
    {
        if (col < 0 || col >= line.Length) return "";
        string s = line[col] ?? "";
        foreach (char bad in new[] { '\u0000', '\u0001', '\u0002', '\u0007' }) s = s.Replace(bad.ToString(), "");
        return s.Trim();
    }

    /// <summary>
    /// 迁入接口号一格里经常塞了多个号（换行/逗号/顿号分隔），或者干脆写的是说明文字
    /// （「已作废」「保留在现金管理平台」「实际未调用」…）。这里拆成可比的接口号，说明文字丢掉。
    /// </summary>
    public static List<string> SplitCodes(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        foreach (var part in SplitRe.Split(raw))
        {
            string t = part.Trim().Trim('\'', '"', '`', '(', ')', '（', '）', '，', '。', '：', ':');
            t = t.Trim('.', '_', '-');
            if (t.Length < 3 || t.Length > 64) continue;
            if (!CodeRe.IsMatch(t)) continue;                       // 中文说明直接跳过
            if (!t.Any(char.IsLetter) && t.Length < 6) continue;    // 太短的纯数字当噪声
            if (!list.Contains(t, StringComparer.OrdinalIgnoreCase)) list.Add(t);
        }
        return list;
    }

    /// <summary>G 列没有接口号时的语义：废弃 / 保留 / 迁出（按关键词，优先级高者优先）。</summary>
    public static string ClassifySemantic(string? raw)
    {
        string t = (raw ?? "").Trim();
        if (t.Length == 0) return "";
        if (new[] { "作废", "废弃", "取消", "删除", "下线", "停用", "关闭", "不再使用" }.Any(k => t.Contains(k))) return "废弃";
        if (new[] { "保留", "沿用", "不变", "维持", "不改造", "无需改造" }.Any(k => t.Contains(k))) return "保留";
        if (new[] { "迁出", "迁移", "迁到", "迁至", "移至", "转出", "承接", "剥离", "割接" }.Any(k => t.Contains(k))) return "迁出";
        return "";
    }
}