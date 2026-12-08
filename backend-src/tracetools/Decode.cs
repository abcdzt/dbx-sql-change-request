namespace SqlChangeRequest.TraceTools;

/// <summary>枚举解码（取值来自库里的列注释，逐条核对过）。</summary>
public static class Decode
{
    static readonly Dictionary<string, Dictionary<string, string>> Maps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["status"] = new() { ["00"] = "处理中", ["01"] = "正常结束", ["02"] = "非正常结束", ["03"] = "占位" },
        ["global_txn_status"] = new()
        {
            ["00"] = "开始", ["01"] = "正在提交", ["02"] = "提交失败", ["03"] = "提交成功",
            ["04"] = "正在回滚", ["05"] = "回滚成功", ["06"] = "回滚失败",
        },
        ["branch_txn_status"] = new() { ["00"] = "开始", ["01"] = "提交成功", ["02"] = "提交失败", ["03"] = "回滚成功", ["04"] = "回滚失败" },
        ["response_type_code"] = new() { ["01"] = "成功", ["02"] = "失败" },
        ["service_type_code"] = new()
        {
            ["01"] = "正交易", ["02"] = "业务取消", ["03"] = "二次提交", ["04"] = "普通服务",
            ["05"] = "业务重发", ["06"] = "检查类", ["10"] = "查询类",
        },
        ["business_service_type"] = new()
        {
            ["01"] = "账务类服务", ["02"] = "冲正类服务", ["03"] = "二次提交服务",
            ["04"] = "维护类服务", ["05"] = "业务重发服务", ["06"] = "检查类服务", ["10"] = "查询类服务",
        },
        ["service_category"] = new() { ["T"] = "流程交易", ["S"] = "业务服务", ["A"] = "注解编排服务" },
        ["register_com_log_mode"] = new() { ["0"] = "不登记", ["1"] = "登记并防重", ["2"] = "登记并幂等", ["3"] = "登记不处理" },
        ["txn_mode"] = new() { ["R"] = "只读事务", ["A"] = "原子事务", ["C"] = "事务块", ["D"] = "分布式事务" },
        ["service_exec_type"] = new() { ["L"] = "本地执行", ["R"] = "远程执行", ["G"] = "远程-外呼网关", ["A"] = "异步执行" },
        ["sw_route_type"] = new() { ["1"] = "直通老核心", ["2"] = "按路由关键字" },
        ["txn_tp"] = new() { ["0"] = "非时效查询类", ["1"] = "时效查询类", ["2"] = "账务类", ["3"] = "维护类", ["4"] = "单边交易" },
        ["strk_bal_add_acct_flg"] = new() { ["0"] = "无关", ["1"] = "被冲正", ["2"] = "冲正", ["3"] = "被隔日冲正", ["4"] = "被回冲", ["5"] = "冲正处理中" },
        ["affr_ste"] = new() { ["O"] = "正常", ["T"] = "在途" },
        ["rec_ste"] = new() { ["0"] = "正常", ["1"] = "删除" },
        ["txc_execution_status"] = new() { ["0"] = "程序自动执行（正常流程）", ["1"] = "异步重试准备", ["2"] = "异步重试中", ["3"] = "异步重试结束" },
        ["nested_tx_flag"] = new() { ["0"] = "否", ["1"] = "是" },
        ["enable_flag"] = new() { ["0"] = "否", ["1"] = "是" },
        ["force_route_flag"] = new() { ["0"] = "否", ["1"] = "是" },
        ["mock_flag"] = new() { ["0"] = "否", ["1"] = "是" },
    };

    public static bool TryText(string column, string? raw, out string text)
    {
        text = "";
        if (string.IsNullOrWhiteSpace(column) || string.IsNullOrWhiteSpace(raw)) return false;
        if (Maps.TryGetValue(column.Trim(), out var m) && m.TryGetValue(raw.Trim(), out var t)) { text = t; return true; }
        return false;
    }

    /// <summary>“01 正常结束”这种带原文的展示。</summary>
    public static string Show(string column, object? raw)
    {
        string s = raw == null || raw == DBNull.Value ? "" : Convert.ToString(raw) ?? "";
        if (s.Length == 0) return "";
        return TryText(column, s, out var t) ? $"{s}（{t}）" : s;
    }

    public static string Plain(string column, object? raw)
    {
        string s = raw == null || raw == DBNull.Value ? "" : Convert.ToString(raw) ?? "";
        return TryText(column, s, out var t) ? t : s;
    }

    /// <summary>
    /// 本环境里部分列注释/说明是“UTF-8 字节被当成 MySQL latin1 存进去”的双重编码
    /// （如 å¤§é¢ → 大额）。MySQL 的 latin1 实为 CP1252，所以 0x80-0x9F 会变成 €‚ƒ„…†‡ˆ‰Š‹ŒŽ''""•–—˜™š›œžŸ。
    /// 只在原串没有中文、且还原后出现中文时才替换，避免误伤正常文本。
    /// </summary>
    public static string Fix(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 8000) return s ?? "";
        bool hasCjk = false, hasHigh = false;
        foreach (var c in s)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) { hasCjk = true; break; }
            if (c >= 0x80) hasHigh = true;
        }
        if (hasCjk || !hasHigh) return s;

        bool looksBroken = false;
        foreach (var c in s)
        {
            if (c is 'Ã' or 'Â' or 'å' or 'ä' or 'æ' or 'ç' or 'è' or 'é' or 'ï' or 'ð' or '¤' or '¥' or '§' or '¼' or '½' or '¶'
                || (c >= 0x80 && c <= 0x9F) || Cp1252.ContainsKey(c)) { looksBroken = true; break; }
        }
        if (!looksBroken) return s;

        var bytes = new byte[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x100) { bytes[i] = (byte)c; continue; }
            if (Cp1252.TryGetValue(c, out var b)) { bytes[i] = b; continue; }
            return s;   // 有无法回到单字节的字符 → 不是这种损坏，原样返回
        }
        try
        {
            var repaired = System.Text.Encoding.UTF8.GetString(bytes);
            if (repaired.IndexOf('\uFFFD') < 0)
            {
                foreach (var c in repaired) if (c >= 0x4E00 && c <= 0x9FFF) return repaired;
            }
        }
        catch { /* 还原失败就用原值 */ }
        return s;
    }

    /// <summary>CP1252 在 0x80-0x9F 段与 Unicode 的对应（MySQL latin1 的口径）。</summary>
    static readonly Dictionary<char, byte> Cp1252 = new()
    {
        ['\u20AC'] = 0x80, ['\u201A'] = 0x82, ['\u0192'] = 0x83, ['\u201E'] = 0x84, ['\u2026'] = 0x85,
        ['\u2020'] = 0x86, ['\u2021'] = 0x87, ['\u02C6'] = 0x88, ['\u2030'] = 0x89, ['\u0160'] = 0x8A,
        ['\u2039'] = 0x8B, ['\u0152'] = 0x8C, ['\u017D'] = 0x8E, ['\u2018'] = 0x91, ['\u2019'] = 0x92,
        ['\u201C'] = 0x93, ['\u201D'] = 0x94, ['\u2022'] = 0x95, ['\u2013'] = 0x96, ['\u2014'] = 0x97,
        ['\u02DC'] = 0x98, ['\u2122'] = 0x99, ['\u0161'] = 0x9A, ['\u203A'] = 0x9B, ['\u0153'] = 0x9C,
        ['\u017E'] = 0x9E, ['\u0178'] = 0x9F,
    };
}
