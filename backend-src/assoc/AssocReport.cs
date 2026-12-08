using System.Text;

namespace SqlChangeRequest.Assoc;

/// <summary>
/// 关联调用分析的 HTML 报告（自包含、无外部资源，可直接双击打开 / 打印 / 转发）。
/// 结构：维度汇总 → 环境与库 → 调用方维度统计 → 全部明细（按调用方 Tab）→ 附录。
/// 明细表：Excel A~K 全列 → 各统计维度的成功/失败次数 → 命中环境 / 命中系统号，上方带 4 个筛选条件 + 关键字。
/// </summary>
public static class AssocReport
{
    /* ------------------------------- 样式 ------------------------------- */

    const string Css = """
*{box-sizing:border-box}
body{font:14px/1.7 -apple-system,'Segoe UI','Microsoft YaHei',sans-serif;color:#1f2328;margin:0;padding:26px 30px;background:#fff}
h1{font-size:23px;margin:0 0 6px}
h2{font-size:17px;margin:26px 0 10px;padding-left:8px;border-left:4px solid #2563eb}
h3{font-size:15px;margin:16px 0 8px}
.meta{color:#57606a;font-size:12.5px;margin-bottom:14px;line-height:1.9}
.kpis{display:flex;gap:12px;flex-wrap:wrap;margin:14px 0}
.kpi{flex:1 1 118px;border:1px solid #d0d7de;border-radius:8px;padding:10px 13px}
.kpi b{display:block;font-size:21px;font-variant-numeric:tabular-nums}
.kpi.g{border-color:#b7eb8f;background:#f6ffed}
.kpi.r{border-color:#ffccc7;background:#fff2f0}
.kpi.b{border-color:#bedbff;background:#f0f7ff}
table{border-collapse:collapse;width:100%;margin:8px 0 14px;font-size:12.5px}
th,td{border:1px solid #d0d7de;padding:5px 7px;vertical-align:top}
th{background:#f6f8fa;text-align:left;white-space:nowrap}
td.mono,.mono{font-family:Consolas,monospace;font-size:12px}
tr:nth-child(even) td{background:#fafbfc}
td.n{text-align:right;font-variant-numeric:tabular-nums}
.tag{display:inline-block;padding:0 7px;border-radius:9px;background:#eef2ff;color:#3730a3;font-size:11.5px}
.tag.ok{background:#f6ffed;color:#237804}
.tag.no{background:#fff1f0;color:#a8071a}
.tag.mid{background:#fffbe6;color:#ad6800}
.hint{color:#57606a;font-size:12.5px}
.warn{background:#fffbe6;border:1px solid #ffe58f;border-radius:6px;padding:8px 12px;margin:8px 0;font-size:12.5px}
.err{background:#fff2f0;border:1px solid #ffccc7;border-radius:6px;padding:8px 12px;margin:8px 0;font-size:12.5px}
.bar{display:flex;flex-wrap:wrap;gap:8px 14px;align-items:center;border:1px solid #d0d7de;border-radius:8px;padding:9px 12px;background:#f6f8fa;margin:10px 0;font-size:12.5px}
.bar label{display:inline-flex;align-items:center;gap:5px;color:#57606a;white-space:nowrap}
.bar input[type=search]{border:1px solid #d0d7de;border-radius:6px;padding:3px 7px;font:inherit;background:#fff;min-width:110px;max-width:170px}
.bar select{border:1px solid #d0d7de;border-radius:6px;padding:3px 6px;font:inherit;background:#fff;max-width:230px}
.bar button{border:1px solid #d0d7de;border-radius:6px;padding:3px 11px;background:#fff;font:inherit;cursor:pointer}
.bar button:hover{background:#eef2ff}
.tabs{display:flex;flex-wrap:wrap;gap:6px;max-height:132px;overflow:auto;padding:6px 0 8px;margin-bottom:8px;border-bottom:1px solid #d0d7de}
.tab{background:#fff;border:1px solid #d0d7de;border-radius:14px;padding:2px 11px;font:inherit;font-size:12.5px;color:#57606a;cursor:pointer;white-space:nowrap}
.tab:hover{background:#eef2ff;color:#3730a3}
.tab b{font-weight:600;color:#2563eb;margin-left:4px;font-variant-numeric:tabular-nums}
.tab.active{background:#2563eb;border-color:#2563eb;color:#fff}
.tab.active b{color:#fff}
.tab.zero{opacity:.45}
.tab-panel{overflow-x:auto}
tr.none td{color:#57606a;text-align:center;background:#fff}
@media print{
  body{padding:0;font-size:11px}
  .bar,.tabs{display:none!important}
  .tab-panel{display:block!important;overflow:visible;break-inside:auto}
  table{font-size:10.5px;page-break-inside:auto}
  tr{break-inside:avoid}
  h2{break-after:avoid}
  @page{size:A4 landscape;margin:10mm}
}
""";

    /* ------------------------------- 脚本 ------------------------------- */

    const string Script = """
(function () {
  var byId = function (id) { return document.getElementById(id); };
  var q = byId('q'), fst = byId('fst'), fout = byId('fout'), fin = byId('fin'),
      fcall = byId('fcaller'), cnt = byId('cnt'), tabsEl = byId('tabs'), rst = byId('rst');
  var tabs = Array.prototype.slice.call(document.querySelectorAll('.tab'));
  var panels = [];
  tabs.forEach(function (t) {
    var id = t.getAttribute('data-panel'), p = byId(id);
    if (!p) return;
    panels.push({ id: id, tab: t, panel: p, rows: Array.prototype.slice.call(p.querySelectorAll('tr.f')) });
  });
  function low(s) { return (s || '').toLowerCase(); }
  function statusOk(tr, st) {
    if (!st) return true;
    if (st === '仅失败') return tr.getAttribute('data-st') === '已调用(全失败)';
    return tr.getAttribute('data-k') === st;
  }
  function apply() {
    var kw = low(q && q.value), oc = low(fout && fout.value), ic = low(fin && fin.value),
        st = fst ? fst.value : '', who = fcall ? fcall.value : '';
    var shown = 0, all = 0;
    panels.forEach(function (o) {
      var n = 0;
      o.rows.forEach(function (tr) {
        var ok = (!kw || low(tr.getAttribute('data-t')).indexOf(kw) >= 0)
              && (!oc || low(tr.getAttribute('data-out')).indexOf(oc) >= 0)
              && (!ic || low(tr.getAttribute('data-in')).indexOf(ic) >= 0)
              && statusOk(tr, st);
        tr.style.display = ok ? '' : 'none';
        if (ok) n++;
      });
      shown += n; all += o.rows.length;
      var b = o.tab.querySelector('b');
      if (b) b.textContent = (n === o.rows.length ? String(n) : n + '/' + o.rows.length);
      o.tab.classList.toggle('zero', n === 0);
      o.tab.style.display = (!who || who === o.tab.getAttribute('data-caller')) ? '' : 'none';
      var ne = o.panel.querySelector('tr.none');
      if (ne) ne.style.display = n === 0 ? '' : 'none';
    });
    if (cnt) cnt.textContent = '显示 ' + shown + ' 行 / 共 ' + all + ' 行';
  }
  function activate(id) {
    panels.forEach(function (o) {
      o.panel.style.display = o.id === id ? '' : 'none';
      o.tab.classList.toggle('active', o.id === id);
    });
  }
  if (tabsEl) tabsEl.addEventListener('click', function (e) {
    var t = e.target && e.target.closest ? e.target.closest('.tab') : null;
    if (!t) return;
    activate(t.getAttribute('data-panel'));
    apply();
  });
  if (fcall) fcall.addEventListener('change', function () {
    var v = fcall.value;
    for (var i = 0; i < panels.length; i++) {
      if (!v || panels[i].tab.getAttribute('data-caller') === v) { activate(panels[i].id); break; }
    }
    apply();
  });
  [q, fout, fin].forEach(function (el) { if (el) el.addEventListener('input', apply); });
  if (fst) fst.addEventListener('change', apply);
  if (rst) rst.addEventListener('click', function () {
    [q, fout, fin].forEach(function (el) { if (el) el.value = ''; });
    if (fst) fst.value = '';
    if (fcall) fcall.value = '';
    if (panels.length) activate(panels[0].id);
    apply();
  });
  if (panels.length) activate(panels[0].id);
  apply();
})();
""";

    /* ------------------------------- 工具 ------------------------------- */

    static string H(string? s) => (s ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    static string N(long v) => v.ToString("n0");

    static string Pct(long part, long total)
        => total <= 0 ? "—" : (part * 100.0 / total).ToString("0.0") + "%";

    static string Ratio(double v) => v.ToString("0.0") + "%";

    static string SysName(string? s) => string.IsNullOrWhiteSpace(s) ? "(无系统号)" : s!.Trim();

    /// <summary>K 列「是否有报文调用」：是 / 否 / 无接口号。</summary>
    static string KFlag(AssocRowResult x)
        => x.Row.InCodes.Count == 0 ? "无接口号" : x.TotalAll > 0 ? "是" : "否";

    static string KCell(AssocRowResult x, string k) => k switch
    {
        "是" => "<span class=\"tag " + (x.TotalOk > 0 ? "ok" : "mid") + "\" title=\"" +
                (x.TotalOk > 0 ? "有成功调用" : "调用了但全部失败") + "\">是</span>",
        "否" => "<span class=\"tag no\">否</span>",
        _ => "<span class=\"tag\">无接口号</span>",
    };

    static string Tag(string status) => status switch
    {
        "全部调用" => "<span class=\"tag ok\">全部调用</span>",
        "部分调用" => "<span class=\"tag mid\">部分调用</span>",
        "已调用" => "<span class=\"tag ok\">已调用</span>",
        "已调用(全失败)" => "<span class=\"tag mid\">仅失败</span>",
        "无接口号" => "<span class=\"tag\">无接口号</span>",
        _ => "<span class=\"tag no\">未调用</span>",
    };

    /// <summary>关键字搜索用的整行文本（系统号 / 系统名 / 接口号 / 接口名 / 联系人）。</summary>
    static string Haystack(AssocRowResult x) => string.Join(" ",
        x.Row.SystemNo, x.Row.CallerSystem, x.Row.OutCode, x.Row.OutCodeShort, x.Row.OutName, x.Row.OutSystem,
        x.Row.InCodeText, x.Row.InCodeRaw, x.Row.InName, x.Row.InSystem, x.Row.Contact);

    /// <summary>调用方统计：优先用结果里的 Callers；老结果没算过就按明细兜底（历史累计优先）。</summary>
    static List<AssocCallerStat> CallersOf(AssocResult r)
    {
        if (r.Callers.Count > 0) return r.Callers;
        return r.Detail.Where(x => x.Row.SystemNo.Length > 0)
            .GroupBy(x => x.Row.SystemNo + "|" + x.Row.CallerSystem, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var codes = g.SelectMany(x => x.Row.InCodes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var called = g.Where(x => x.TotalAll > 0).SelectMany(x => x.Row.InCodes)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                long ok = 0, all = 0;
                foreach (var x in g)
                {
                    ok += x.EverAll > 0 ? x.EverOk : x.TotalOk;
                    all += x.EverAll > 0 ? x.EverAll : x.TotalAll;
                }
                return new AssocCallerStat
                {
                    SystemNo = g.First().Row.SystemNo,
                    CallerSystem = g.First().Row.CallerSystem,
                    Codes = codes.Count,
                    CalledCodes = called.Count(c => codes.Contains(c, StringComparer.OrdinalIgnoreCase)),
                    Ok = ok,
                    Fail = Math.Max(0, all - ok),
                };
            })
            .OrderByDescending(x => x.Codes).ThenBy(x => x.SystemNo, StringComparer.Ordinal)
            .ToList();
    }

    /* ------------------------------- 报告 ------------------------------- */

    public static string Build(AssocResult r, string? title = null)
    {
        string ttl = string.IsNullOrWhiteSpace(title) ? "关联调用分析报告" : title!;
        var sb = new StringBuilder(1 << 19);

        int calledRows = r.Detail.Count(x => x.Status == "已调用" || x.Status == "已调用(全失败)");
        int uncalledRows = r.Detail.Count(x => x.Status == "未调用");
        int noCodeRows = r.Detail.Count(x => x.Status == "无接口号");
        int failOnlyRows = r.Detail.Count(x => x.Status == "已调用(全失败)");

        // 接口口径：按 internal_service_code 去重，受所选统计维度影响（结果里已算好，这里只兜底）
        int codes = r.Codes, calledCodes = r.CalledCodes;
        if (codes <= 0 && r.Detail.Any(x => x.Row.InCodes.Count > 0))
        {
            var allCodes = r.Detail.SelectMany(x => x.Row.InCodes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            codes = allCodes.Count;
            calledCodes = r.Detail.Where(x => x.TotalAll > 0).SelectMany(x => x.Row.InCodes)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count(c => allCodes.Contains(c, StringComparer.OrdinalIgnoreCase));
        }
        int uncalledCodes = Math.Max(0, codes - calledCodes);

        var callers = CallersOf(r);
        var dims = r.PerDim;
        int cols = 11 + dims.Count * 2 + 2;

        // 全部明细按「ESB系统号 + 调用方系统名称」分 Tab
        var groups = r.Detail
            .GroupBy(x => SysName(x.Row.SystemNo) + "|" + x.Row.CallerSystem, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Key = g.Key,
                Sys = SysName(g.First().Row.SystemNo),
                Caller = g.First().Row.CallerSystem,
                Rows = g.OrderBy(x => x.Row.No).ToList(),
            })
            .ToList();

        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>").Append(H(ttl)).Append("</title><style>").Append(Css).Append("</style></head><body>");

        sb.Append("<h1>").Append(H(ttl)).Append("</h1><div class=\"meta\">")
          .Append("生成时间：").Append(H(r.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss")))
          .Append("　|　对照表：").Append(H(r.SourceName.Length > 0 ? r.SourceName : "（内置表）"))
          .Append("　|　工作表：").Append(H(r.SheetName))
          .Append("<br/>目标表：<span class=\"mono\">").Append(H(r.Table)).Append("</span>")
          .Append("　|　环境：").Append(H(r.EnvText.Length > 0 ? r.EnvText : "（无）"))
          .Append(r.AliasText.Length > 0 ? "　|　系统号别名：" + H(r.AliasText) : "")
          .Append("　|　统计维度：").Append(H(string.Join("、", dims.Select(d => d.Label))))
          .Append("　|　用时：").Append(H((r.Ms / 1000.0).ToString("0.0"))).Append("s")
          .Append("<br/>判定口径：目标表存在 <span class=\"mono\">start_system_id</span> = 对照表「ESB系统号」且 ")
          .Append("<span class=\"mono\">internal_service_code</span> = 对照表「迁入接口号」→ 该接口被调用过；")
          .Append("<span class=\"mono\">response_code='").Append(H(AssocAnalyzer.SuccessCode)).Append("'</span> 计成功，其余计失败。")
          .Append("<br/>接口口径：按 <span class=\"mono\">internal_service_code</span> 去重（受所选统计维度影响）；")
          .Append("「调用方维度统计」为历史累计，不受统计维度限制。</div>");

        /* KPI：已调用 / 未调用按 internal_service_code 去重 */
        sb.Append("<div class=\"kpis\">")
          .Append(Kpi("明细行数", N(r.Rows), "")).Append(Kpi("ESB系统号", N(r.Systems), ""))
          .Append(Kpi("迁入接口数(去重)", N(codes), "b"))
          .Append(Kpi("已调用接口", N(calledCodes), "g")).Append(Kpi("未调用接口", N(uncalledCodes), "r"))
          .Append(Kpi("已调用系统", N(r.CalledSystems), "g"))
          .Append(Kpi("成功调用次数", N(r.OkTotal), "g")).Append(Kpi("失败调用次数", N(r.FailTotal), "r"))
          .Append("</div>");

        if (r.Warnings.Count > 0)
        {
            sb.Append("<div class=\"warn\">");
            foreach (var w in r.Warnings) sb.Append("<div>· ").Append(H(w)).Append("</div>");
            sb.Append("</div>");
        }

        /* 一、统计维度 */
        sb.Append("<h2>一、统计维度汇总</h2><table><thead><tr><th>维度</th><th>成功（response_code=")
          .Append(H(AssocAnalyzer.SuccessCode)).Append("）</th><th>失败</th><th>合计</th><th>成功率</th></tr></thead><tbody>");
        foreach (var d in dims)
            sb.Append("<tr><td>").Append(H(d.Label)).Append("</td><td class=\"n\">").Append(N(d.Ok))
              .Append("</td><td class=\"n\">").Append(N(d.Fail)).Append("</td><td class=\"n\">").Append(N(d.Total))
              .Append("</td><td class=\"n\">").Append(Pct(d.Ok, d.Total)).Append("</td></tr>");
        sb.Append("<tr><td><b>合计</b></td><td class=\"n\"><b>").Append(N(r.OkTotal)).Append("</b></td><td class=\"n\"><b>")
          .Append(N(r.FailTotal)).Append("</b></td><td class=\"n\"><b>").Append(N(r.OkTotal + r.FailTotal))
          .Append("</b></td><td class=\"n\">").Append(Pct(r.OkTotal, r.OkTotal + r.FailTotal)).Append("</td></tr>");
        sb.Append("</tbody></table>");

        /* 二、环境 / 库 */
        sb.Append("<h2>二、按环境（库）</h2><table><thead><tr><th>环境</th><th>库数</th><th>命中系统号</th>");
        foreach (var d in dims) sb.Append("<th>").Append(H(d.Label)).Append("<br/>成功/失败</th>");
        sb.Append("<th>异常库</th></tr></thead><tbody>");
        foreach (var e in r.PerEnv)
        {
            sb.Append("<tr><td><b>").Append(H(e.Code)).Append("</b>").Append(e.Name.Length > 0 ? " " + H(e.Name) : "")
              .Append("</td><td class=\"n\">").Append(e.Dbs).Append("</td><td class=\"n\">").Append(e.HitSystems).Append("</td>");
            foreach (var d in e.Dims)
                sb.Append("<td class=\"n\">").Append(N(d.Ok)).Append(" / ").Append(N(d.Fail)).Append("</td>");
            if (e.Errors.Count == 0) sb.Append("<td class=\"hint\">—</td>");
            else
            {
                sb.Append("<td class=\"hint\">");
                foreach (var x in e.Errors.Take(12))
                    sb.Append("<div><span class=\"mono\">").Append(H(x.Db)).Append("</span>：").Append(H(x.Msg)).Append("</div>");
                if (e.Errors.Count > 12) sb.Append("<div>…共 ").Append(e.Errors.Count).Append(" 个库报错</div>");
                sb.Append("</td>");
            }
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table>");
        if (r.PerEnv.Any(e => e.HitSystemList.Count > 0))
        {
            sb.Append("<div class=\"hint\">各环境实际命中的系统号：");
            foreach (var e in r.PerEnv.Where(x => x.HitSystemList.Count > 0))
                sb.Append("<div><b>").Append(H(e.Code)).Append("</b>（").Append(e.HitSystemList.Count).Append("）：<span class=\"mono\">")
                  .Append(H(string.Join("、", e.HitSystemList))).Append("</span></div>");
            sb.Append("</div>");
        }

        /* 三、调用方维度统计（不受统计维度限制） */
        sb.Append("<h2>三、调用方维度统计（").Append(callers.Count).Append(" 个调用方）</h2>")
          .Append("<div class=\"hint\">按对照表「ESB系统号 + 调用方系统名称」归并，<b>接口数按「迁出接口号」去重</b>（一行一个待改造接口，不按迁入接口号去重）；")
          .Append("<b>不受统计维度限制（历史累计）</b>，与按所选维度统计的「已调用接口」口径不同。</div>");
        if (callers.Count == 0)
            sb.Append("<div class=\"hint\">（没有调用方数据：对照表里没有 ESB 系统号）</div>");
        else
        {
            sb.Append("<table><thead><tr><th>系统号</th><th>调用方名称</th><th>接口数</th><th>已调用接口</th>")
              .Append("<th>未调用接口</th><th>调用占比</th><th>废弃占比</th><th>保留占比</th><th>迁出占比</th>")
              .Append("<th>成功次数</th><th>失败次数</th><th>状态</th></tr></thead><tbody>");
            foreach (var c in callers)
            {
                string st = c.CalledCodes <= 0 ? "未调用" : c.CalledCodes >= c.Codes ? "全部调用" : "部分调用";
                sb.Append("<tr><td class=\"mono\">").Append(H(c.SystemNo)).Append("</td><td>").Append(H(c.CallerSystem))
                  .Append("</td><td class=\"n\">").Append(c.Codes).Append("</td><td class=\"n\">").Append(c.CalledCodes)
                  .Append("</td><td class=\"n\">").Append(c.UncalledCodes).Append("</td><td class=\"n\">").Append(Ratio(c.Ratio))
                  .Append("</td><td class=\"n\">").Append(Pct(c.Deprecated, c.Codes)).Append("</td><td class=\"n\">").Append(Pct(c.Retained, c.Codes))
                  .Append("</td><td class=\"n\">").Append(Pct(c.Migrated, c.Codes))
                  .Append("</td><td class=\"n\">").Append(N(c.Ok)).Append("</td><td class=\"n\">").Append(N(c.Fail))
                  .Append("</td><td>").Append(Tag(st)).Append("</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        /* 四、全部明细：筛选条 + 按调用方 Tab */
        sb.Append("<h2>四、全部明细（").Append(groups.Count).Append(" 个调用方 / ").Append(r.Detail.Count).Append(" 行）</h2>")
          .Append("<div class=\"hint\">已调用 ").Append(calledRows).Append(" 行（其中调用了但全部失败 ").Append(failOnlyRows)
          .Append(" 行）· 未调用 ").Append(uncalledRows).Append(" 行 · 无接口号 ").Append(noCodeRows)
          .Append(" 行。K 列「是否有报文调用」取值：是 / 否 / 无接口号。")
          .Append(noCodeRows > 0 ? "「无接口号」= 迁入接口号写的是说明文字（已作废 / 保留 / 实际未调用 …），没有可比对的接口号，未参与判定。" : "")
          .Append("筛选在下方表格内生效，切换 Tab 不会清空搜索条件。</div>");
        if (r.Detail.Count == 0) sb.Append("<div class=\"hint\">（没有明细行：对照表里没有可分析的接口数据）</div>");

        sb.Append("<div class=\"bar\">")
          .Append("<label>调用方<select id=\"fcaller\"><option value=\"\">全部调用方</option>");
        foreach (var g in groups)
            sb.Append("<option value=\"").Append(H(g.Key)).Append("\">")
              .Append(H(g.Sys + (g.Caller.Length > 0 ? " " + g.Caller : "")))
              .Append("（").Append(g.Rows.Count).Append(" 行）</option>");
        sb.Append("</select></label>")
          .Append("<label>迁出接口号<input id=\"fout\" type=\"search\" placeholder=\"包含匹配\" /></label>")
          .Append("<label>迁入接口号<input id=\"fin\" type=\"search\" placeholder=\"包含匹配\" /></label>")
          .Append("<label>是否调用<select id=\"fst\"><option value=\"\">全部</option><option value=\"是\">是</option>")
          .Append("<option value=\"否\">否</option><option value=\"仅失败\">仅失败</option><option value=\"无接口号\">无接口号</option></select></label>")
          .Append("<label>关键字<input id=\"q\" type=\"search\" placeholder=\"系统号 / 系统名 / 接口 / 联系人\" /></label>")
          .Append("<button type=\"button\" id=\"rst\">重置</button>")
          .Append("<span class=\"hint\" id=\"cnt\"></span></div>");

        sb.Append("<div class=\"tabs\" id=\"tabs\">");
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            string name = g.Sys + (g.Caller.Length > 0 ? " " + g.Caller : "");
            sb.Append("<button type=\"button\" class=\"tab").Append(i == 0 ? " active" : "")
              .Append("\" data-panel=\"p").Append(i).Append("\" data-caller=\"").Append(H(g.Key))
              .Append("\" title=\"").Append(H(name + "：" + g.Rows.Count + " 行")).Append("\">")
              .Append("<span class=\"mono\">").Append(H(g.Sys)).Append("</span>")
              .Append(g.Caller.Length > 0 ? " " + H(g.Caller) : "")
              .Append(" <b>").Append(g.Rows.Count).Append("</b></button>");
        }
        sb.Append("</div>");

        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            sb.Append("<div class=\"tab-panel\" id=\"p").Append(i).Append("\"").Append(i == 0 ? "" : " style=\"display:none\"")
              .Append("><table><thead><tr><th>ESB系统号</th><th>调用方系统名称</th><th>迁出接口号</th><th>迁出接口号简称</th>")
              .Append("<th>迁出接口名称</th><th>迁出系统名称</th><th>迁入接口号</th><th>迁入接口名称</th><th>迁入系统名称</th>")
              .Append("<th>接口联系人</th><th>是否有报文调用</th>");
            foreach (var d in dims)
                sb.Append("<th>").Append(H(d.Label)).Append("<br/>成功次数</th><th>").Append(H(d.Label)).Append("<br/>失败次数</th>");
            sb.Append("<th>命中环境</th><th>命中系统号</th></tr></thead><tbody>");

            foreach (var x in g.Rows)
            {
                string k = KFlag(x);
                sb.Append("<tr class=\"f\" data-st=\"").Append(H(x.Status)).Append("\" data-k=\"").Append(H(k))
                  .Append("\" data-out=\"").Append(H(x.Row.OutCode))
                  .Append("\" data-in=\"").Append(H((x.Row.InCodeText + " " + x.Row.InCodeRaw).Trim()))
                  .Append("\" data-t=\"").Append(H(Haystack(x))).Append("\">")
                  .Append("<td class=\"mono\">").Append(H(x.Row.SystemNo)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.CallerSystem)).Append("</td>")
                  .Append("<td class=\"mono\">").Append(H(x.Row.OutCode)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.OutCodeShort)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.OutName)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.OutSystem)).Append("</td>")
                  .Append("<td class=\"mono\">").Append(H(x.Row.InCodeText.Length > 0 ? x.Row.InCodeText : x.Row.InCodeRaw)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.InName)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.InSystem)).Append("</td>")
                  .Append("<td>").Append(H(x.Row.Contact)).Append("</td>")
                  .Append("<td>").Append(KCell(x, k)).Append("</td>");
                for (int d2 = 0; d2 < dims.Count; d2++)
                    sb.Append("<td class=\"n\">").Append(N(x.Ok[d2])).Append("</td><td class=\"n\">")
                      .Append(N(x.All[d2] - x.Ok[d2])).Append("</td>");
                sb.Append("<td class=\"mono\">").Append(H(x.Envs.Count > 0 ? string.Join("、", x.Envs) : "—")).Append("</td>")
                  .Append("<td class=\"mono\">").Append(H(x.Sids.Count > 0 ? string.Join("、", x.Sids) : "—")).Append("</td></tr>");
            }
            sb.Append("<tr class=\"none\" style=\"display:none\"><td colspan=\"").Append(cols)
              .Append("\">当前筛选条件下没有行</td></tr>");
            sb.Append("</tbody></table></div>");
        }

        /* 附录 */
        sb.Append("<h2>附录、各库探测结果</h2><table><thead><tr><th>环境</th><th>库</th><th>表</th><th>时间字段</th>")
          .Append("<th>时间列候选</th><th>聚合分组数</th><th>说明/错误</th></tr></thead><tbody>");
        foreach (var pb in r.Probes)
            sb.Append("<tr><td>").Append(H(pb.EnvCode)).Append("</td><td class=\"mono\">").Append(H(pb.DbName))
              .Append("</td><td>").Append(pb.TableFound ? "有" : "无").Append("</td><td class=\"mono\">")
              .Append(H(pb.TimeColumn.Length > 0 ? pb.TimeColumn : "—")).Append("</td><td class=\"hint\">")
              .Append(H(string.Join("、", pb.TimeCandidates))).Append("</td><td class=\"n\">").Append(pb.Groups)
              .Append("</td><td class=\"hint\">").Append(H(pb.Error.Length > 0 ? pb.Error : pb.Note)).Append("</td></tr>");
        sb.Append("</tbody></table>");

        if (r.SystemMismatch.Count > 0)
        {
            sb.Append("<h3>系统号不匹配样本（接口号命中但 start_system_id 对不上，前 ")
              .Append(Math.Min(50, r.SystemMismatch.Count))
              .Append(" 个）</h3><div class=\"hint\">同一个迁入接口号被别的 start_system_id 调用过，说明对照表的系统号可能不全或有共用接口。</div>")
              .Append("<div class=\"mono hint\">").Append(H(string.Join("、", r.SystemMismatch.Take(50)))).Append("</div>");
        }

        sb.Append("<div class=\"meta\" style=\"margin-top:22px\">由 sqlcr「关联调用」生成　·　")
          .Append(H(r.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss"))).Append("</div>");
        sb.Append("<script>").Append(Script).Append("</script></body></html>");
        return sb.ToString();
    }

    static string Kpi(string label, string value, string cls)
        => "<div class=\"kpi" + (cls.Length > 0 ? " " + cls : "") + "\"><span class=\"hint\">" + H(label) + "</span><b>" + H(value) + "</b></div>";
}