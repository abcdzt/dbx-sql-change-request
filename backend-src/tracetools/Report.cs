using System.Text;

namespace SqlChangeRequest.TraceTools;

/// <summary>
/// 把一次分析结果渲染成一份可单独打开/转发/打印的 HTML 报告（不需要插件也能看）。
/// 结构与《APS 联机交易运行视图》一致：概要 → 结论 → 分层视图 → 时间线 → 步骤链 → 流程节点 →
/// 服务登记 → 核心业务日志 → 根因分析 → SIT 清单 → 表与代码索引 → SQL 证据。
/// </summary>
public static class Report
{
    static string E(string? s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>各层的表定位信息：PK / 关键列（来自本套环境的表结构核对）。</summary>
    static readonly Dictionary<string, (string Pk, string Key)> TableMeta = new()
    {
        [Roles.InLog] = ("trans_track_no + partition_date", "谁／何时／交易码／状态／耗时／响应码"),
        [Roles.InSub] = ("trans_track_no + …", "完整请求／响应报文（登记模式 2/3 才有）"),
        [Roles.RunLog] = ("trans_track_no + service_call_seq_no + partition_date", "每步内部服务／step_no／目标系统／分支事务状态／路由结果"),
        [Roles.RunSub] = ("trans_track_no + …", "步骤级报文（登记模式 2/3 才有）"),
        [Roles.ServiceIn] = ("id", "服务码／实现类／事务模式／超时／登记模式／二次提交策略"),
        [Roles.InvokeDef] = ("id", "被调应用／目标系统／协议／URL"),
        [Roles.SwRoute] = ("internal_service_code", "新老核心切换：sw_route_type=1 强制直通老核心"),
        [Roles.BizLog] = ("lgl_pern_code + core_dt + core_rung_num", "已提交的核心业务流水；失败／回滚交易不留痕"),
    };

    public static string Build(Analysis a)
    {
        var sb = new StringBuilder();
        // 大字段（busi_additional_data / additional_data / route_mapping_element_info 等 JSON）：
        // 表格里只显示一段，全文收进弹窗（报告自带的小脚本，不依赖外部资源）。
        var blobs = new List<string[]>();   // {字段名, 完整值}
        var t = a.Txn;
        string codeName = (t.TxnCodeCore.Length > 0 ? t.TxnCodeCore : t.TransCode.TrimStart('/')) + (t.TxnName.Length > 0 ? " " + t.TxnName : "");
        string title = $"APS 联机交易运行视图 · {codeName}";

        sb.Append($@"<!doctype html>
<html lang=""zh-CN""><head><meta charset=""utf-8"" /><meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
<title>{E(title)}</title>
<style>
:root{{--fg:#111827;--muted:#6b7280;--line:#e5e7eb;--card:#ffffff;--bg:#f6f8fa;--green:#16a34a;--green-d:#15803d;--warn:#b45309;--err:#dc2626;--info:#0369a1}}
*{{box-sizing:border-box}}
body{{margin:0;background:var(--bg);color:var(--fg);font:14px/1.65 -apple-system,""Segoe UI"",""Microsoft YaHei"",sans-serif}}
.wrap{{max-width:1240px;margin:0 auto;padding:26px 22px 60px}}
h1{{font-size:22px;margin:0 0 4px}} h2{{font-size:17px;margin:26px 0 10px;padding-left:9px;border-left:4px solid var(--green)}}
h3{{font-size:15px;margin:18px 0 8px;color:var(--green-d)}} h4{{font-size:13.5px;margin:12px 0 6px;color:var(--muted)}}
.sub{{color:var(--muted);font-size:13px}}
.card{{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px 16px;margin:10px 0}}
.kv{{display:flex;gap:8px;font-size:13px;border-bottom:1px dashed #f0f2f5;padding:4px 0}}
.kv b{{color:var(--muted);font-weight:600;min-width:150px;flex:0 0 auto}}
.kv span{{word-break:break-all}}
table{{width:100%;border-collapse:collapse;font-size:12.5px;background:#fff}}
th,td{{border:1px solid var(--line);padding:5px 7px;text-align:left;vertical-align:top}}
thead th{{background:#ecfdf5;border-bottom:2px solid var(--green)}}
tbody tr:nth-child(even){{background:#fafbfc}}
tr.hl td{{background:#fef2f2}} tr.ok td{{background:#f0fdf4}}
.badge{{display:inline-block;padding:1px 7px;border-radius:999px;font-size:11.5px;border:1px solid currentColor}}
.ok{{color:var(--green-d)}} .bad{{color:var(--err)}} .warn{{color:var(--warn)}} .mut{{color:var(--muted)}}
.f{{border-left:4px solid var(--info);background:#fff;border-radius:6px;padding:9px 12px;margin:8px 0}}
.f.warn{{border-color:#f59e0b}} .f.error{{border-color:var(--err)}} .f.info{{border-color:var(--green)}}
.f .t{{font-weight:700;font-size:14px}} .f .d{{margin:3px 0 4px}} .f ul{{margin:3px 0 0 18px;padding:0;color:var(--muted);font-size:12.5px}}
.tl .row{{display:flex;align-items:center;gap:8px;margin:3px 0;font-size:12px}}
.tl .lbl{{flex:0 0 118px;color:var(--muted);font-family:ui-monospace,Consolas,monospace}}
.tl .bar{{height:13px;border-radius:3px;min-width:3px;background:var(--green)}}
.tl .bar.bad{{background:var(--err)}} .tl .bar.warn{{background:#f59e0b}}
.tl .t{{flex:1}}
.tlaxis{{display:flex;justify-content:space-between;color:var(--muted);font-size:11px;border-top:1px solid var(--line);padding-top:3px;margin-top:6px}}
.layer{{border:1px solid var(--line);border-radius:8px;padding:9px 12px;margin:6px 0;background:var(--card)}}
.layer .lt{{font-size:12.5px;font-weight:700;margin-bottom:6px}}
.tbls{{display:flex;flex-wrap:wrap;gap:8px}}
.tbl{{border:1px solid var(--line);border-radius:6px;padding:6px 9px;font-size:11.5px;min-width:250px;max-width:430px}}
.tbl b{{font-family:ui-monospace,Consolas,monospace}}
.chain{{display:flex;flex-wrap:wrap;gap:6px;align-items:center;font-size:12px}}
.chain .n{{border:1px solid var(--line);border-radius:6px;padding:4px 8px;background:var(--card);max-width:290px}}
.arrow{{color:var(--muted)}}
pre{{background:#0f172a;color:#e2e8f0;padding:10px 12px;border-radius:8px;overflow-x:auto;white-space:pre-wrap;word-break:break-all;font-size:12px;line-height:1.5}}
th,td{{overflow-wrap:anywhere}}
.clip{{display:inline-block;max-width:300px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;vertical-align:bottom;font-family:ui-monospace,Consolas,monospace;font-size:12px}}
button.jt{{font-size:11.5px;font-weight:600;padding:1px 9px;border:1px solid #93c5fd;background:#eff6ff;border-radius:999px;cursor:pointer;color:#1d4ed8;white-space:nowrap}}
button.jt:hover{{background:#2563eb;border-color:#2563eb;color:#fff}}
.jm{{position:fixed;inset:0;background:rgba(0,0,0,.45);display:flex;align-items:center;justify-content:center;z-index:99;padding:18px}}
.jm.hidden{{display:none}}
.jb{{background:#fff;color:var(--fg);border-radius:10px;width:96vw;max-width:1100px;max-height:86vh;display:flex;flex-direction:column;overflow:hidden}}
.jh{{display:flex;justify-content:space-between;align-items:center;padding:10px 14px;border-bottom:1px solid var(--line);font-weight:700;font-size:14px}}
.js{{padding:8px 14px;font-size:12px;color:#64748b;border-bottom:1px solid var(--line);background:#f8fafc}}
.jb pre{{margin:0;border-radius:0;flex:1;overflow:auto}}
.jbtn{{font-size:12px;padding:3px 10px;border:1px solid var(--line);border-radius:5px;background:#fff;cursor:pointer}}
.note{{color:var(--muted);font-size:12.5px;margin:4px 0 8px}}
code{{background:#f1f5f9;padding:0 4px;border-radius:4px;font-size:12.5px}}
details{{margin:6px 0}} summary{{cursor:pointer;color:var(--green-d);font-size:13px}}
.chk li{{margin:3px 0}} .step{{display:flex;gap:9px;padding:5px 0;border-bottom:1px dashed var(--line)}}
.step:last-child{{border-bottom:none}} .step .no{{flex:0 0 36px;text-align:center;font-weight:700;color:var(--muted)}}
.tag{{font-size:11px;padding:1px 6px;border-radius:4px;border:1px solid var(--line);color:var(--muted)}}
.hero{{display:flex;flex-wrap:wrap;align-items:center;gap:10px 20px;padding:12px 16px;border-radius:10px;border:1px solid var(--line);border-left:6px solid var(--green);background:#f0fdf4;margin:12px 0}}
.hero.bad{{border-left-color:var(--err);background:#fef2f2}}
.hero .lab{{font-size:11.5px;letter-spacing:.04em;color:var(--muted)}}
.hero .st{{font-size:20px;font-weight:800;line-height:1.15;color:var(--green-d)}}
.hero.bad .st,.hero.bad .resp{{color:var(--err)}}
.hero .resp{{font-family:ui-monospace,Consolas,monospace;font-size:15px;font-weight:700;color:var(--green-d)}}
.hero .sub2{{font-size:12px;color:var(--muted)}}
.hero .sep{{width:1px;align-self:stretch;background:var(--line)}}
@media print{{body{{background:#fff}} .card{{break-inside:avoid}}}}
</style></head><body><div class=""wrap"">
<h1>{E(title)}</h1>
<div class=""sub"">交易跟踪号 <b>{E(a.TransTrackNo)}</b>　·　分析时间 {E(a.StartedAt)}（耗时 {a.ElapsedMs} ms）　·　连接 {E(a.ConnectionName)}（{E(a.Target)}）</div>");

        /* ================= 概要（重点标注：最终状态 / 响应 / 核心留痕） ================= */
        sb.Append($@"<div class=""hero {(t.Succeeded ? "" : "bad")}"">
  <div><div class=""lab"">最终状态</div><div class=""st"">status={E(t.Status)} {E(t.StatusText)}</div>
    <div class=""sub2"">global_txn_status={E(t.GlobalTxnStatus)} {E(t.GlobalTxnStatusText)}　·　{a.Steps.Count} 步{(a.Steps.Any(s => s.Failed) ? "，<b>失败 " + a.Steps.Count(s => s.Failed) + " 步</b>" : "")}</div></div>
  <div class=""sep""></div>
  <div><div class=""lab"">响应</div><div class=""resp"">{E(t.ResponseCode)} {E(t.ResponseInfo)}</div>
    <div class=""sub2"">{(t.BreakStep.Length > 0 ? "首断点：" + E(t.BreakStep) : "无失败步骤")}</div></div>
  <div class=""sep""></div>
  <div><div class=""lab"">核心业务留痕</div><div class=""st"">{(t.KapbRows > 0 ? t.KapbRows + " 行" : "0 行")}</div>
    <div class=""sub2"">{(t.KapbRows > 0 ? "业务侧已落账" : (t.Succeeded ? "status=01 却无留痕 → 落账异常，要跟" : "交易已回滚，业务层不落账属预期"))}</div></div>
</div>");
        sb.Append("<div class=\"card\">");
        Kv(sb, "交易跟踪号", $"<code>{E(a.TransTrackNo)}</code>");
        Kv(sb, "业务流水号", $"<code>{E(t.GlobalBusinessTrackNo)}</code> <span class=\"sub\">= tb_online_in_log.global_business_track_no</span>");
        Kv(sb, "交易码映射", $"APS <code>{E(t.ExternalServiceCode)}</code>　↔　核心 txn_code=<code>{E(t.TxnCodeCore)}</code>　↔　渠道 third_party_txn_code=<code>{E(t.ThirdPartyTxnCode)}</code>");
        Kv(sb, "交易名称 / 类型", $"{E(t.TxnName)}{(t.FunctionDesc.Length > 0 ? $"　<span class=\"sub\">登记描述 {E(t.FunctionDesc)}</span>" : "")}　<span class=\"tag\">service_category={E(t.ServiceCategory)}</span>");
        Kv(sb, "发起 → 接收", $"<code>{E(t.StartSystemId)}</code> → <code>{E(t.SystemId)} / {E(t.ApplicationName)}</code>　<span class=\"sub\">send_system_id={E(t.SendSystemId)}</span>");
        Kv(sb, "实例 / 分区", $"<code>{E(t.InstanceId)}</code>　zone={E(t.ZoneId)}　partition_date={E(t.PartitionDate)}");
        Kv(sb, "事务模式", $"<span class=\"tag\">{E(t.TxnMode)} {E(t.TxnModeText)}</span> <span class=\"tag\">二次提交失败策略={E(t.ConfirmFailStrategy)}</span> <span class=\"tag\">执行策略={E(t.ConfirmStrategy)}</span> <span class=\"sub\">取自 {E(t.RegistryDb)}.tp_online_service_in id={E(t.RegistryId)}</span>");
        Kv(sb, "发生时间", $"<code>{E(t.TxnTime)} → {E(t.TxnEndTime)}</code>（{t.ElapsedMs?.ToString() ?? "-"} ms）");
        Kv(sb, "首断点", t.BreakStep.Length > 0 ? $"<span class=\"bad\">{E(t.BreakStep)}</span>" : "<span class=\"ok\">无（本次执行全部成功）</span>");
        Kv(sb, "核心业务留痕", t.KapbRows > 0
            ? $"<span class=\"badge ok\">kapb_txn_log {t.KapbRows} 行</span>"
            : $"<span class=\"badge {(t.Succeeded ? "bad" : "warn")}\">kapb_txn_log 0 行</span> <span class=\"sub\">{(t.Succeeded ? "status=01 却查不到业务留痕，这才是要跟的落账异常" : "交易回滚，业务层不落账属预期")}</span>");
        Kv(sb, "步骤数", $"{a.Steps.Count} 步（失败 {a.Steps.Count(s => s.Failed)} 步）{(t.BreakStep.Length == 0 ? "" : "，断点后为回滚／补偿")}");
        Kv(sb, "扫描范围", $"{a.DatabasesScanned.Count} 个库：{E(string.Join("、", a.DatabasesScanned.Take(24)))}{ (a.DatabasesScanned.Count > 24 ? " …" : "")}");
        sb.Append("</div>");

        /* ================= 结论 ================= */
        sb.Append("<h2>结论与证据</h2>");
        if (a.Findings.Count == 0) sb.Append("<div class=\"card mut\">没有生成结论（可能没查到交易）。</div>");
        foreach (var f in a.Findings)
        {
            sb.Append($"<div class=\"f {E(f.Level)}\"><div class=\"t\">{E(f.Title)}</div><div class=\"d\">{E(f.Detail)}</div>");
            if (f.Evidence.Count > 0)
            {
                sb.Append("<ul>");
                foreach (var e in f.Evidence) sb.Append($"<li>{E(e)}</li>");
                sb.Append("</ul>");
            }
            sb.Append("</div>");
        }

        /* ================= 一、分层视图 ================= */
        sb.Append("<h2>一、日志与配置的分层视图</h2>");
        sb.Append("<div class=\"note\">分析一笔交易要看的四层：接入层定位交易、执行层定位断点、配置层解释路由与登记、业务层确认是否真落账。每格里是<b>本库该表总行数</b>与<b>本交易命中行数</b>。</div>");
        Layer(sb, a, "① 接入层 —— 交易级日志（主表必查）", new[] { Roles.InLog, Roles.InSub });
        Layer(sb, a, "② 执行层 —— 步骤级日志（定位断点用）", new[] { Roles.RunLog, Roles.RunSub });
        Layer(sb, a, "③ 配置层 —— 决定“怎么调、调到哪、记不记报文”", new[] { Roles.ServiceIn, Roles.InvokeDef, Roles.SwRoute });
        Layer(sb, a, "④ 业务层 —— 核心业务交易日志（业务侧另算）", new[] { Roles.BizLog });
        sb.Append($"<p class=\"note\">两套日志通过业务流水号对齐：<code>tb_online_in_log.global_business_track_no = kapb_txn_log.rqst_rung_num / glbl_rung_num</code>；本笔对齐键 <code>{E(t.GlobalBusinessTrackNo)}</code>。</p>");

        /* ================= 二、执行时间线 ================= */
        sb.Append("<h2>二、执行时间线</h2>");
        if (a.Steps.Count == 0)
            sb.Append("<div class=\"card mut\">本笔没有步骤日志（可能在第 1 步之前就失败，或登记模式未落日志）。</div>");
        else
        {
            long baseMs = a.Steps.Select(s => ParseTime(s.ServiceAccessStartTime.Length > 0 ? s.ServiceAccessStartTime : s.CreateTime)).Where(x => x > 0).DefaultIfEmpty(0).Min();
            long maxEl = a.Steps.Select(s => s.ElapsedMs ?? 0).DefaultIfEmpty(1).Max();
            if (maxEl <= 0) maxEl = 1;
            long totalMs = t.ElapsedMs ?? a.Steps.Sum(s => s.ElapsedMs ?? 0);
            sb.Append("<div class=\"card\"><div class=\"tl\">");
            sb.Append($"<div class=\"row\"><div class=\"lbl\">{E(Short(t.TxnTime))}</div><div class=\"t\">接入日志登记（{E(t.StatusText)}）</div><div class=\"bar\" style=\"width:3px\"></div></div>");
            foreach (var s in a.Steps)
            {
                long w = (long)Math.Round(((s.ElapsedMs ?? 0) / (double)maxEl) * 320) + 3;
                string cls = s.Failed ? "bad" : (s.BranchTxnStatus == "03" ? "warn" : "");
                sb.Append($"<div class=\"row\"><div class=\"lbl\">{E(Short(s.ServiceAccessStartTime.Length > 0 ? FmtRaw(s.ServiceAccessStartTime) : s.CreateTime))}</div>"
                        + $"<div class=\"t\">step{s.StepNo} {E(s.ServiceCode)} <span class=\"mut\">→ {E(s.TargetSystemId)}{(s.TargetApplication.Length > 0 ? "/" + E(s.TargetApplication) : "")}</span>"
                        + $"{(s.ElapsedMs.HasValue ? $"　<span class=\"mut\">{s.ElapsedMs} ms</span>" : "")}"
                        + $"{(s.Failed ? $"　<span class=\"bad\">✗ {E(s.ResponseCode)} {E(s.ResponseInfo)}</span>" : "")}"
                        + $"{(s.BranchTxnStatus == "03" ? "　<span class=\"mut\">已回滚</span>" : "")}</div>"
                        + $"<div class=\"bar {cls}\" style=\"width:{w}px\"></div></div>");
            }
            sb.Append("</div>");
            sb.Append($"<div class=\"tlaxis\"><span>{E(Short(t.TxnTime))}</span><span>交易耗时 {totalMs} ms　·　条长按该步耗时</span><span>{E(Short(t.TxnEndTime))}</span></div></div>");
        }

        /* ================= 三、步骤链 × 登记配置 ================= */
        sb.Append("<h2>三、步骤级执行链 × 服务登记配置</h2>");
        if (a.Steps.Count == 0) sb.Append("<div class=\"card mut\">没有步骤日志。</div>");
        else
        {
            sb.Append("<table><thead><tr><th>step</th><th>内部服务码 / 实现类</th><th>描述</th><th>目标系统</th><th>登记库</th><th>类别</th><th>txn_mode</th><th>登记模式</th><th>超时</th><th>分支事务</th><th>outbound</th><th>耗时</th><th>响应码</th><th>附加信息<br><span class=\"sub\">busi_additional_data</span></th></tr></thead><tbody>");
            foreach (var s in a.Steps)
            {
                sb.Append($"<tr class=\"{(s.Failed ? "hl" : (s.BranchTxnStatus == "03" ? "" : "ok"))}\">"
                        + $"<td>{s.StepNo}</td>"
                        + $"<td>{E(s.ServiceCode)}{(s.ImplId.Length > 0 ? $"<div class=\"sub\">{E(s.ImplId)}</div>" : "")}{(s.RouteCheck.Length > 0 ? $"<div class=\"warn\">{E(s.RouteCheck)}</div>" : "")}</td>"
                        + $"<td>{E(s.Config?.FunctionDesc ?? "")}{(s.Config == null ? "<div class=\"sub\">本库无登记</div>" : "")}</td>"
                        + $"<td class=\"{(s.Failed ? "bad" : "")}\">{E(s.TargetSystemId)}<div class=\"sub\">{E(s.TargetApplication)}</div></td>"
                        + $"<td class=\"sub\">{E(s.Config?.Db ?? "")}</td>"
                        + $"<td>{E(s.Config?.ServiceCategory ?? "-")}</td>"
                        + $"<td>{E(s.Config?.TxnMode ?? "-")}</td>"
                        + $"<td>{E(s.Config?.RegisterComLogMode ?? "-")}</td>"
                        + $"<td>{E(s.Config?.Timeout ?? "-")}</td>"
                        + $"<td>{E(s.BranchTxnStatusText)}</td>"
                        + $"<td class=\"{(s.Outbound == true ? "bad" : "")}\">{(s.Outbound.HasValue ? (s.Outbound.Value ? "true" : "false") : "-")}</td>"
                        + $"<td>{s.ElapsedMs?.ToString() ?? "-"}</td>"
                        + $"<td class=\"{(s.Failed ? "bad" : "ok")}\">{E(s.ResponseCode)}<div class=\"sub\">{E(s.ResponseInfo)}</div></td>"
                        + $"<td>{(s.BusiAdditionalData.Length == 0 ? "<span class=\"mut\">—</span>" : Cell(blobs, s.BusiAdditionalData, "busi_additional_data"))}</td></tr>");
            }
            sb.Append("</tbody></table>");
            sb.Append("<div class=\"note\">step_no 跳号属正常：method / case 节点不产生 run_log；业务组件注入的服务（不在流程文件里）也占号。分支事务状态 01 提交成功 / 02 提交失败 / 03 回滚成功 / 04 回滚失败。</div>");
            var brk = a.Steps.FirstOrDefault(s => s.Failed) ?? a.Steps.FirstOrDefault(s => s.RouteRaw.Contains("outbound"));
            if (brk != null && brk.RouteRaw.Length > 0)
                sb.Append($"<h3>step{brk.StepNo} 路由结果原文（route_mapping_element_info）</h3><pre>{E(Pretty(brk.RouteRaw))}</pre>");
        }

        /* ================= 四、流程节点视图 ================= */
        sb.Append("<h2>四、流程节点视图（flowtrans.xml）</h2>");
        if (!a.CodeTrace)
            sb.Append("<div class=\"card mut\">这次只查了数据、没解析代码流程（分析时勾选「解析代码流程」即可补上 flowtrans 节点与源码行号）。</div>");
        else if (a.Flow.Nodes.Count == 0)
            sb.Append($"<div class=\"card mut\">未解析到流程文件：{E(a.Flow.Note)}</div>");
        else
        {
            sb.Append($"<div class=\"note\">{E(a.Flow.How)}　·　流程编号 <code>{E(a.Flow.Code)}</code>　·　文件 <code>{E(a.Flow.File)}</code>　·　{E(a.Flow.Note)}</div>");
            int executed = a.Flow.Nodes.Count(n => n.Status.StartsWith("executed"));
            sb.Append("<div class=\"card\">");
            foreach (var n in a.Flow.Nodes)
            {
                string cls = n.Status == "executed-fail" ? "badge bad" : n.Status == "executed-ok" ? "badge ok" : "badge";
                string badge = n.Status == "executed-fail" ? "已执行·失败" : n.Status == "executed-ok" ? "已执行·成功" : (n.Status == "not-executed" ? "未执行" : "方法/条件节点");
                sb.Append($"<div class=\"step\"><div class=\"no\">{n.Seq}</div><div>"
                        + $"<span class=\"{cls}\">{badge}</span> <code>{E(n.Id.Length > 0 ? n.Id : n.Name)}</code> "
                        + $"{E(n.Kind)}{(n.ServiceName.Length > 0 ? $" <span class=\"sub\">{E(n.ServiceName)}</span>" : "")}"
                        + $"{(n.StepNos.Length > 0 ? $" <span class=\"sub\">(run_log step {E(n.StepNos)})</span>" : "")}"
                        + $"{(n.Status == "executed-fail" ? " <span class=\"bad\">← 交易在此中断</span>" : "")}"
                        + $"{(n.Condition.Length > 0 ? $"<div class=\"sub\">条件：{E(n.Condition)}</div>" : "")}</div></div>");
            }
            sb.Append("</div>");
            var injected = a.Steps.Where(s => s.ServiceCode.Length > 0 && !a.Flow.Nodes.Any(n => n.ServiceName.Contains(s.ServiceCode) || s.ServiceCode.Contains(n.Id))).ToList();
            if (injected.Count > 0)
                sb.Append($"<div class=\"note\">组件挂接：{injected.Count} 个步骤不在本流程文件内（由业务组件注入）—— {E(string.Join("、", injected.Select(s => $"step{s.StepNo} {s.ServiceCode}").Take(10)))}</div>");
            sb.Append($"<div class=\"note\">本笔命中 {executed} / {a.Flow.Nodes.Count} 个节点；未执行的多为带条件的分支节点或断点之后未走到的节点。</div>");
        }
        if (a.Flow.Candidates.Count > 0)
        {
            sb.Append($"<details><summary>同名的其它流程文件（{a.Flow.Candidates.Count}）</summary><ul>");
            foreach (var c in a.Flow.Candidates) sb.Append($"<li><code>{E(c)}</code></li>");
            sb.Append("</ul></details>");
        }

        /* ================= 五、服务登记配置 ================= */
        var regDoc = a.Tables.FirstOrDefault(x => x.Role == Roles.ServiceIn);
        sb.Append($"<h2>五、tp_online_service_in —— 服务登记配置{(regDoc != null && regDoc.RowCount > 0 ? $"（{regDoc.RowCount} 行）" : "")}</h2>");
        sb.Append("<div class=\"card\">");
        sb.Append("<h3>5.1 表定位</h3>");
        sb.Append("<p class=\"note\">每个系统在<b>自己库里</b>登记自己的服务，是“服务能不能被调、按什么事务模式跑、要不要记报文”的总开关。跨系统服务的登记要去对方库看。</p>");
        if (a.Registry.Count == 0) sb.Append("<div class=\"mut\">没有读到登记表。</div>");
        else
        {
            sb.Append("<table><thead><tr><th>库</th><th>包含的 system_id</th><th>登记行数</th><th>本交易涉及</th></tr></thead><tbody>");
            foreach (var r in a.Registry.OrderByDescending(x => x.Db.Contains("deptrd1")))
            {
                int hit = a.ServiceCfg.Count(s => string.Equals(s.Db, r.Db, StringComparison.OrdinalIgnoreCase));
                sb.Append($"<tr class=\"{(hit > 0 ? "ok" : "")}\"><td>{E(r.Db)}{(r.Db.Contains("deptrd1") ? "（本库）" : "")}</td><td class=\"sub\">{E(string.Join(" · ", r.SystemIds))}</td><td>{r.Rows}</td><td>{(hit > 0 ? hit + " 条" : "-")}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        if (a.RegistryDist.Count > 0)
        {
            sb.Append("<h3>5.2 登记维度分布（决定“能不能看到报文”）</h3><table><thead><tr><th>维度</th><th>分布</th></tr></thead><tbody>");
            foreach (var g in a.RegistryDist.GroupBy(x => x.Dimension))
            {
                var merged = g.GroupBy(x => x.Value).Select(x => (v: x.Key, c: x.Sum(y => y.Count), txt: x.First().ValueText))
                              .OrderByDescending(x => x.c).Take(8)
                              .Select(x => $"{E(x.v)}{(x.txt.Length > 0 && x.txt != x.v ? " " + E(x.txt) : "")} {x.c}");
                sb.Append($"<tr><td><code>{E(g.Key)}</code></td><td class=\"sub\">{string.Join(" · ", merged)}</td></tr>");
            }
            sb.Append("</tbody></table>");
            var logMode = a.RegistryDist.Where(x => x.Dimension == "register_com_log_mode").ToList();
            long m23 = logMode.Where(x => x.Value == "2" || x.Value == "3").Sum(x => x.Count);
            long m0 = logMode.Where(x => x.Value == "0" || x.Value == "1").Sum(x => x.Count);
            sb.Append($"<p class=\"note\"><b>推论：</b>登记模式 <code>2/3</code>（会落报文）合计 {m23} 行、<code>0/1</code>（不落报文）合计 {m0} 行 —— {(m23 == 0 ? "<b>本环境看不到入参报文</b>，<code>tb_online_*_sub</code> 必然为空；排障只能靠步骤链 + 路由 + 配置推断。需要报文时要把目标服务改成 2 或 3（会改变防重／幂等语义，需评估）。" : "部分服务会落报文，可在子表里取到请求／响应原文。")}</p>");
        }

        if (regDoc != null && regDoc.Columns.Count > 0)
        {
            sb.Append("<h3>5.3 记录信息（★ 为关键列，最后一列是这条记录的实际取值；长值只显示一段，点「详情」看格式化全文）</h3><table><thead><tr><th>字段</th><th>类型</th><th>含义</th><th>本交易取值</th></tr></thead><tbody>");
            foreach (var c in regDoc.Columns)
            {
                bool star = new[] { "system_id", "application_name", "external_service_code", "internal_service_code", "internal_svc_impl_id", "txn_mode", "register_com_log_mode", "timeout", "confirm_fail_strategy" }.Contains(c.Name);
                sb.Append($"<tr><td><code>{(star ? "★ " : "")}{E(c.Name)}</code></td><td class=\"sub\">{E(c.Type)}</td><td>{E(c.Comment)}</td><td>{(c.Value.Length == 0 ? "<span class=\"mut\">—</span>" : Cell(blobs, c.Value, c.Name))}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        sb.Append("<h3>5.4 本交易涉及的服务登记</h3>");
        if (a.ServiceCfg.Count == 0) sb.Append("<div class=\"mut\">本交易没有查到服务登记行（注入类服务不在登记表内）。</div>");
        else
        {
            sb.Append("<table><thead><tr><th>库</th><th>应用</th><th>服务 / 实现类</th><th>描述</th><th>类别</th><th>txn_mode</th><th>登记模式</th><th>超时</th><th>启用</th></tr></thead><tbody>");
            foreach (var s in a.ServiceCfg)
                sb.Append($"<tr><td>{E(s.Db)}</td><td>{E(s.ApplicationName)}</td><td>{E(s.InternalServiceCode)}<div class=\"sub\">{E(s.ImplId)}</div></td><td>{E(s.FunctionDesc)}</td><td>{E(s.ServiceCategory)}</td><td>{E(s.TxnMode)}</td><td>{E(s.RegisterComLogMode)}</td><td>{E(s.Timeout)}</td><td>{E(s.EnableFlag)}</td></tr>");
            sb.Append("</tbody></table>");
            var cross = a.ServiceCfg.Where(s => !s.Db.Contains("deptrd1")).ToList();
            sb.Append($"<p class=\"note\">跨库 {cross.Count} 条（{E(string.Join("、", cross.Select(s => s.Db).Distinct().Take(8)))}）：同一流程内各服务的事务模式可以不同，本笔 dept 侧是 D（分布式）；跨库服务若是 A（原子）就会出现“本地已提交、整体仍需回滚”。</p>");
        }
        sb.Append("</div>");

        if (a.InvokeCfg.Count > 0)
        {
            sb.Append("<h3>5.5 tp_service_invoke_definition（本笔命中的调用定义）</h3>");
            sb.Append(ColumnsTable(a.InvokeCfg, new[] { "db", "internal_service_code", "external_svc_application_id", "target_system_id", "invoker_type", "service_url", "sw_route_type" }));
        }
        if (a.SwRouteCfg.Count > 0)
        {
            sb.Append("<h3>5.6 kapp_sw_service_definition（新老核心切换）</h3>");
            sb.Append(ColumnsTable(a.SwRouteCfg, new[] { "db", "internal_service_code", "service_exec_type", "target_system_id", "sw_route_type", "def_impl_class_name" }));
        }

        /* ================= 六、核心业务日志 ================= */
        var bizDoc = a.Tables.FirstOrDefault(x => x.Role == Roles.BizLog);
        var m = a.BizMatch;
        sb.Append($"<h2>六、kapb_txn_log —— 核心业务交易日志{(bizDoc != null && bizDoc.RowCount > 0 ? $"（{bizDoc.RowCount} 行）" : "")}</h2>");
        sb.Append("<div class=\"card\">");
        sb.Append("<h3>6.1 表定位与对齐键</h3>");
        sb.Append("<p class=\"note\">业务侧另算的“核心业务落账日志”：<b>一笔已提交的核心业务流水一行</b>，是“业务是否真的落账”的唯一凭据。PK = <code>lgl_pern_code + core_dt + core_rung_num</code>。对齐 APS 日志用业务流水号：</p>");
        sb.Append($"<pre>tb_online_in_log.global_business_track_no  =  kapb_txn_log.rqst_rung_num\n                                            =  kapb_txn_log.glbl_rung_num\n本笔: {E(t.GlobalBusinessTrackNo)}\n\n交易码映射: APS {E(t.ExternalServiceCode)}  ↔  核心 txn_code {E(t.TxnCodeCore)}  ↔  渠道 third_party_txn_code {E(t.ThirdPartyTxnCode)}</pre>");

        sb.Append("<h3>6.2 怎么读这一节（三句话）</h3>");
        sb.Append(@"<div class=""card"" style=""border-left:4px solid var(--green)""><b>① 这张表是业务侧的“入账凭据”</b>：一笔<b>已提交</b>的核心业务流水一行，能查到＝业务确实执行并提交了。<br>
<b>② 靠业务流水号对齐 APS 日志</b>：<code>tb_online_in_log.global_business_track_no = kapb_txn_log.rqst_rung_num / glbl_rung_num</code>；查不到不代表交易不存在 —— 失败交易整体回滚，本来就不落账，必须回到 APS 的 <code>tb_online_in_log</code> 看。<br>
<b>③ 判定口径</b>：成功 ⇒ 有留痕；失败／回滚 ⇒ 无留痕属正常；<b>status=01 却无留痕 = 落账异常</b>；失败却有留痕 = 回滚不干净或补记。</div>");

        sb.Append("<h3>6.3 本笔：核心业务层留痕</h3>");
        if (a.BizRows.Count == 0)
            sb.Append($"<div class=\"f {(t.Succeeded ? "error" : "warn")}\"><div class=\"t\">按业务流水号 <code>{E(t.GlobalBusinessTrackNo)}</code> 查询核心业务日志 → 0 行</div><div class=\"d\">{(t.Succeeded ? "status=01 却没有留痕，这才是真正的落账异常。" : "交易失败／已回滚，业务层不留痕属预期 —— 只查 kapb_txn_log 会“查不到这笔交易”，必须回到 APS 的 tb_online_in_log。")}</div></div>");
        else
        {
            sb.Append("<table><thead><tr><th>库</th><th>核心流水号 core_rung_num</th><th>txn_code</th><th>渠道</th><th>柜员 / 机构</th><th>账务标志</th><th>事务状态</th><th>金额</th></tr></thead><tbody>");
            foreach (var b in a.BizRows.Take(10))
                sb.Append($"<tr class=\"ok\"><td>{E(b.Db)}</td><td>{E(Val(b.V, "core_rung_num"))}</td><td>{E(Val(b.V, "txn_code"))}</td><td>{E(Val(b.V, "chnl_code"))}</td><td>{E(Val(b.V, "txn_tlr"))} / {E(Val(b.V, "txn_org"))}</td><td>{E(Decode.Show("acctg_class_flg", Val(b.V, "acctg_class_flg")))}</td><td>{E(Decode.Show("affr_ste", Val(b.V, "affr_ste")))}</td><td>{E(Val(b.V, "txn_amt"))} {E(Val(b.V, "txn_ccy"))}</td></tr>");
            sb.Append("</tbody></table>");
        }

        if (m.Total > 0)
        {
            sb.Append("<h3>6.4 同一批交易的对照（验证“只有成功的交易才留痕”）</h3>");
            sb.Append($"<p class=\"note\">{E(m.Partition)} 分区、交易码 <code>{E(m.TxnCode)}</code>：</p>");
            sb.Append("<table><thead><tr><th>APS 状态</th><th>笔数</th><th>kapb_txn_log 匹配数</th><th>匹配率</th></tr></thead><tbody>");
            sb.Append($"<tr class=\"{(m.Fail > 0 && m.FailMatched == 0 ? "hl" : "")}\"><td>失败 / 其它（已回滚）</td><td>{m.Fail}</td><td>{m.FailMatched}</td><td>{(m.Fail > 0 ? (m.FailMatched * 100 / m.Fail) + "%" : "-")}</td></tr>");
            sb.Append($"<tr class=\"ok\"><td>01 成功</td><td>{m.Ok}</td><td>{m.OkMatched}</td><td>{(m.Ok > 0 ? (m.OkMatched * 100 / m.Ok) + "%" : "-")}</td></tr>");
            sb.Append("</tbody></table>");
            sb.Append($"<p class=\"note\">{E(m.Note)}<br>结论：<b>只有成功提交的交易才会在核心业务日志留痕</b>；失败笔查不到属正常，若成功笔也查不到才是落账异常。核心业务日志按模块库分片，查全业务要跨库。</p>");
        }

        if (m.SampleTtn.Length > 0 || m.Diff.Count > 0)
        {
            sb.Append("<h3>6.5 对照样本（失败笔 vs 成功笔 逐项差异）</h3>");
            if (m.SampleTtn.Length > 0)
                sb.Append($"<p class=\"note\">对照笔（{(m.SampleKind == "success" ? "成功笔" : "失败笔")}）：<code>{E(m.SampleTtn)}</code>　{E(m.SampleTime)}　{(m.SampleElapsed.Length > 0 ? "耗时 " + E(m.SampleElapsed) + "　" : "")}{(m.SampleSteps > 0 ? $"步骤 {m.SampleSteps} 个　" : "无步骤日志　")}核心留痕 {(m.SampleBiz != null ? "有" : "无")}</p>");
            if (m.Diff.Count > 0)
            {
                sb.Append("<table><thead><tr><th>对照项</th><th>失败笔</th><th>成功笔</th></tr></thead><tbody>");
                foreach (var d in m.Diff)
                    sb.Append($"<tr class=\"{(d.Fail != d.Ok ? "hl" : "")}\"><td>{E(d.Item)}</td><td>{E(d.Fail)}</td><td>{E(d.Ok)}</td></tr>");
                sb.Append("</tbody></table>");
                sb.Append($"<p class=\"note\">对照口径：{E(m.OutcomeNote)}。红行＝两边不一致，差异就在这里。</p>");
            }
        }

        if (bizDoc != null && bizDoc.Columns.Count > 0)
        {
            sb.Append("<h3>6.6 记录信息（本笔 / 示例取值）</h3><table><thead><tr><th>字段</th><th>类型</th><th>含义</th><th>本笔 / 示例值</th></tr></thead><tbody>");
            foreach (var c in bizDoc.Columns)
            {
                bool star = new[] { "lgl_pern_code", "core_dt", "core_rung_num", "glbl_rung_num", "rqst_rung_num", "txn_code", "third_party_txn_code", "chnl_code", "txn_tlr", "txn_org", "acctg_class_flg", "affr_ste" }.Contains(c.Name);
                sb.Append($"<tr><td><code>{(star ? "★ " : "")}{E(c.Name)}</code></td><td class=\"sub\">{E(c.Type)}</td><td>{E(c.Comment)}</td><td>{(c.Value.Length == 0 ? "<span class=\"mut\">—</span>" : Cell(blobs, c.Value, c.Name))}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }
        sb.Append("</div>");

        /* ================= 七、根因分析 ================= */
        sb.Append("<h2>七、根因分析</h2><div class=\"card\">");
        var bad = a.Steps.FirstOrDefault(s => s.Failed);
        if (bad == null)
        {
            sb.Append($"<div class=\"ok\">本笔执行全部成功（{a.Steps.Count} 步，响应 {E(t.ResponseCode)} {E(t.ResponseInfo)}），没有可归因的断点。</div>");
            var dfail = m.Diff.FirstOrDefault(x => x.Item.Contains("错误"));
            if (m.SampleKind == "fail" && dfail != null)
                sb.Append($"<div class=\"note\">同分区对照到的失败笔 <code>{E(m.SampleTtn)}</code> 报错 <code>{E(dfail.Fail)}</code>，而本笔每一步都成功 —— 6.4 的对照表把两笔的差异逐项列出来了，可据此判断同类交易在什么条件下会失败。</div>");
        }
        else
        {
            sb.Append("<h3>7.1 决策链路</h3><div class=\"chain\">");
            sb.Append($"<span class=\"n\">step{bad.StepNo} 调 <code>{E(bad.ServiceCode)}</code></span><span class=\"arrow\">→</span>");
            sb.Append($"<span class=\"n\">读调用定义 <code>tp_service_invoke_definition</code><br>目标系统 <b>{(bad.TargetSystemId.Length > 0 ? E(bad.TargetSystemId) : "(未记)")}</b>{InvokeTargetNote(a, bad)}</span><span class=\"arrow\">→</span>");
            sb.Append($"<span class=\"n\">路由结果<br>localInvokeFlag={E(LocalFlag(bad))}　outbound=<b class=\"{(bad.Outbound == true ? "bad" : "")}\">{(bad.Outbound == true ? "true" : "false")}</b></span><span class=\"arrow\">→</span>");
            sb.Append($"<span class=\"n\">该步结果<br><b class=\"bad\">{E(bad.ResponseCode)} {E(bad.ResponseInfo)}</b></span><span class=\"arrow\">→</span>");
            sb.Append($"<span class=\"n\">步骤事务状态 {E(bad.BranchTxnStatusText)}<br>全局 global_txn_status={E(t.GlobalTxnStatus)} {E(t.GlobalTxnStatusText)}</span>");
            sb.Append("</div>");

            sb.Append("<h3>7.2 断点前后</h3>");
            var after = a.Steps.SkipWhile(s => s.StepNo != bad.StepNo).Skip(1).ToList();
            sb.Append("<table><thead><tr><th>项</th><th>值</th></tr></thead><tbody>");
            sb.Append($"<tr class=\"hl\"><td>断点</td><td>第 {bad.StepNo} 步 <code>{E(bad.ServiceCode)}</code>（{E(bad.ImplId)}）</td></tr>");
            sb.Append($"<tr><td>该步目标 / 应用</td><td>{E(bad.TargetSystemId)} / {E(bad.TargetApplication)}</td></tr>");
            sb.Append($"<tr><td>路由原文</td><td>{Cell(blobs, bad.RouteRaw, "route_mapping_element_info")}</td></tr>");
            sb.Append($"<tr><td>错误</td><td class=\"bad\">{E(bad.ResponseCode)} {E(bad.ResponseInfo)}</td></tr>");
            sb.Append($"<tr><td>断点之后的步骤</td><td>{(after.Count == 0 ? "无（本步即最后一步）" : string.Join("、", after.Select(s => $"step{s.StepNo} {s.ServiceCode}（{s.BranchTxnStatusText}）")))}</td></tr>");
            sb.Append($"<tr><td>核心业务留痕</td><td>{(a.BizRows.Count > 0 ? "有 " + a.BizRows.Count + " 行" : "无 —— 交易回滚，业务层不落账")}</td></tr>");
            sb.Append("</tbody></table>");

            sb.Append("<h3>7.3 配置一致性核对（run_log 实际 vs 配置）</h3>");
            var mismatch = a.Steps.Where(s => s.RouteCheck.Length > 0).ToList();
            if (mismatch.Count == 0) sb.Append("<div class=\"ok\">本笔所有步骤的 target_system_id 在调用定义里都能对上，没有发现“配置与实际不一致”。</div>");
            else
            {
                sb.Append("<table><thead><tr><th>步骤</th><th>服务</th><th>实际目标系统</th><th>核对结论</th></tr></thead><tbody>");
                foreach (var s in mismatch) sb.Append($"<tr class=\"hl\"><td>{s.StepNo}</td><td>{E(s.ServiceCode)}</td><td>{E(s.TargetSystemId)}</td><td>{E(s.RouteCheck)}</td></tr>");
                sb.Append("</tbody></table>");
                sb.Append("<p class=\"note\">排查顺序：先看断点步骤的 <code>run_log.target_system_id</code>，再对 <code>tp_service_invoke_definition.target_system_id</code>，最后看 <code>kapp_sw_service_definition.sw_route_type</code> 是否被强制直通老核心。</p>");
            }

            if (bad.Outbound == true)
                sb.Append("<div class=\"f warn\"><div class=\"t\">本步是 outbound=true 的外呼</div><div class=\"d\">outbound=true 表示引擎按“发送异常则认为老核心”兜底外呼（G 执行器 SwOnlineInvokeRemoteServiceExecutor → callOldCBS）。重点核对目标系统号是否配错：本地能提供的服务被配成跨系统调用时，目标侧通常看不到本库未提交的数据。</div></div>");

            var evidence = new List<string>();
            if (bad.Config != null) evidence.Add($"断点服务登记：{bad.Config.Db}.tp_online_service_in txn_mode={bad.Config.TxnMode}　登记模式={bad.Config.RegisterComLogMode}　超时={bad.Config.Timeout}");
            if (bad.RouteRaw.Length > 0) evidence.Add($"路由原文：{bad.RouteRaw}");
            if (m.Diff.Count > 0) evidence.Add("与对照笔的逐项差异见 6.4 表（红行即差异项）");
            sb.Append($"<div class=\"f info\"><div class=\"t\">证据</div><div class=\"d\"></div><ul>{string.Join("", evidence.Select(x => $"<li>{E(x)}</li>"))}</ul></div>");
        }
        sb.Append("</div>");

        /* ================= 八、SIT 排查清单 ================= */
        sb.Append("<h2>八、SIT 排查清单（可复用，按顺序走）</h2><div class=\"card\"><ol class=\"chk\">");
        sb.Append($"<li><b>① 定位交易</b>：<code>tb_online_in_log</code> 按 <code>trans_track_no</code>（必带 <code>partition_date</code>）查；本笔 status={E(t.Status)}（{E(t.StatusText)}）、global_txn_status={E(t.GlobalTxnStatus)}（{E(t.GlobalTxnStatusText)}）。失败 + 05（回滚成功）说明业务已回滚干净。</li>");
        sb.Append($"<li><b>② 定位断点</b>：<code>tb_online_run_log</code> 按 step_no 排序，{(bad == null ? "本笔没有失败步骤" : $"最后一条带错误码的是 step{bad.StepNo}（{E(bad.ServiceCode)} → {E(bad.ResponseCode)} {E(bad.ResponseInfo)}）")}；<code>branch_txn_status</code> 判分支结局（01 提交成功 / 02 提交失败 / 03 回滚成功 / 04 回滚失败）。</li>");
        sb.Append("<li><b>③ 看是否被兜底外呼</b>：解析 <code>route_mapping_element_info</code> 的 <code>outbound</code>；为 true 即走老核心 / G 通道，重点查目标系统配置。</li>");
        sb.Append("<li><b>④ 核对路由配置</b>：<code>tp_service_invoke_definition.target_system_id</code> 必须与 <code>run_log.target_system_id</code> 一致，且应为有效系统（dept / comm / tiac / ctrt / card / loan / pcct / pdct / cfct / aggr …）。</li>");
        sb.Append($"<li><b>⑤ 核对服务登记</b>：<code>tp_online_service_in</code> 的 txn_mode（R/A/C/D）、timeout、enable_flag、confirm_fail_strategy；<b>跨系统服务要去对方库查</b>（本笔涉及 {a.ServiceCfg.Select(s => s.Db).Distinct().Count()} 个库）。</li>");
        sb.Append("<li><b>⑥ 排除直通老核心</b>：<code>kapp_sw_service_definition.sw_route_type=1(DIRECT_LEGACY_CBS)</code> 会强制走老核心。</li>");
        sb.Append($"<li><b>⑦ 确认补偿动作</b>：同 <code>global_business_track_no</code> 下应有 <code>/tXCService/rollback_X</code> 记录（D 模式失败必回滚）。本笔接入记录共 {a.InLogRows.Count} 条。</li>");
        sb.Append($"<li><b>⑧ 校验业务是否真落账</b>：用 <code>kapb_txn_log</code> 按 <code>rqst_rung_num = global_business_track_no</code> 关联；本笔留痕 <b>{(t.KapbRows > 0 ? t.KapbRows + " 行" : "0 行")}</b>。查不到属正常（失败交易不落账）；若 status=01 却查不到才是落账异常。<b>注意按模块库分片</b>。</li>");
        sb.Append($"<li><b>⑨ 报文可见性</b>：<code>register_com_log_mode ∈ {{2,3}}</code> 才有 <code>tb_online_in_log_sub.request_data</code>；本次探测：{E(SubProbeNote(a))}</li>");
        sb.Append("<li><b>⑩ 配置变更回溯</b>：库里若有 <code>_MMDD</code> 备份表，把最接近故障时间的备份与现行表对比，这是“是不是配置改过”最快的证据。</li>");
        sb.Append("</ol></div>");

        /* ================= 九、表与代码索引 ================= */
        sb.Append("<h2>九、表与代码索引</h2><table><thead><tr><th>类别</th><th>对象 / 文件</th><th>说明</th></tr></thead><tbody>");
        foreach (var tb in a.Tables.GroupBy(x => new { x.Role, x.Db, x.Table }).Select(g => g.First()).OrderBy(x => LayerOrder(x.Role)))
        {
            var meta = TableMeta.TryGetValue(tb.Role, out var mm) ? mm : ("", "");
            sb.Append($"<tr><td>{E(Roles.Cn(tb.Role))}</td><td><code>{E(tb.Db)}.{E(tb.Table)}</code></td><td>{E(meta.Item2)}{(tb.Columns.Count > 0 ? $"（{tb.Columns.Count} 列）" : "")}{(tb.HasValue ? "，本交易有取值" : "")}{(tb.RowCount > 0 ? $"，{tb.RowCount} 行" : "")}</td></tr>");
        }
        if (a.Flow.File.Length > 0)
            sb.Append($"<tr><td>流程定义</td><td><code>{E(a.Flow.File)}</code></td><td>flowtrans：服务节点 + case + method</td></tr>");
        foreach (var c in a.Code.Where(x => x.Kind == "class").Take(30))
            sb.Append($"<tr><td>实现类{(c.ForService.Length > 0 ? "（step " + E(StepOf(a, c.ForService)) + "）" : "")}</td><td><code>{E(c.Path)}</code></td><td>{E(c.Class)} 第 {c.Line} 行{(c.MethodLine > 0 ? $"，方法第 {c.MethodLine} 行" : "")}</td></tr>");
        sb.Append("</tbody></table>");

        /* ================= 十、附录 SQL ================= */
        sb.Append("<h2>十、附录：本次执行的 SQL（证据）</h2>");
        sb.Append("<div class=\"note\">全部为参数化查询；SQL 文本不含口令与个人数据值。</div>");
        sb.Append("<table><thead><tr><th>库</th><th>行数</th><th>耗时</th><th>SQL</th></tr></thead><tbody>");
        foreach (var q in a.Queries)
            sb.Append($"<tr><td>{E(q.Db)}</td><td>{q.Rows}</td><td>{q.Ms} ms</td><td><code>{E(q.Sql)}</code>{(q.Error.Length > 0 ? $"<div class=\"bad\">{E(q.Error)}</div>" : "")}</td></tr>");
        sb.Append("</tbody></table>");

        if (a.Warnings.Count > 0)
        {
            sb.Append("<h2>十一、运行告警</h2><div class=\"card\"><ul>");
            foreach (var w in a.Warnings) sb.Append($"<li>{E(w)}</li>");
            sb.Append("</ul></div>");
        }

        sb.Append($"<p class=\"sub\" style=\"margin-top:26px\">数据源：{E(a.Target)}　·　扫描 {a.DatabasesScanned.Count} 个库　·　{string.Join("　", a.Stats.Select(kv => $"{E(kv.Key)}={E(kv.Value)}"))}<br>由 Hermes DBX 插件「交易流水分析」生成 · {E(a.StartedAt)} · runId {E(a.RunId)}</p>");
        sb.Append(DetailModal(blobs));
        sb.Append("</div></body></html>");
        return sb.ToString();
    }

    /* ---------------- 小工具 ---------------- */

    static void Kv(StringBuilder sb, string k, string html) => sb.Append($"<div class=\"kv\"><b>{E(k)}</b><span>{html}</span></div>");

    /// <summary>长值（JSON 报文等）在表格里只显示一段，全文挂到弹窗，避免把表格撑变形。</summary>
    static string Cell(List<string[]> blobs, string v, string name = "")
    {
        if (v.Length <= 140) return E(v);
        int i = blobs.FindIndex(x => x[1] == v);          // 同一份报文多步共用，只存一份
        if (i < 0) { blobs.Add(new[] { name, v }); i = blobs.Count - 1; }
        string size = v.Length >= 1024 ? (v.Length / 1024.0).ToString("0.0") + " KB" : v.Length + " 字符";
        return $"<span class=\"clip\">{E(v.Substring(0, 140))}…</span> <button class=\"jt\" data-i=\"{i}\">查看全文</button> <span class=\"sub\">{size}</span>";
    }

    /// <summary>报告自带的“详情”弹窗：JSON 格式化（失败就原样）+ 复制 + Esc/遮罩关闭。</summary>
    static string DetailModal(List<string[]> blobs)
    {
        if (blobs.Count == 0) return "";
        string json = System.Text.Json.JsonSerializer.Serialize(blobs);
        return $@"<div id=""jm"" class=""jm hidden""><div class=""jb"">
  <div class=""jh""><span id=""jt"">完整内容</span>
    <span><button id=""jc"" class=""jbtn"">复制</button> <button id=""jx"" class=""jbtn"">关闭</button></span></div>
  <div class=""js"" id=""jh2""></div>
  <pre id=""jp""></pre></div></div>
<script>
(function(){{
  window.__JV = {json};
  var m = document.getElementById('jm'), p = document.getElementById('jp'), h = document.getElementById('jh2');
  function fmt(s) {{ try {{ return JSON.stringify(JSON.parse(s), null, 2); }} catch (e) {{ }}
    var o = '', ind = 0, inStr = false, esc = false;
    for (var i = 0; i < s.length; i++) {{
      var ch = s[i];
      if (inStr) {{ o += ch; if (esc) esc = false; else if (ch === '\\') esc = true; else if (ch === '""') inStr = false; continue; }}
      if (ch === '""') {{ inStr = true; o += ch; continue; }}
      if (ch === '{{' || ch === '[') {{ ind++; o += ch + String.fromCharCode(10) + '  '.repeat(ind); continue; }}
      if (ch === '}}' || ch === ']') {{ ind = Math.max(0, ind - 1); o += String.fromCharCode(10) + '  '.repeat(ind) + ch; continue; }}
      if (ch === ',') {{ o += ',' + String.fromCharCode(10) + '  '.repeat(ind); continue; }}
      if (ch === ':') {{ o += ': '; continue; }}
      o += ch;
    }}
    return o;
  }}
  document.addEventListener('click', function (ev) {{
    var b = ev.target.closest ? ev.target.closest('button.jt') : null;
    if (b) {{
      var it = window.__JV[+b.getAttribute('data-i')] || ['', ''], v = it[1] || '', t = fmt(v);
      document.getElementById('jt').textContent = (it[0] ? it[0] + ' — ' : '') + '完整内容';
      var ok = true; try {{ JSON.parse(v.trim()); }} catch (e) {{ ok = false; }}
      h.textContent = '共 ' + v.length + ' 字符 · ' + (ok ? '已按 JSON 格式化' : (t.indexOf(String.fromCharCode(10)) >= 0 ? 'JSON 不完整（可能被截断），已按结构换行整理' : '按原样显示')) + ' · 可直接复制';
      p.textContent = t; m.classList.remove('hidden'); return;
    }}
    if (ev.target === m || ev.target.id === 'jx') m.classList.add('hidden');
  }});
  document.addEventListener('keydown', function (ev) {{ if (ev.key === 'Escape') m.classList.add('hidden'); }});
  document.getElementById('jc').addEventListener('click', function () {{
    var t = p.textContent, btn = document.getElementById('jc');
    function ok() {{ btn.textContent = '已复制 ✓'; setTimeout(function () {{ btn.textContent = '复制'; }}, 1200); }}
    if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(t).then(ok, ok);
    else {{ var ta = document.createElement('textarea'); ta.value = t; document.body.appendChild(ta); ta.select();
      try {{ document.execCommand('copy'); }} catch (e) {{}} ta.remove(); ok(); }}
  }});
}})();
</script>";
    }

    static int LayerOrder(string role) => role switch
    {
        Roles.InLog => 1,
        Roles.InSub => 2,
        Roles.RunLog => 3,
        Roles.RunSub => 4,
        Roles.ServiceIn => 5,
        Roles.InvokeDef => 6,
        Roles.SwRoute => 7,
        Roles.BizLog => 8,
        _ => 9,
    };

    static void Layer(StringBuilder sb, Analysis a, string title, string[] roles)
    {
        sb.Append($"<div class=\"layer\"><div class=\"lt\">{E(title)}</div><div class=\"tbls\">");
        foreach (var role in roles)
        {
            var plan = a.TablePlan.FirstOrDefault(p => p.Role == role);
            if (plan == null) continue;
            var doc = a.Tables.FirstOrDefault(x => x.Role == role);
            long hit = role switch
            {
                Roles.InLog => a.InLogRows.Count,
                Roles.RunLog => a.RunLogRows.Count,
                Roles.InSub or Roles.RunSub => a.SubProbes.Where(x => plan.Table == x.Table).Sum(x => (long)x.Rows),
                Roles.ServiceIn => a.ServiceCfg.Count,
                Roles.InvokeDef => a.InvokeCfg.Count,
                Roles.SwRoute => a.SwRouteCfg.Count,
                Roles.BizLog => a.BizRows.Count,
                _ => 0,
            };
            var meta = TableMeta.TryGetValue(role, out var mm) ? mm : ("", plan.Note);
            string rows = doc != null && doc.Counted ? $"{doc.RowCount} 行" : "未取到行数";
            string hitTxt = hit > 0 ? $"<b class=\"ok\">本交易 {hit} 行</b>"
                          : (role == Roles.InSub || role == Roles.RunSub ? "<b class=\"bad\">本交易 0 行</b>" : "<b class=\"mut\">本交易 0 行</b>");
            sb.Append($"<div class=\"tbl\"><b>{E(plan.Table)}</b> <span class=\"sub\">{rows}</span><br><span class=\"sub\">{E(meta.Item2)}<br>PK: {E(meta.Item1)}<br>{hitTxt}{(doc != null && doc.Columns.Count > 0 ? $"　{doc.Columns.Count} 列" : "")}</span></div>");
        }
        sb.Append("</div></div>");
    }

    static string ColumnsTable(List<DbRow> rows, string[] keys)
    {
        var sb = new StringBuilder();
        sb.Append("<table><thead><tr>");
        foreach (var k in keys) sb.Append($"<th>{E(k)}</th>");
        sb.Append("</tr></thead><tbody>");
        foreach (var r in rows.Take(60))
        {
            sb.Append("<tr>");
            foreach (var k in keys)
                sb.Append($"<td>{(k == "db" ? E(r.Db) : E(Val(r.V, k)))}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    static string Val(Dictionary<string, object?> v, string k) => v.TryGetValue(k, out var x) && x != null ? Convert.ToString(x) ?? "" : "";

    static string StepOf(Analysis a, string serviceCode)
    {
        var s = a.Steps.FirstOrDefault(x => x.ServiceCode == serviceCode);
        return s == null ? "-" : s.StepNo.ToString();
    }

    static string LocalFlag(StepInfo s)
    {
        var i = s.RouteRaw.IndexOf("\"localInvokeFlag\"", StringComparison.Ordinal);
        if (i < 0) return s.LocalInvokeFlag.HasValue ? (s.LocalInvokeFlag.Value ? "true" : "false") : "-";
        int c = s.RouteRaw.IndexOf(':', i);
        if (c < 0) return "-";
        int end = s.RouteRaw.IndexOfAny(new[] { ',', '}' }, c + 1);
        return end > c ? s.RouteRaw.Substring(c + 1, end - c - 1).Trim() : "-";
    }

    static string InvokeTargetNote(Analysis a, StepInfo s)
    {
        var row = a.InvokeCfg.FirstOrDefault(r => Val(r.V, "internal_service_code") == s.ServiceCode);
        if (row == null) return "";
        string tgt = Val(row.V, "target_system_id");
        return tgt.Length == 0 ? "" : $"（调用定义里是 <b class=\"{(tgt == s.TargetSystemId ? "ok" : "bad")}\">{E(tgt)}</b>）";
    }

    static string SubProbeNote(Analysis a)
    {
        if (a.SubProbes.Count == 0) return "本套环境没有报文子表或不需检查。";
        return string.Join("；", a.SubProbes.GroupBy(x => x.Table).Select(g => $"{g.Key} {g.Sum(x => x.Rows)} 行（{g.Count()} 个库）"));
    }

    /// <summary>紧凑 JSON：把路由原文折行，便于在报告里读。</summary>
    static string Pretty(string json)
    {
        if (json.Length == 0) return "";
        var s = json.Replace("\",\"", "\",\n \"");
        return s.Length > 900 ? s.Substring(0, 900) + "…" : s;
    }

    /// <summary>只留时间部分，日期与标签栏太长。</summary>
    static string Short(string t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        int i = t.IndexOf(' ');
        return i > 0 && t.Length > i + 12 ? t.Substring(i + 1, Math.Min(12, t.Length - i - 1)) : t;
    }

    /// <summary>20260805152732336 → 2026-08-05 15:27:32.336。</summary>
    static string FmtRaw(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length >= 17 && s.All(char.IsDigit))
            return $"{s.Substring(0, 4)}-{s.Substring(4, 2)}-{s.Substring(6, 2)} {s.Substring(8, 2)}:{s.Substring(10, 2)}:{s.Substring(12, 2)}.{s.Substring(14, 3)}";
        return s;
    }

    static long ParseTime(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim();
        if (s.Length >= 17 && s.All(char.IsDigit) && long.TryParse(s.Substring(0, 17), out var n)) return n;
        if (DateTime.TryParse(s, out var dt)) return long.Parse(dt.ToString("yyyyMMddHHmmssfff"));
        return 0;
    }
}
