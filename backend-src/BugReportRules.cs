using System.Text;

namespace SqlChangeRequest;

/// <summary>
/// 缺陷定性（D1~X6）：关键词规则初判 + 缺陷类型强先验。
/// 说明：这是“机器初判”，报告里同时给出命中的关键词作为依据，人工可覆盖。
/// </summary>
public sealed partial class Service
{
    internal sealed class BugVerdict
    {
        public string Code = "", Label = "", Rule = "", Basis = "";
        public int Score;
        public bool Manual;
        public List<string> Hits = new();
    }

    /// <summary>编码 / 名称 / 判定要点（报告附录原样引用）/ 关键词。</summary>
    internal static readonly (string Code, string Label, string Rule, string[] Keys)[] BugVerdictRules =
    {
        ("D1", "功能实现错误",
         "有基线需求或详细设计作依据，但系统行为与之不符：流程走不通、状态机错误、分支/边界/空值处理错、异常未捕获或事务未回滚。可稳定复现，且已排除环境与数据原因",
         new[] { "流程", "状态机", "分支", "边界", "空值", "空指针", "未捕获", "未回滚", "事务", "回滚", "异常", "走不通", "无法提交", "卡死", "报错", "校验未生效", "未生效", "不支持", "不正确", "不符合逻辑", "逻辑错误" }),
        ("D2", "账务与计算错误",
         "唯一判据是「账能不能对上」：借贷不平、总分/账实不符、重复记账、冲正不完整；利息/罚息/汇率折算/手续费/税额/分摊/尾差的舍入规则与需求不符",
         new[] { "借贷不平", "不平", "总分", "账实", "对不上", "重复记账", "冲正", "利息", "罚息", "汇率", "折算", "手续费", "税额", "分摊", "尾差", "舍入", "精度", "余额错", "多扣", "少扣", "差额", "金额错误" }),
        ("D3", "数据与迁移错误",
         "写入数据库、转换或迁移后的数据与源不一致：字段映射错、长度截断、字符集乱码、金额单位（分/元）混用、日期格式错；迁移后余额或账户结构不平；新旧核心并行跑批有差异",
         new[] { "截断", "乱码", "字符集", "字段映射", "映射错", "分与元", "单位", "日期格式", "迁移", "存量", "并行", "跑批", "数据不一致", "落库", "写入错误", "长度不够", "超长", "编码错" }),
        ("D4", "接口与联调错误",
         "与接口基线文档（报文结构、字段长度、必输项、错误码）不一致；幂等/重发/超时/冲正联动缺失导致重复或丢失；日间或日终对账差异未按规则自动处理",
         new[] { "接口", "报文", "字段长度", "必输", "错误码", "幂等", "重发", "重复请求", "超时", "单边账", "对账", "联调", "上游返回", "返回码", "接口文档", "通讯" }),
        ("D5", "性能与容量",
         "功能正确但达不到性能基线：单笔响应超 SLA、批处理超窗口、高并发下失败或数据错乱、生产量级数据下不可用",
         new[] { "性能", "慢", "超时", "响应时间", "并发", "批处理", "窗口", "sla", "卡顿", "大批", "内存溢出", "cpu", "容量", "十万", "十万笔", "延迟" }),
        ("D6", "安全、权限与合规",
         "违反内控或监管要求：越权访问/操作、双人复核可绕过、敏感信息明文展示或落日志、审计日志缺失不可追溯、监管报送口径与规则不符",
         new[] { "越权", "权限", "复核", "授权", "明文", "脱敏", "日志", "审计", "合规", "监管", "报送", "1104", "内控", "双人", "泄露", "绕开" }),
        ("D7", "参数配置错误",
         "程序逻辑无误，参数或配置与业务基线不符：利率表、费率表、产品参数、机构、柜员、权限参数、业务开关",
         new[] { "参数", "配置", "利率表", "费率", "机构号", "柜员", "开关", "未配置", "参数表", "字典", "维护" }),
        ("R1", "需求问题",
         "实现与业务预期不一致，且无法从需求基线得到唯一结论：①基线无描述 ②表述歧义 ③两条需求互斥。判据是可追溯性",
         new[] { "需求未提", "需求未描述", "无需求", "未明确", "歧义", "不一致", "需求冲突", "sow", "需求文档", "原型", "没有说明" }),
        ("R2", "需求变更",
         "需求基线冻结后提出的新增或修改诉求（凭变更单流转），不计缺陷、不计乙方工作量",
         new[] { "需求变更", "新增需求", "变更单", "范围外", "改为", "新增功能", "需求调整" }),
        ("X1", "测试理解偏差",
         "系统实现符合基线需求与业务规则，测试方理解有误导致误判。退回时须引用需求条款号或业务规则出处",
         new[] { "理解", "误判", "测试理解", "按自然日", "t+1", "误会", "说法不一致" }),
        ("X2", "测试方式或用例错误",
         "用例设计错误、预期结果算错，或操作步骤不符合业务规范（未做授权直接提交、造数不满足前置条件）导致的异常",
         new[] { "用例", "预期结果", "步骤错误", "未授权", "造数", "手算", "预期错误", "用例设计" }),
        ("X3", "环境与数据问题",
         "被测版本未更新、配置漂移、中间件或网络异常、造数不合规、前置条件未满足；标准环境与合规数据下无法复现",
         new[] { "环境", "版本未更新", "补丁", "配置漂移", "中间件", "网络", "无法复现", "造数不合规", "前置条件", "环境问题", "服务未启动" }),
        ("X4", "上游或第三方系统问题",
         "根因位于本项目范围之外的系统（上游业务系统、渠道、监管前置、中间件或产品厂商），本项目仅被动接收错误数据或返回",
         new[] { "上游", "第三方", "渠道", "监管前置", "厂商", "前置系统", "外部系统", "非本系统", "转派" }),
        ("X5", "重复或缺信息",
         "与已有缺陷同根因同现象（合并处理）；或缺交易流水号、时间戳、账号、日志、截图、复现步骤，无法定位",
         new[] { "重复", "重复提报", "缺信息", "无流水", "无日志", "无截图", "无法定位", "复现步骤", "信息不足", "描述不清" }),
        ("X6", "非缺陷项",
         "优化建议（界面/易用性/体验）、实现符合基线但业务不接受（As-Designed，需甲方书面确认）、超出合同或需求范围的功能诉求",
         new[] { "优化", "建议", "体验", "易用", "界面美化", "as-designed", "按设计", "范围外", "新增报表", "后续优化" }),
    };

    /// <summary>缺陷类型编码 → 先验定性（权重最大，用来纠偏关键词误判）。</summary>
    internal static readonly Dictionary<string, string> BugVerdictByType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["10801"] = "X6", ["10802"] = "D1", ["10803"] = "D1", ["10804"] = "D1", ["10805"] = "D1",
        ["10806"] = "D1", ["10807"] = "D3", ["10808"] = "X3", ["10809"] = "D1", ["10812"] = "D2",
        ["10813"] = "D6", ["10814"] = "D1", ["10815"] = "D1", ["10816"] = "R2", ["10820"] = "D6",
        ["10821"] = "D6", ["10823"] = "X3", ["10824"] = "D1", ["10826"] = "X3", ["10828"] = "D4",
        ["10829"] = "D1", ["10830"] = "D6", ["10831"] = "D1", ["10832"] = "D1",
    };

    static readonly string[] BugVerdictPriority =
    {
        "D2", "D3", "D4", "D5", "D6", "D7", "D1", "R1", "R2", "X1", "X2", "X3", "X4", "X5", "X6",
    };

    internal static string BugManualVerdictLabel(string code) =>
        BugVerdictRules.FirstOrDefault(r => r.Code == code).Label ?? "";

    public object BugVerdictOptions() => new
    {
        items = BugVerdictRules.Select(r => new { code = r.Code, label = r.Label, rule = r.Rule }).ToArray()
    };

    internal static BugVerdict BugClassify(string title, string desc, string solution, string typeCode,
        string manualVerdict = "", string manualVerdictNote = "")
    {
        var manual = BugVerdictRules.FirstOrDefault(r => r.Code == manualVerdict);
        if (manual.Code != null)
            return new BugVerdict
            {
                Code = manual.Code, Label = manual.Label, Rule = manual.Rule, Manual = true,
                Basis = "人工定性：" + (string.IsNullOrWhiteSpace(manualVerdictNote) ? "未填写说明" : manualVerdictNote)
            };
        string t = (title ?? "").ToLowerInvariant();
        string d = (desc ?? "").ToLowerInvariant();
        string s = ((solution ?? "") + " " + (desc ?? "")).ToLowerInvariant();
        var score = new Dictionary<string, int>(StringComparer.Ordinal);
        var hits = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var rule in BugVerdictRules)
        {
            int sc = 0;
            var hit = new List<string>();
            foreach (var k in rule.Keys)
            {
                string kk = k.ToLowerInvariant();
                int c = CountOf(t, kk) * 3 + CountOf(d, kk) * 2 + CountOf(s, kk);
                if (c > 0) { sc += c; if (hit.Count < 6) hit.Add(k); }
            }
            score[rule.Code] = sc;
            hits[rule.Code] = hit;
        }
        string tc = (typeCode ?? "").Trim();
        if (BugVerdictByType.TryGetValue(tc, out var prior))
            score[prior] = (score.TryGetValue(prior, out var v0) ? v0 : 0) + 8;

        string best = BugVerdictPriority.OrderByDescending(c => score.TryGetValue(c, out var v) ? v : 0)
            .ThenBy(c => Array.IndexOf(BugVerdictPriority, c)).First();
        int bestScore = score.TryGetValue(best, out var bs) ? bs : 0;
        var rule2 = BugVerdictRules.First(r => r.Code == best);
        var verdict = new BugVerdict
        {
            Code = rule2.Code, Label = rule2.Label, Rule = rule2.Rule,
            Score = bestScore,
            Hits = hits.TryGetValue(best, out var hh) ? hh : new List<string>(),
        };
        if (bestScore <= 0)
        {
            verdict.Basis = "未命中判定关键词，暂按「功能实现错误」初判，需人工确认";
        }
        else
        {
            string byType = BugVerdictByType.TryGetValue(tc, out var p2) && p2 == best ? "（缺陷类型编码 " + tc + " 支持）" : "";
            verdict.Basis = "命中关键词：" + string.Join("、", verdict.Hits) + byType;
        }
        return verdict;
    }

    static int CountOf(string hay, string needle)
    {
        if (string.IsNullOrEmpty(hay) || string.IsNullOrEmpty(needle)) return 0;
        int n = 0, i = 0;
        while ((i = hay.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
