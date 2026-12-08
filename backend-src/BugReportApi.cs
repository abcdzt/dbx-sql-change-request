using System.Text;
using System.Text.RegularExpressions;

namespace SqlChangeRequest;

public sealed partial class Service
{
    /// <summary>
    /// 生成缺陷分析报告（HTML）：按时间段 + 测试场景 + 项目 + 所属系统过滤，
    /// 逐条做 D1~X6 定性（关键词规则 + 缺陷类型先验），按状态分组输出完整清单。
    /// </summary>
    public object BugReport(Session s, string from, string to, List<string>? scenarios, List<string>? projects,
        List<string>? systems, bool fetchDetail, string path, int maxDetail)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DateTime df, dt;
        bool hasFrom = DateTime.TryParse(from, out df);
        bool hasTo = DateTime.TryParse(to, out dt);
        if (hasFrom && hasTo && dt < df) { var t0 = df; df = dt; dt = t0; }

        var ps = new List<(string, object?)>();
        var where = new StringBuilder(" where 1=1");
        if (hasFrom) { where.Append(" and d.created_at_src >= @f"); ps.Add(("@f", df.ToString("yyyy-MM-dd") + " 00:00:00")); }
        if (hasTo) { where.Append(" and d.created_at_src <= @t"); ps.Add(("@t", dt.ToString("yyyy-MM-dd") + " 23:59:59")); }
        var scn = (scenarios ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var proj = (projects ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var sys = (systems ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (scn.Count > 0)
        {
            where.Append(" and s.name in (" + string.Join(",", scn.Select((_, i) => "@sn" + i)) + ")");
            for (int i = 0; i < scn.Count; i++) ps.Add(("@sn" + i, scn[i]));
        }
        if (proj.Count > 0)
        {
            where.Append(" and p.name in (" + string.Join(",", proj.Select((_, i) => "@pj" + i)) + ")");
            for (int i = 0; i < proj.Count; i++) ps.Add(("@pj" + i, proj[i]));
        }
        if (sys.Count > 0)
        {
            where.Append(" and d.belong_system in (" + string.Join(",", sys.Select((_, i) => "@sy" + i)) + ")");
            for (int i = 0; i < sys.Count; i++) ps.Add(("@sy" + i, sys[i]));
        }

        using var cn = Store.Open();
        var raw = AuditStore.Query(cn,
            "select d.*, coalesce(p.name,'') as pname, coalesce(s.name,'') as sname " +
            "from bug_defect d left join bug_project p on d.project_id=p.id left join bug_scenario s on d.scenario_id=s.id" +
            where + " order by d.status, d.created_at_src desc limit 5000", ps.ToArray());

        var labels = BugLabels(cn);
        var norm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in labels)
        {
            int i = kv.Key.IndexOf('|');
            if (i > 0) norm[kv.Key.Substring(0, i) + ":" + kv.Key.Substring(i + 1)] = kv.Value;
        }

        var cfg = BugLoadPullCfg(cn);
        string tpl = string.IsNullOrWhiteSpace(cfg.DetailUrl) ? BugDefaultDetailUrl(cfg.BaseUrl) : cfg.DetailUrl;
        var rows = new List<BugReportRow>();
        int fetchOk = 0, fetchFail = 0, fetchCap = maxDetail > 0 ? maxDetail : 200;
        using var http = fetchDetail ? BugHttpClient(20) : null;

        foreach (var r in raw)
        {
            string typeCode = AuditStore.S(r, "bug_type");
            var row = new BugReportRow
            {
                Id = AuditStore.S(r, "id"),
                No = AuditStore.S(r, "bug_no"),
                Title = AuditStore.S(r, "title"),
                Project = AuditStore.S(r, "pname"),
                Scenario = AuditStore.S(r, "sname"),
                System = AuditStore.S(r, "belong_system"),
                FoundSystem = AuditStore.S(r, "found_system"),
                TypeCode = typeCode,
                TypeLabel = norm.TryGetValue("type:" + typeCode, out var tl) ? tl : typeCode,
                Status = AuditStore.S(r, "status"),
                Severity = AuditStore.S(r, "severity"),
                Handler = AuditStore.S(r, "handler"),
                CreatedAt = AuditStore.S(r, "created_at_src"),
                UpdatedAt = AuditStore.S(r, "updated_at_src"),
                Desc = AuditStore.S(r, "description"),
                Solution = AuditStore.S(r, "solution"),
                CloseNote = AuditStore.S(r, "close_note"),
                LocalNote = AuditStore.S(r, "local_note"),
                SrcId = AuditStore.S(r, "src_id"),
            };
            row.StatusLabel = norm.TryGetValue("status:" + row.Status, out var sl) ? sl : row.Status;
            row.SeverityLabel = norm.TryGetValue("severity:" + row.Severity, out var vl) ? vl : row.Severity;
            row.Verdict = BugClassify(row.Title, row.Desc + " " + row.LocalNote, row.Solution + " " + row.CloseNote, typeCode,
                AuditStore.S(r, "manual_verdict"), AuditStore.S(r, "manual_verdict_note"));
            row.DetailUrl = tpl.Replace("{base}", cfg.BaseUrl.TrimEnd('/'))
                               .Replace("{bugId}", Uri.EscapeDataString(row.SrcId))
                               .Replace("{bugNo}", Uri.EscapeDataString(row.No));
            if (fetchDetail && http != null && fetchOk + fetchFail < fetchCap && row.SrcId.Length > 0)
            {
                try { row.Fetched = BugFetchDetailText(http, row.DetailUrl, cfg.BearerToken); fetchOk++; }
                catch (Exception ex) { fetchFail++; BugLog("report detail fail " + row.No + ": " + ex.Message.Split('\n')[0]); }
            }
            rows.Add(row);
        }

        string filterText = (hasFrom || hasTo ? "时间段 " + (hasFrom ? df.ToString("yyyy-MM-dd") : "最早") + " ~ " + (hasTo ? dt.ToString("yyyy-MM-dd") : "今天") : "时间段 不限")
            + "；测试场景 " + (scn.Count > 0 ? string.Join("、", scn) : "全部")
            + "；项目 " + (proj.Count > 0 ? string.Join("、", proj) : "全部")
            + "；所属系统 " + (sys.Count > 0 ? string.Join("、", sys) : "全部")
            + "；详情抓取 " + (fetchDetail ? "开（成功 " + fetchOk + " / 失败 " + fetchFail + "）" : "关");

        string html = BugReportHtml("缺陷分析报告", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), filterText, rows, norm);
        string target = (path ?? "").Trim();
        string name = "缺陷分析报告_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".html";
        if (target.Length == 0) target = Path.Combine(Store.PluginDir, "bug-reports", name);
        else if (Directory.Exists(target) || target.EndsWith("\\") || target.EndsWith("/")) target = Path.Combine(target, name);
        else if (!Path.HasExtension(target)) target = Path.Combine(target, name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "\ufeff" + html, new UTF8Encoding(false));
        Audit(cn, s.User.Username, "bugReport", filterText, target + " | " + rows.Count + " 条");

        var byStatus = rows.GroupBy(r => r.StatusLabel.Length > 0 ? r.StatusLabel : "未填写")
            .OrderByDescending(g => g.Count()).Select(g => new { name = g.Key, count = g.Count() }).ToList();
        var byVerdict = rows.GroupBy(r => r.Verdict.Code).OrderByDescending(g => g.Count())
            .Select(g => new { code = g.Key, name = g.First().Verdict.Label, count = g.Count() }).ToList();
        return new
        {
            path = target, rows = rows.Count, bytes = new FileInfo(target).Length,
            ms = sw.ElapsedMilliseconds, fetchOk, fetchFail,
            byStatus, byVerdict,
            filter = filterText,
        };
    }

    /// <summary>抓一条缺陷详情页/接口，去掉 HTML 标签留正文（失败抛异常，由调用方累计）。</summary>
    string BugFetchDetailText(System.Net.Http.HttpClient http, string url, string token)
    {
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            req.Headers.TryAddWithoutValidation("Cookie", "Admin-Token=" + token);
        }
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/json,*/*");
        using var res = http.Send(req);
        string text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException("HTTP " + (int)res.StatusCode);
        // JSON（接口详情）直接取字符串值；HTML 去标签
        if (text.TrimStart().StartsWith("{"))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                return Clip(text, 6000);
            }
            catch { }
        }
        text = Regex.Replace(text, "<script[\\s\\S]*?</script>", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<style[\\s\\S]*?</style>", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", "\n");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, "[ \\t\\r]+", " ");
        text = Regex.Replace(text, "\\n{2,}", "\n").Trim();
        return Clip(text, 6000);
    }
}
