using System.Security.Cryptography;
using System.Text;

namespace SqlChangeRequest;

public sealed class SqlStatement
{
    public int Seq;
    public string Text = "";
    public string Kind = "other";     // ddl / dml / dql / dcl / tcl / other
    public string Type = "";          // CREATE / ALTER / DROP / INSERT / UPDATE ...
    public string Target = "";        // 表名（尽力解析）
    public List<string> Flags = new();  // 风险点
    public string Preview = "";        // 单行摘要
    public bool IsDdl => Kind == "ddl";
    public bool IsDml => Kind == "dml";
}

public sealed class SqlIssue
{
    public int Seq;                  // 0 = 整份脚本级
    public string Level = "error";   // error / warn
    public string Message = "";
    public SqlIssue() { }
    public SqlIssue(int seq, string level, string msg) { Seq = seq; Level = level; Message = msg; }
}

public sealed class SqlAnalysis
{
    public List<SqlStatement> Statements = new();
    public string ChangeType = "other";   // ddl / dml / mixed / dql / other
    public string Risk = "low";           // low / medium / high
    public List<string> Warnings = new();
    public List<SqlIssue> Issues = new();  // MySQL 基本语法检查结果
    public int StatementCount => Statements.Count;
    public int ErrorCount => Issues.Count(i => i.Level == "error");
}

/// <summary>SQL statement splitter + static risk scanner (no execution).</summary>
public static class SqlScript
{
    static readonly HashSet<string> DdlWords = new(StringComparer.OrdinalIgnoreCase)
        { "create", "alter", "drop", "truncate", "rename" };
    static readonly HashSet<string> DmlWords = new(StringComparer.OrdinalIgnoreCase)
        { "insert", "update", "delete", "replace", "merge", "load" };
    static readonly HashSet<string> DqlWords = new(StringComparer.OrdinalIgnoreCase) { "select", "show", "desc", "describe", "explain" };
    static readonly HashSet<string> DclWords = new(StringComparer.OrdinalIgnoreCase) { "grant", "revoke", "createuser" };
    static readonly HashSet<string> TclWords = new(StringComparer.OrdinalIgnoreCase) { "commit", "rollback", "savepoint", "set", "use", "start" };
    static readonly HashSet<string> HighRisk = new(StringComparer.OrdinalIgnoreCase)
        { "drop database", "drop schema", "truncate", "grant", "revoke", "into outfile", "load data", "set global",
          "drop user", "create user", "alter user", "flush", "shutdown", "delete from mysql", "drop index" };

    /// <summary>Split a script into statements; handles quotes, backticks, comments and DELIMITER.</summary>
    public static List<SqlStatement> Split(string sql)
    {
        var result = new List<SqlStatement>();
        if (string.IsNullOrWhiteSpace(sql)) return result;
        var sb = new StringBuilder();
        string delimiter = ";";
        bool inSingle = false, inDouble = false, inBacktick = false, inLineComment = false, inBlockComment = false;
        bool inExecComment = false, inHint = false;   // /*! ... */ 可执行注释、/*+ ... */ 优化器 hint
        int seq = 0;
        var lines = sql.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        foreach (var rawLine in lines)
        {
            string line = rawLine;
            // DELIMITER directive (client-side, MySQL CLI style)
            string trimmed = line.TrimStart();
            if (!inSingle && !inDouble && !inBacktick && trimmed.Length > 9 &&
                trimmed.StartsWith("delimiter ", StringComparison.OrdinalIgnoreCase))
            {
                Flush(sb, ref seq, result);
                delimiter = trimmed.Substring(10).Trim();
                if (delimiter.Length == 0) delimiter = ";";
                continue;
            }
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                char next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (inLineComment)
                {
                    if (c == '\n') inLineComment = false;
                    sb.Append(c);
                    continue;
                }
                if (inExecComment)
                {
                    // /*!40101 SET ... */：MySQL 会执行里面的内容，这里按代码处理（不写回标记）
                    if (c == '*' && next == '/') { i++; inExecComment = false; }
                    else sb.Append(c);
                    continue;
                }
                if (inHint)
                {
                    sb.Append(c);
                    if (c == '*' && next == '/') { sb.Append(next); i++; inHint = false; }
                    continue;
                }
                if (inBlockComment)
                {
                    sb.Append(c);
                    if (c == '*' && next == '/') { sb.Append(next); i++; inBlockComment = false; }
                    continue;
                }
                if (inSingle)
                {
                    sb.Append(c);
                    if (c == '\\' && next != '\0') { sb.Append(next); i++; }
                    else if (c == '\'')
                    {
                        if (next == '\'') { sb.Append(next); i++; }
                        else inSingle = false;
                    }
                    continue;
                }
                if (inDouble)
                {
                    sb.Append(c);
                    if (c == '\\' && next != '\0') { sb.Append(next); i++; }
                    else if (c == '"') inDouble = false;
                    continue;
                }
                if (inBacktick)
                {
                    sb.Append(c);
                    if (c == '`') inBacktick = false;
                    continue;
                }
                // MySQL 规则：-- 后面必须跟空白（空格/制表/换行）才算注释；select 1--2 是两个减号
                if (c == '-' && next == '-' && (i + 2 >= line.Length || char.IsWhiteSpace(line[i + 2])))
                { inLineComment = true; sb.Append(c); continue; }
                if (c == '#') { inLineComment = true; sb.Append(c); continue; }
                if (c == '/' && next == '*')
                {
                    char c2 = i + 2 < line.Length ? line[i + 2] : '\0';
                    if (c2 == '!')            // /*!40101 ... */：可执行注释，内容当代码
                    {
                        sb.Append(' ');
                        i += 2;               // 跳过 /*
                        while (i + 1 < line.Length && char.IsDigit(line[i + 1])) i++;   // 跳过版本号
                        inExecComment = true;
                        continue;
                    }
                    if (c2 == '+')            // /*+ ... */：优化器 hint，原样保留
                    {
                        sb.Append("/*+");
                        i += 2;
                        inHint = true;
                        continue;
                    }
                    inBlockComment = true; sb.Append(c); continue;
                }
                if (c == '\'') { inSingle = true; sb.Append(c); continue; }
                if (c == '"') { inDouble = true; sb.Append(c); continue; }
                if (c == '`') { inBacktick = true; sb.Append(c); continue; }
                if (delimiter.Length > 0 && c == delimiter[0] && line.Substring(i).StartsWith(delimiter, StringComparison.Ordinal))
                {
                    i += delimiter.Length - 1;
                    Flush(sb, ref seq, result);
                    continue;
                }
                sb.Append(c);
            }
            // -- 和 # 注释只到本行末尾：不在这里复位，后面整个脚本都会被当成注释吞进去
            inLineComment = false;
            sb.Append('\n');
        }
        Flush(sb, ref seq, result);
        return result;
    }

    static void Flush(StringBuilder sb, ref int seq, List<SqlStatement> result)
    {
        string body = sb.ToString();
        sb.Clear();
        string code = StripComments(body).Trim();
        if (code.Length == 0 || code == ";") return;
        result.Add(Classify(code, ++seq));
    }

    /// <summary>Remove comments to get the executable part (used for classification only).</summary>
    public static string StripComments(string sql)
    {
        var sb = new StringBuilder();
        bool inSingle = false, inDouble = false, inBacktick = false, inLine = false, inBlock = false, inExec = false, inHint = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            char next2 = i + 2 < sql.Length ? sql[i + 2] : '\0';
            if (inLine) { if (c == '\n') { inLine = false; sb.Append(c); } continue; }
            if (inExec) { if (c == '*' && next == '/') { inExec = false; i++; } else sb.Append(c); continue; }
            if (inHint) { sb.Append(c); if (c == '*' && next == '/') { sb.Append(next); i++; inHint = false; } continue; }
            if (inBlock) { if (c == '*' && next == '/') { inBlock = false; i++; } continue; }
            if (inSingle) { sb.Append(c); if (c == '\\' && next != '\0') { sb.Append(next); i++; } else if (c == '\'' && next == '\'') { sb.Append(next); i++; } else if (c == '\'') inSingle = false; continue; }
            if (inDouble) { sb.Append(c); if (c == '\\' && next != '\0') { sb.Append(next); i++; } else if (c == '"') inDouble = false; continue; }
            if (inBacktick) { sb.Append(c); if (c == '`') inBacktick = false; continue; }
            // MySQL：-- 后面要有空白才算注释
            if (c == '-' && next == '-' && (i + 2 >= sql.Length || char.IsWhiteSpace(next2)))
            { inLine = true; i++; continue; }
            if (c == '#') { inLine = true; continue; }
            if (c == '/' && next == '*')
            {
                if (next2 == '!')                    // /*!40101 ... */ 内容要保留（MySQL 会执行）
                {
                    i += 2;
                    while (i + 1 < sql.Length && char.IsDigit(sql[i + 1])) i++;
                    inExec = true;
                    continue;
                }
                if (next2 == '+') { sb.Append("/*+"); i += 2; inHint = true; continue; }   // hint 原样保留
                inBlock = true; i++; continue;
            }
            if (c == '\'') inSingle = true;
            if (c == '"') inDouble = true;
            if (c == '`') inBacktick = true;
            sb.Append(c);
        }
        return sb.ToString();
    }

    static SqlStatement Classify(string code, int seq)
    {
        var st = new SqlStatement { Seq = seq, Text = code };
        string flat = string.Join(" ", code.Split(new[] { '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        st.Preview = flat.Length > 160 ? flat.Substring(0, 160) + " …" : flat;
        var words = flat.Split(new[] { ' ', '(', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        string w0 = words.Length > 0 ? words[0].ToLowerInvariant() : "";
        string lower = flat.ToLowerInvariant();
        // "create user"/"drop user" are DCL, not table DDL
        string typeWord = w0 == "create" || w0 == "drop" || w0 == "alter"
            ? (words.Length > 1 ? (w0 + " " + words[1].ToLowerInvariant()) : w0)
            : w0;
        st.Type = typeWord.ToUpperInvariant();
        if (DclWords.Contains(w0) || typeWord is "create user" or "drop user" or "alter user" or "grant" or "revoke") st.Kind = "dcl";
        else if (DdlWords.Contains(w0)) st.Kind = "ddl";
        else if (DmlWords.Contains(w0)) st.Kind = "dml";
        else if (DqlWords.Contains(w0)) st.Kind = "dql";
        else if (TclWords.Contains(w0)) st.Kind = "tcl";
        st.Target = GuessTarget(flat, st.Kind);

        void Flag(string f) { if (!st.Flags.Contains(f)) st.Flags.Add(f); }
        foreach (var h in HighRisk)
            if (lower.Contains(h)) Flag(h);

        if (st.Kind == "dml" && (w0 == "delete" || w0 == "update"))
        {
            bool hasWhere = System.Text.RegularExpressions.Regex.IsMatch(lower, @"\bwhere\b");
            if (!hasWhere) Flag(w0 == "delete" ? "delete 无 where（全表删除）" : "update 无 where（全表更新）");
        }
        if (lower.Contains("drop table")) Flag("drop table");
        if (lower.Contains("drop column")) Flag("drop column");
        if (lower.Contains("drop partition")) Flag("drop partition");
        if (lower.Contains("modify column") || lower.Contains("change column")) Flag("modify column（改结构，不可回退）");
        if (w0 == "alter" && lower.Contains("add column") && lower.Contains("not null") && !lower.Contains("default")) Flag("新增 NOT NULL 且无默认值（老数据会失败）");
        return st;
    }

    static string GuessTarget(string flat, string kind)
    {
        // 索引语句：范围是索引所在的表（create index idx on tbl …）
        bool indexStmt = System.Text.RegularExpressions.Regex.IsMatch(flat,
            @"^\s*(?:create|drop|alter)\s+(?:unique\s+|fulltext\s+|spatial\s+)?index\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var m = System.Text.RegularExpressions.Regex.Match(flat, @"\bon\s+`?([A-Za-z0-9_.$]+)`?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (indexStmt && m.Success) return m.Groups[1].Value;
        // from/into/update/join/table/view + 可选的 if [not] exists —— 避免把 “if” 当成表名
        m = System.Text.RegularExpressions.Regex.Match(flat,
            @"\b(?:from|into|update|join|table|view)\s+(?:if\s+(?:not\s+)?exists\s+)?`?([A-Za-z0-9_.$]+)`?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;
        m = System.Text.RegularExpressions.Regex.Match(flat, @"\bon\s+`?([A-Za-z0-9_.$]+)`?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }

    static string MaskNonCode(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        bool single = false, dbl = false, backtick = false, lineComment = false, blockComment = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i], n = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (lineComment) { if (c == '\n') { lineComment = false; sb.Append(c); } else sb.Append(c == '\r' ? '\r' : ' '); continue; }
            if (blockComment) { if (c == '*' && n == '/') { sb.Append("  "); i++; blockComment = false; } else sb.Append(c == '\n' || c == '\r' ? c : ' '); continue; }
            if (single) { if (c == '\\' && n != '\0') { sb.Append("  "); i++; } else if (c == '\'' && n == '\'') { sb.Append("  "); i++; } else { sb.Append(c == '\n' || c == '\r' ? c : ' '); if (c == '\'') single = false; } continue; }
            if (dbl) { if (c == '\\' && n != '\0') { sb.Append("  "); i++; } else { sb.Append(c == '\n' || c == '\r' ? c : ' '); if (c == '"') dbl = false; } continue; }
            if (backtick) { sb.Append(c == '\n' || c == '\r' ? c : ' '); if (c == '`') backtick = false; continue; }
            if (c == '-' && n == '-' && (i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2]))) { sb.Append("  "); i++; lineComment = true; continue; }
            if (c == '#') { sb.Append(' '); lineComment = true; continue; }
            if (c == '/' && n == '*') { sb.Append("  "); i++; blockComment = true; continue; }
            if (c == '\'') { sb.Append(' '); single = true; }
            else if (c == '"') { sb.Append(' '); dbl = true; }
            else if (c == '`') { sb.Append(' '); backtick = true; }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// MySQL 基本语法检核（离线，不连库）：只报"确定是错的"结构问题，宁少报不误伤。
    /// 真正的"能不能跑"由预执行（dry-run）回答。
    /// </summary>
    public static List<SqlIssue> SyntaxCheck(string sql)
    {
        var issues = new List<SqlIssue>();
        if (string.IsNullOrWhiteSpace(sql)) { issues.Add(new SqlIssue(0, "error", "SQL 脚本为空")); return issues; }

        // ① 未闭合的引号 / 反引号 / 块注释（切分器会把这些当成一条语句吞掉，最典型的"报错在第 1 条"）
        char openQ = '\0'; int openLine = 0, line = 1;
        bool inS = false, inD = false, inB = false, blk = false, ln = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i], n = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == '\n') { line++; if (ln) ln = false; }
            if (ln) continue;
            if (blk) { if (c == '*' && n == '/') { blk = false; i++; } continue; }
            if (inS) { if (c == '\\' && n != '\0') i++; else if (c == '\'' && n == '\'') i++; else if (c == '\'') inS = false; continue; }
            if (inD) { if (c == '\\' && n != '\0') i++; else if (c == '"') inD = false; continue; }
            if (inB) { if (c == '`') inB = false; continue; }
            if (c == '-' && n == '-') { ln = true; continue; }
            if (c == '#') { ln = true; continue; }
            if (c == '/' && n == '*') { blk = true; i++; continue; }
            if (c == '\'') { inS = true; openQ = '\''; openLine = line; }
            else if (c == '"') { inD = true; openQ = '"'; openLine = line; }
            else if (c == '`') { inB = true; openQ = '`'; openLine = line; }
        }
        if (inS || inD || inB)
            issues.Add(new SqlIssue(0, "error", $"第 {openLine} 行开始有一个没闭合的 {(openQ == '\'' ? "单引号" : openQ == '"' ? "双引号" : "反引号")} —— 它后面的内容都会被当成字符串"));
        if (blk) issues.Add(new SqlIssue(0, "warn", "有没闭合的 /* 块注释"));

        // ② 中文标点（现场最常见的"看着没错但 MySQL 报 1064"）
        var cnPunct = new[] { "，", "；", "：", "（", "）", "“", "”", "‘", "’" };
        int cnLine = 1;
        foreach (var l in MaskNonCode(sql).Replace("\r\n", "\n").Split('\n'))
        {
            var hit = cnPunct.FirstOrDefault(p => l.Contains(p));
            if (hit != null)
                issues.Add(new SqlIssue(0, "warn", $"第 {cnLine} 行出现全角标点「{hit}」，MySQL 要用半角 , ; : ( )"));
            cnLine++;
        }

        var stmts = Split(sql);
        if (stmts.Count == 0) issues.Add(new SqlIssue(0, "error", "没有可执行语句（只有注释或空行）"));
        foreach (var st in stmts)
        {
            // ③ 首关键字
            var w = st.Text.TrimStart().Split(new[] { ' ', '\t', '\n', '(', '`' }, StringSplitOptions.RemoveEmptyEntries);
            string w0 = w.Length > 0 ? w[0].ToLowerInvariant() : "";
            if (w0.Length > 0 && !StmtStarters.Contains(w0))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条以「{w[0]}」开头，不是可识别的 MySQL 语句起始关键字（{st.Preview.Substring(0, Math.Min(60, st.Preview.Length))}）"));

            string flat = " " + string.Join(" ", st.Text.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)) + " ";
            string low = flat.ToLowerInvariant();

            // ④ 括号/引号配平
            int par = 0; bool badParen = false;
            string structural = MaskNonCode(st.Text);
            for (int i = 0; i < structural.Length; i++)
            {
                if (structural[i] == '(') par++;
                else if (structural[i] == ')') { par--; if (par < 0) { badParen = true; break; } }
            }
            if (badParen || par != 0)
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条括号不配对（{(par > 0 ? "缺少 " + par + " 个右括号 )" : "多余右括号 )")}）"));

            // ⑤ 必要的结构
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\balter\s+table\b") &&
                !System.Text.RegularExpressions.Regex.IsMatch(low, @"\balter\s+table\s+`?[\w.]+`?\s+\S"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 alter table 缺表名或后续动作"));
            // 关键字与名字粘在一起（alter tableXXX / insert intoXXX / delete fromXXX）：MySQL 报 1064，
            // 但整条语句看着"像个 ALTER"，不做这一步就会漏（实测过：alter tablekdpp_x modify column ... 全绿通过）。
            var glued = System.Text.RegularExpressions.Regex.Match(low,
                @"\b(alter|create|drop|insert|delete|update|rename|truncate|replace)\s+(table|into|from|index|view|database)[A-Za-z0-9_`]");
            if (glued.Success)
                issues.Add(new SqlIssue(st.Seq, "error",
                    $"第 {st.Seq} 条：关键字「{glued.Groups[1].Value} {glued.Groups[2].Value}」后面的名字粘连了（少了空格），" +
                    "MySQL 会报 1064 语法错误。正确写法如：alter table 表名 ..."));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\badd\s+(column\s+)?$") ||
                System.Text.RegularExpressions.Regex.IsMatch(low, @"\badd\s+(column\s+)?,"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 add column 后面没写列名/类型"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\binsert\s+(ignore\s+)?$") || System.Text.RegularExpressions.Regex.IsMatch(low, @"\binsert\s+(ignore\s+)?into\s*$"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 insert 缺表名"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\binsert\b") && !System.Text.RegularExpressions.Regex.IsMatch(low, @"\b(values|value|select|set)\b"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 insert 缺 values / select / set"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\bupdate\s+`?[\w.]+`?\s*$") || (System.Text.RegularExpressions.Regex.IsMatch(low, @"\bupdate\b") && !System.Text.RegularExpressions.Regex.IsMatch(low, @"\bset\b")))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 update 缺 set 子句"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\bdelete\s*$") || (System.Text.RegularExpressions.Regex.IsMatch(low, @"\bdelete\b") && !System.Text.RegularExpressions.Regex.IsMatch(low, @"\bfrom\b")))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 delete 缺 from 表名"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\b(where|having)\s*$") || System.Text.RegularExpressions.Regex.IsMatch(low, @"\b(where|having)\s+(order\s+by|group\s+by|limit|;)"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 where/having 后面没有条件"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @"\bfrom\s*$") || System.Text.RegularExpressions.Regex.IsMatch(low, @"\bfrom\s+(where|group\s+by|order\s+by|limit|;|\))"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条 from 后面缺表名"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @",\s*\)"))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条右括号前多了个逗号「,)」：MySQL 报 1064 语法错误（最后一列后面不要再写逗号）"));
            if (System.Text.RegularExpressions.Regex.IsMatch(low, @",\s*;") || low.TrimEnd().EndsWith(","))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条结尾多了个逗号：MySQL 报 1064 语法错误"));
            if (low.TrimStart().StartsWith(","))
                issues.Add(new SqlIssue(st.Seq, "error", $"第 {st.Seq} 条以逗号开头"));

            // ⑥ 语句级的常见坑（沿用风险标记，但不拦提交）
            foreach (var f in st.Flags) issues.Add(new SqlIssue(st.Seq, "warn", $"第 {st.Seq} 条（{st.Type}）风险提示：{FlagCn(f)}"));
        }
        return issues;
    }

    /// <summary>
    /// 跨语句检查（单看一条语句发现不了）：
    /// 脚本里 CREATE TABLE 了某表，随后的 ALTER ... ADD CONSTRAINT ... PRIMARY KEY(cols) / ADD INDEX(cols)
    /// 引用了该表定义里没有的列 → 执行必报 1072 Key column doesn't exist。
    /// </summary>

    /// <summary>
    /// 语句顺序检查（DDL / DML 交叉）：单看一条发现不了，执行时才会炸。
    /// ① 先 DML 后建表：执行到 DML 时表还不存在（1146）；
    /// ② 先 DML 后用到的列才 ALTER 新增：执行到 DML 时列还不存在（1054）；
    /// ③ 先写数据后 DROP/TRUNCATE 同一张表：写进去的数据随后被清掉（多为顺序写反，给提示）。
    /// 正常顺序（先 DDL 再 DML）不提示。
    /// </summary>
    static void OrderingCheck(SqlAnalysis a)
    {
        var createSeq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dropSeq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var truncSeq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var addColSeq = new Dictionary<string, (int Seq, string Col)>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in a.Statements)
        {
            string t = Clean(st.Target);
            if (t.Length == 0) continue;
            if (st.Type.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
                if (!createSeq.ContainsKey(t)) createSeq[t] = st.Seq;
            if (st.Type.StartsWith("DROP TABLE", StringComparison.OrdinalIgnoreCase))
                dropSeq[t] = st.Seq;                      // 取最后一次
            if (st.Type.StartsWith("TRUNCATE", StringComparison.OrdinalIgnoreCase))
                truncSeq[t] = st.Seq;
            foreach (System.Text.RegularExpressions.Match mc in System.Text.RegularExpressions.Regex.Matches(
                         st.Text ?? "", @"\badd\s+(?:column\s+)?`?(\w+)`?", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                if (!addColSeq.ContainsKey(t + "." + mc.Groups[1].Value))
                    addColSeq[t + "." + mc.Groups[1].Value] = (st.Seq, mc.Groups[1].Value);
        }
        foreach (var st in a.Statements.Where(x => x.Kind is "dml" || x.Kind is "dql"))
        {
            string t = Clean(st.Target);
            if (t.Length == 0) continue;
            // ① 表在本条之后才建
            if (createSeq.TryGetValue(t, out var cs) && cs > st.Seq)
                a.Issues.Add(new SqlIssue(st.Seq, "error",
                    $"第 {st.Seq} 条先对表 {t} 做了 {st.Type}，但建表在第 {cs} 条：执行到这条时表还不存在（1146），请把建表移到前面"));
            // ② 用到的列在本条之后才新增
            foreach (var kv in addColSeq.Where(x => x.Key.StartsWith(t + ".", StringComparison.OrdinalIgnoreCase)))
            {
                string col = kv.Value.Col;
                if (kv.Value.Seq <= st.Seq) continue;      // 先加列后使用 = 正常
                if (!System.Text.RegularExpressions.Regex.IsMatch(st.Text ?? "",
                        @"\b" + System.Text.RegularExpressions.Regex.Escape(col) + @"\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                a.Issues.Add(new SqlIssue(st.Seq, "error",
                    $"字段「{col}」在第 {kv.Value.Seq} 条才新增，而第 {st.Seq} 条已经用到它：执行会报 1054 Unknown column，请把加字段的 ALTER 移到前面"));
            }
            // ③ 先写后删
            if (dropSeq.TryGetValue(t, out var ds) && ds > st.Seq && st.Type != "SELECT")
                a.Issues.Add(new SqlIssue(st.Seq, "warn",
                    $"第 {st.Seq} 条先对表 {t} 写入/更新，第 {ds} 条又 DROP 了这张表：写入的数据随后会被删掉，确认是否应先备份或调换顺序"));
            if (truncSeq.TryGetValue(t, out var ts) && ts > st.Seq && st.Type != "SELECT")
                a.Issues.Add(new SqlIssue(st.Seq, "warn",
                    $"第 {st.Seq} 条先对表 {t} 写入/更新，第 {ts} 条又 TRUNCATE 了这张表：数据会被清空，确认顺序是否写反"));
        }
    }

    static string Clean(string? t) => (t ?? "").Replace("`", "").Trim();

    static void CrossCheck(SqlAnalysis a)
    {
        var created = new Dictionary<string, (HashSet<string> Cols, bool IfNotExists)>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in a.Statements)
        {
            if (!st.Type.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase)) continue;
            var m = System.Text.RegularExpressions.Regex.Match(st.Text,
                @"create\s+(?:temporary\s+)?table\s+(if\s+not\s+exists\s+)?`?([\w$.]+)`?\s*\(([\s\S]*)\)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            string tbl = m.Groups[2].Value.Split('.').Last().Trim('`');
            string body = m.Groups[3].Value;
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int depth = 0; var cur = new StringBuilder();
            foreach (char c in body)
            {
                if (c == '(') depth++;
                if (c == ')') depth--;
                if (c == ',' && depth == 0) { AddCol(cols, cur.ToString()); cur.Clear(); continue; }
                cur.Append(c);
            }
            AddCol(cols, cur.ToString());
            created[tbl] = (cols, m.Groups[1].Success);
        }
        if (created.Count == 0) return;
        foreach (var st in a.Statements)
        {
            if (!st.Type.StartsWith("ALTER TABLE", StringComparison.OrdinalIgnoreCase)) continue;
            string tbl = (st.Target ?? "").Trim('`');
            if (!created.TryGetValue(tbl, out var info)) continue;
            var mm = System.Text.RegularExpressions.Regex.Matches(st.Text,
                @"(?:primary\s+key|unique(?:\s+(?:key|index))?|index|key)\s*[\w`]*\s*\(([^)]*)\)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            foreach (System.Text.RegularExpressions.Match m in mm)
            {
                foreach (var raw in m.Groups[1].Value.Split(','))
                {
                    string col = raw.Trim().Trim('`');
                    int sp = col.IndexOf(' ');
                    if (sp > 0) col = col.Substring(0, sp).Trim('`');
                    if (col.Length == 0) continue;
                    if (info.Cols.Contains(col)) continue;
                    a.Issues.Add(new SqlIssue(st.Seq, info.IfNotExists ? "warn" : "error",
                        $"第 {st.Seq} 条：主键/索引用到字段 {col}，但本脚本对 {tbl} 的建表语句里没有这个字段" +
                        (info.IfNotExists ? "（表若已存在且已有该列，可忽略）" : "，执行会报 1072 Key column doesn't exist")));
                }
            }
        }
    }

    /// <summary>从一段列定义里取第一列的名字（跳过 constraint/primary/unique/key/index/foreign/check）。</summary>
    static void AddCol(HashSet<string> cols, string def)
    {
        string t = def.Trim().TrimStart('(').Trim();
        if (t.Length == 0) return;
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^`?([A-Za-z_][\w$]*)`?");
        if (!m.Success) return;
        string name = m.Groups[1].Value;
        var kw = new[] { "constraint", "primary", "unique", "key", "index", "foreign", "check", "fulltext", "spatial" };
        if (kw.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        cols.Add(name);
    }

    /// <summary>合法的 MySQL 语句起始关键字（宁多勿少，避免误报）。</summary>
    static readonly HashSet<string> StmtStarters = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "insert", "update", "delete", "replace", "merge", "create", "alter", "drop", "truncate",
        "rename", "grant", "revoke", "set", "use", "show", "desc", "describe", "explain", "analyze", "optimize",
        "repair", "check", "checksum", "commit", "rollback", "savepoint", "start", "begin", "call", "do", "with",
        "prepare", "execute", "deallocate", "kill", "lock", "unlock", "flush", "reset", "purge", "load", "handler",
        "help", "xa", "install", "uninstall", "change", "cache", "clone", "import", "values", "table", "if", "delimiter"
    };

    public static SqlAnalysis Analyze(string sql)
    {
        var a = new SqlAnalysis { Statements = Split(sql) };
        int ddl = a.Statements.Count(s => s.IsDdl);
        int dml = a.Statements.Count(s => s.IsDml);
        int dcl = a.Statements.Count(s => s.Kind == "dcl");
        a.ChangeType = dcl > 0 ? "dcl" : ddl > 0 && dml > 0 ? "mixed" : ddl > 0 ? "ddl" : dml > 0 ? "dml"
            : a.Statements.All(s => s.Kind == "dql" || s.Kind == "tcl") ? "dql" : "other";
        var flags = a.Statements.SelectMany(s => s.Flags).Distinct().ToList();
        a.Risk = dcl > 0 || flags.Any(f => f.Contains("drop database") || f.Contains("drop schema") || f.Contains("grant")
                    || f.Contains("revoke") || f.Contains("truncate") || f.Contains("drop table") || f.Contains("where（全表"))
            ? "high"
            : ddl > 0 || flags.Count > 0 ? "medium" : "low";
        if (a.Statements.Count == 0) a.Warnings.Add("脚本中没有可执行语句");
        // 条数 × 库数 = 网络往返次数（实测单次往返 ~44ms）；DDL 重建型语句每条还可能几秒，先给个量级提醒
        if (a.Statements.Count > 200)
            a.Warnings.Add($"脚本共 {a.Statements.Count} 条语句：执行是「每库逐条」的，往返次数 = {a.Statements.Count} × 目标库数" +
                           $"（单次往返实测 ~44ms）——16 个库就是 {a.Statements.Count * 16} 次往返、仅网络耗时约 {a.Statements.Count * 16 * 44 / 1000.0 / 60:F1} 分钟，" +
                           "大表 DDL 还要另算整表重建。建议拆成多张单子分批执行。");
        foreach (var s in a.Statements.Where(s => s.Flags.Count > 0))
        {
            // 风险提示：翻成人话，别直接甩 "drop table" 这种原始标记，否则会被当成“错误”
            var cn = s.Flags.Select(FlagCn).Distinct().ToList();
            a.Warnings.Add($"第 {s.Seq} 条（{s.Type}）风险提示（不影响提交）：{string.Join("；", cn)}");
        }
        if (ddl > 0) a.Warnings.Add($"脚本含 {ddl} 条 DDL：MySQL 中 DDL 会隐式提交，无法整体回滚，执行前请务必备份/确认");
        a.Issues = SyntaxCheck(sql);
        CrossCheck(a);
        OrderingCheck(a);
        return a;
    }

    /// <summary>Check a script against an environment's policy. Returns the list of blocking reasons.</summary>
    /// <summary>风险标记 → 人话（只用于提示，不参与拦截判断）。</summary>
    public static string FlagCn(string flag)
    {
        string f = (flag ?? "").ToLowerInvariant();
        if (f.Contains("drop table")) return "删表操作：会清空整表数据，DDL 隐式提交后无法回滚";
        if (f.Contains("truncate")) return "TRUNCATE：清空整表，无法回滚";
        if (f.Contains("drop")) return "删除对象（索引/字段/库表），不可回滚";
        if (f.Contains("where")) return "UPDATE/DELETE 没有 WHERE：会对全表数据生效";
        if (f.Contains("grant") || f.Contains("revoke")) return "权限变更语句";
        if (f.Contains("create user")) return "创建用户";
        if (f.Contains("rename")) return "RENAME：改表名，影响依赖对象";
        if (f.Contains("ddl")) return "含 DDL：MySQL 中 DDL 会隐式提交，无法整体回滚";
        return flag;
    }

    public static List<string> CheckPolicy(SqlAnalysis a, bool allowDdl, bool allowDml, string? forbidPatterns)
    {
        var block = new List<string>();
        if (!allowDdl && a.Statements.Any(s => s.IsDdl)) block.Add("该环境不允许 DDL（建表/改表/删表）");
        if (!allowDml && a.Statements.Any(s => s.IsDml)) block.Add("该环境不允许 DML（增删改数据）");
        if (a.Statements.Any(s => s.Kind == "dcl")) block.Add("该环境不允许权限类语句（grant/revoke/create user 等）");
        // 审核库保护：变更脚本不得触碰本插件的审核表（否则审计链会被自己删掉）
        var auditTables = new[] { "scr_user", "scr_env", "scr_request", "scr_action", "scr_exec_log", "scr_audit" };
        foreach (var s in a.Statements)
        {
            string lower = s.Text.ToLowerInvariant();
            if (auditTables.Any(t => lower.Contains(t)) &&
                (s.IsDdl || lower.Contains("delete") || lower.Contains("update") || lower.Contains("truncate")))
                block.Add($"脚本触碰了审核库自身的表（{auditTables.First(t => lower.Contains(t))}），已拒绝：审计记录不允许被变更脚本修改");
        }
        if (!string.IsNullOrWhiteSpace(forbidPatterns))
        {
            foreach (var raw in forbidPatterns.Split(new[] { ';', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string pat = raw.Trim();
                if (pat.Length == 0) continue;
                if (a.Statements.Any(s => s.Text.Contains(pat, StringComparison.OrdinalIgnoreCase)))
                    block.Add($"命中环境禁止规则：{pat}");
            }
        }
        return block;
    }

    public static string Sha256(string text)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>
    /// UTF-8 字节数。审核库的 sql_text / rollback_sql 是 text 列，MySQL 的 text 上限是 65535 **字节**（不是字符），
    /// 中文一个字 3 字节 —— 判断“脚本能提交多少”必须按字节算。
    /// </summary>
    public static int Utf8Bytes(string? text) => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);
}
