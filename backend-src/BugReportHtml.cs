using System.Text;

namespace SqlChangeRequest;

public sealed partial class Service
{
    internal sealed class BugReportRow
    {
        public string Id = "", No = "", Title = "", Project = "", Scenario = "", System = "", FoundSystem = "";
        public string TypeCode = "", TypeLabel = "", Status = "", StatusLabel = "", Severity = "", SeverityLabel = "";
        public string Handler = "", CreatedAt = "", UpdatedAt = "", Desc = "", Solution = "", CloseNote = "";
        public string DetailUrl = "", SrcId = "", LocalNote = "";
        public string Fetched = "";
        public BugVerdict Verdict = new();
    }

    static string H(string? s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>生成完整的 HTML 报告（自包含，无外部资源，可打印/转发）。</summary>
    internal static string BugReportHtml(string title, string generatedAt, string filterText,
        List<BugReportRow> rows, Dictionary<string, string> labels)
    {
        var sb = new StringBuilder(1 << 18);
        string[] statusOrder = { "10701", "10702", "10703", "10704", "10705", "10706", "10707", "10708" };
        string[] statusFallback = { "待确认", "待解决", "待复测", "已拒绝", "重新打开", "已关闭", "已延期", "已废弃" };
        string SL(string code, int i) => labels.TryGetValue("status:" + code, out var v) && v.Length > 0 ? v : statusFallback[i];

        int total = rows.Count;
        var byStatus = rows.GroupBy(r => r.Status ?? "").ToDictionary(g => g.Key, g => g.Count());
        var byVerdict = rows.GroupBy(r => r.Verdict.Code).ToDictionary(g => g.Key, g => g.Count());
        var byProject = rows.GroupBy(r => string.IsNullOrWhiteSpace(r.Project) ? "(未指定项目)" : r.Project)
            .OrderByDescending(g => g.Count()).Take(30).ToList();
        var bySystem = rows.GroupBy(r => string.IsNullOrWhiteSpace(r.System) ? "(未指定系统)" : r.System)
            .OrderByDescending(g => g.Count()).Take(30).ToList();
        var byScen = rows.GroupBy(r => string.IsNullOrWhiteSpace(r.Scenario) ? "(未指定场景)" : r.Scenario)
            .OrderByDescending(g => g.Count()).Take(30).ToList();

        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>").Append(H(title)).Append("</title><style>")
          .Append("*{box-sizing:border-box}body{font:14px/1.7 -apple-system,'Segoe UI','Microsoft YaHei',sans-serif;color:#1f2328;margin:0;padding:28px 32px;background:#fff}")
          .Append("h1{font-size:24px;margin:0 0 6px}h2{font-size:17px;margin:26px 0 10px;padding-left:8px;border-left:4px solid #2563eb}h3{font-size:15px;margin:18px 0 8px}")
          .Append(".meta{color:#57606a;font-size:12.5px;margin-bottom:16px}.kpis{display:flex;gap:12px;flex-wrap:wrap;margin:14px 0}")
          .Append(".kpi{flex:1 1 150px;border:1px solid #d0d7de;border-radius:8px;padding:10px 14px}.kpi b{display:block;font-size:22px}")
          .Append("table{border-collapse:collapse;width:100%;margin:8px 0 14px;font-size:12.5px}th,td{border:1px solid #d0d7de;padding:5px 7px;vertical-align:top}")
          .Append("th{background:#f6f8fa;text-align:left;white-space:nowrap}td.mono,.mono{font-family:Consolas,monospace;font-size:12px}")
          .Append("tr:nth-child(even) td{background:#fafbfc}.tag{display:inline-block;padding:0 6px;border-radius:9px;background:#eef2ff;color:#3730a3;font-size:11.5px}")
          .Append(".tag.d{background:#fff1f0;color:#a8071a}.tag.r{background:#fffbe6;color:#ad6800}.tag.x{background:#f6ffed;color:#237804}")
          .Append("details{border:1px solid #d0d7de;border-radius:8px;padding:8px 12px;margin:8px 0}summary{cursor:pointer;font-weight:600}")
          .Append(".kv{display:grid;grid-template-columns:110px 1fr;gap:2px 10px;font-size:12.5px;margin-top:8px}.kv .k{color:#57606a}")
          .Append("pre{white-space:pre-wrap;word-break:break-word;background:#f6f8fa;padding:8px 10px;border-radius:6px;font-size:12px;margin:6px 0}")
          .Append("@media print{body{padding:0}details{break-inside:avoid}h2{break-after:avoid}}")
          .Append("</style></head><body>");

        sb.Append("<h1>").Append(H(title)).Append("</h1><div class=\"meta\">生成时间：").Append(H(generatedAt))
          .Append("　|　过滤条件：").Append(H(filterText)).Append("</div>");

        sb.Append("<div class=\"kpis\">")
          .Append(Kpi("缺陷总数", total)).Append(Kpi("覆盖项目", byProject.Count)).Append(Kpi("覆盖系统", bySystem.Count))
          .Append(Kpi("定性类别", byVerdict.Count)).Append(Kpi("未关闭", rows.Count(r => r.Status != "10706" && r.Status != "10708" && r.Status != "10704")));
        sb.Append("</div>");

        // 一、状态分布
        sb.Append("<h2>一、按状态分布</h2><table><thead><tr><th>状态</th><th>数量</th><th>占比</th></tr></thead><tbody>");
        for (int i = 0; i < statusOrder.Length; i++)
        {
            int c = byStatus.TryGetValue(statusOrder[i], out var v) ? v : 0;
            sb.Append("<tr><td>").Append(H(SL(statusOrder[i], i))).Append(" <span class=\"mono\">").Append(statusOrder[i]).Append("</span></td><td>")
              .Append(c).Append("</td><td>").Append(Pct(c, total)).Append("</td></tr>");
        }
        var otherStatus = byStatus.Where(kv => !statusOrder.Contains(kv.Key) && kv.Key != "").ToList();
        foreach (var kv in otherStatus.OrderByDescending(x => x.Value))
            sb.Append("<tr><td>").Append(H(labels.TryGetValue("status:" + kv.Key, out var l0) ? l0 : kv.Key)).Append("</td><td>").Append(kv.Value)
              .Append("</td><td>").Append(Pct(kv.Value, total)).Append("</td></tr>");
        if (byStatus.TryGetValue("", out var emptyCnt) && emptyCnt > 0)
            sb.Append("<tr><td>未填写状态</td><td>").Append(emptyCnt).Append("</td><td>").Append(Pct(emptyCnt, total)).Append("</td></tr>");
        sb.Append("</tbody><tfoot><tr><th>合计</th><th>").Append(total).Append("</th><th>100%</th></tr></tfoot></table>");

        // 二、定性分布
        sb.Append("<h2>二、按定性（D1~X6）分布</h2><table><thead><tr><th>编码</th><th>分类</th><th>数量</th><th>占比</th></tr></thead><tbody>");
        foreach (var rule in BugVerdictRules)
        {
            int c = byVerdict.TryGetValue(rule.Code, out var v) ? v : 0;
            if (c == 0) continue;
            sb.Append("<tr><td class=\"mono\">").Append(rule.Code).Append("</td><td>").Append(H(rule.Label)).Append("</td><td>")
              .Append(c).Append("</td><td>").Append(Pct(c, total)).Append("</td></tr>");
        }
        sb.Append("</tbody><tfoot><tr><th colspan=\"2\">合计</th><th>").Append(total).Append("</th><th>100%</th></tr></tfoot></table>");

        // 三、项目 / 系统 / 场景
        sb.Append("<h2>三、按项目 / 所属系统 / 测试场景</h2>");
        sb.Append(DimTable("项目", byProject, total));
        sb.Append(DimTable("所属系统", bySystem, total));
        sb.Append(DimTable("测试场景", byScen, total));

        // 四、清单（按状态）
        sb.Append("<h2>四、缺陷清单（按状态分组）</h2>");
        foreach (var code in statusOrder)
        {
            var list = rows.Where(r => (r.Status ?? "") == code).OrderByDescending(r => r.CreatedAt).ToList();
            if (list.Count == 0) continue;
            int idx = Array.IndexOf(statusOrder, code);
            sb.Append("<h3>").Append(H(SL(code, idx))).Append("（").Append(list.Count).Append("）</h3>");
            sb.Append("<table><thead><tr><th>#</th><th>缺陷编号</th><th>标题</th><th>项目</th><th>所属系统</th><th>处理人</th><th>等级</th><th>提交时间</th><th>定性</th><th>判定依据</th></tr></thead><tbody>");
            int n = 0;
            foreach (var r in list)
            {
                n++;
                sb.Append("<tr><td>").Append(n).Append("</td><td class=\"mono\">").Append(LinkOrText(r)).Append("</td><td>")
                  .Append(H(Clip(r.Title, 80))).Append("</td><td>").Append(H(Clip(r.Project, 30))).Append("</td><td>")
                  .Append(H(Clip(r.System, 24))).Append("</td><td>").Append(H(r.Handler)).Append("</td><td>")
                  .Append(H(r.SeverityLabel)).Append("</td><td class=\"mono\">").Append(H(r.CreatedAt)).Append("</td><td>")
                  .Append(Tag(r.Verdict)).Append("</td><td>").Append(H(Clip(r.Verdict.Basis, 90))).Append("</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        // 五、明细
        sb.Append("<h2>五、缺陷明细与定性依据</h2>");
        int k = 0;
        foreach (var code in statusOrder.Concat(rows.Select(r => r.Status ?? "").Where(s => !statusOrder.Contains(s)).Distinct()))
        {
            foreach (var r in rows.Where(x => (x.Status ?? "") == code).OrderByDescending(x => x.CreatedAt))
            {
                k++;
                sb.Append("<details><summary>").Append(k).Append(". ").Append(H(r.No)).Append(" · ").Append(H(Clip(r.Title, 90)))
                  .Append("　").Append(Tag(r.Verdict)).Append("</summary>")
                  .Append("<div class=\"kv\">")
                  .Append("<div class=\"k\">项目</div><div>").Append(H(r.Project)).Append("</div>")
                  .Append("<div class=\"k\">所属系统</div><div>").Append(H(r.System)).Append("　<span class=\"mono\">发现系统：").Append(H(r.FoundSystem)).Append("</span></div>")
                  .Append("<div class=\"k\">场景</div><div>").Append(H(r.Scenario)).Append("</div>")
                  .Append("<div class=\"k\">类型 / 等级</div><div>").Append(H(r.TypeLabel)).Append(" / ").Append(H(r.SeverityLabel)).Append("</div>")
                  .Append("<div class=\"k\">状态 / 处理人</div><div>").Append(H(r.StatusLabel)).Append(" / ").Append(H(r.Handler)).Append("</div>")
                  .Append("<div class=\"k\">提交 / 更新</div><div class=\"mono\">").Append(H(r.CreatedAt)).Append(" → ").Append(H(r.UpdatedAt)).Append("</div>")
                  .Append("<div class=\"k\">定性</div><div>").Append(Tag(r.Verdict)).Append("　").Append(H(r.Verdict.Basis)).Append("</div>")
                  .Append("<div class=\"k\">判定要点</div><div>").Append(H(r.Verdict.Rule)).Append("</div>")
                  .Append("<div class=\"k\">详情链接</div><div class=\"mono\">").Append(LinkOrText(r)).Append("</div>")
                  .Append("</div>");
                if (!string.IsNullOrWhiteSpace(r.Desc)) sb.Append("<div><b>缺陷描述</b><pre>").Append(H(Clip(r.Desc, 4000))).Append("</pre></div>");
                if (!string.IsNullOrWhiteSpace(r.Solution)) sb.Append("<div><b>解决方案</b><pre>").Append(H(Clip(r.Solution, 2000))).Append("</pre></div>");
                if (!string.IsNullOrWhiteSpace(r.CloseNote)) sb.Append("<div><b>结项说明</b><pre>").Append(H(Clip(r.CloseNote, 2000))).Append("</pre></div>");
                if (!string.IsNullOrWhiteSpace(r.Fetched)) sb.Append("<div><b>平台详情（抓取）</b><pre>").Append(H(Clip(r.Fetched, 6000))).Append("</pre></div>");
                sb.Append("</details>");
            }
        }

        // 附录
        sb.Append("<h2>附录 A：定性规则（D1~X6）</h2><table><thead><tr><th>编码</th><th>分类</th><th>判定要点</th></tr></thead><tbody>");
        foreach (var rule in BugVerdictRules)
            sb.Append("<tr><td class=\"mono\">").Append(rule.Code).Append("</td><td>").Append(H(rule.Label)).Append("</td><td>")
              .Append(H(rule.Rule)).Append("</td></tr>");
        sb.Append("</tbody></table>");
        sb.Append("<h2>附录 B：统计口径</h2><p>数据源 <span class=\"mono\">bug_defect d</span>，左连接 <span class=\"mono\">bug_project p (d.project_id)</span>、<span class=\"mono\">bug_scenario s (d.scenario_id)</span>；")
          .Append("时间按 <span class=\"mono\">d.created_at_src</span>（缺陷提交时间）过滤；项目按 <span class=\"mono\">p.name</span>、所属系统按 <span class=\"mono\">d.belong_system</span>、场景按 <span class=\"mono\">s.name</span> 精确匹配，多选取并集、不同维度取交集（AND）。")
          .Append("定性优先采用已保存的人工定性及说明；未设置人工定性时采用关键词规则初判 + 缺陷类型先验。机器初判<b>不代表最终定责结论</b>，需人工复核（报告保留判定来源与依据供核对）。</p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    static string Kpi(string label, int v) => "<div class=\"kpi\"><span>" + H(label) + "</span><b>" + v + "</b></div>";

    static string Pct(int c, int total) => total <= 0 ? "0%" : (c * 100.0 / total).ToString("0.0") + "%";

    static string DimTable(string label, List<IGrouping<string, BugReportRow>> groups, int total)
    {
        var sb = new StringBuilder();
        sb.Append("<h3>").Append(H(label)).Append("</h3><table><thead><tr><th>").Append(H(label)).Append("</th><th>数量</th><th>占比</th></tr></thead><tbody>");
        foreach (var g in groups)
            sb.Append("<tr><td>").Append(H(Clip(g.Key, 60))).Append("</td><td>").Append(g.Count()).Append("</td><td>").Append(Pct(g.Count(), total)).Append("</td></tr>");
        if (groups.Count == 0) sb.Append("<tr><td colspan=\"3\">无数据</td></tr>");
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    static string Tag(BugVerdict v)
    {
        string cls = v.Code.StartsWith("D") ? "d" : v.Code.StartsWith("R") ? "r" : "x";
        return "<span class=\"tag " + cls + "\">" + H(v.Code + " " + v.Label + (v.Manual ? " · 人工定性" : " · 机器初判")) + "</span>";
    }

    static string LinkOrText(BugReportRow r)
    {
        if (!string.IsNullOrWhiteSpace(r.DetailUrl))
            return "<a href=\"" + H(r.DetailUrl) + "\" target=\"_blank\">" + H(r.No) + "</a>";
        return H(r.No);
    }
}
