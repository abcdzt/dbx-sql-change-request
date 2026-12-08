"""从 Store.cs 生成「完整数据库结构及作用」文档：表/列/默认值/主键/索引 + 人工补充的作用说明。"""
import io, os, re

STORE = r"D:\600-code\dbx-plugs\sqlcr\backend-src\Store.cs"
OUT = r"D:\600-code\dbx-plugs\sqlcr\docs\数据库结构.md"
src = io.open(STORE, encoding="utf-8", newline=None).read()

# ---------- 解析 create table if not exists ----------
tables = []          # [(name, [(col, type, extra)], [constraints])]
for m in re.finditer(r'"create table if not exists (\w+) \((.*?)\)"', src, re.S):
    name, body = m.group(1), m.group(2)
    body = body.replace("\\r", " ").replace("\\n", " ")
    parts = [p.strip() for p in body.split(",")]
    cols, cons = [], []
    for p in parts:
        if not p:
            continue
        low = p.lower()
        if low.startswith(("primary key", "unique", "key ", "index ", "constraint", "foreign key")):
            cons.append(p)
            continue
        mm = re.match(r"(\w+)\s+([a-zA-Z]+(?:\([\d,]+\))?)(.*)$", p)
        if not mm:
            continue
        cols.append((mm.group(1), mm.group(2), mm.group(3).strip()))
    tables.append((name, cols, cons))

# ---------- PatchColumns（后补列） ----------
patch = {}
for m in re.finditer(r'"alter table (\w+) add column (\w+) ([^"]+)"', src):
    patch.setdefault(m.group(1), {})[m.group(2)] = m.group(3)

# ---------- IndexDefs ----------
idx = {}
for m in re.finditer(r'\("(\w+_idx)", "(\w+)", "([^"]+)"\)', src):
    idx.setdefault(m.group(2), []).append((m.group(1), m.group(3)))

PURPOSE = {
 "scr_user": "用户与角色（roles 逗号分隔：admin/requester/approver/executor），口令只存 PBKDF2 散列",
 "scr_env": "环境与策略（级别、默认目标地址、审批票数、DDL/DML 开关、禁词）",
 "scr_env_db": "环境 × 模块 × 分片库：每个模块（含各分片）一条库记录，可单独覆盖 地址/端口/账号/口令/流程",
 "scr_flow": "审批流：审批人名单（JSON 用户 id）、执行人、规则 all/any",
 "scr_level": "环境级别字典（dev/sit/psit/uat/迁移…）",
 "scr_module": "业务模块字典（dept/card/cfct…）",
 "scr_pipeline": "流程申请配置（按流程批量申请时一键铺好的 环境顺序 + 模块）",
 "scr_request": "申请单（子单）：一次变更针对 1 个环境的 N 个库，含 SQL、哈希、状态、审批票数",
 "scr_rollout": "批量链父单：一条链 = 同一份 SQL 按环境顺序下发，子单在 scr_request",
 "scr_action": "流转/检核记录（submit/check/approve/reject/withdraw/cancel/execute/execute_error/skip…）",
 "scr_exec_log": "逐条执行明细（每库每语句一行，最大的表）",
 "scr_exec_progress": "执行进度（一单一行，10 秒覆盖写，用于断点续看）",
 "scr_table_change": "表结构变更日志（原型）：执行 DDL 时记录目标表的前后列结构与差异",
 "scr_meta": "元信息（schema_version = 插件版本，用于结构自检对齐）",
 "scr_audit": "操作审计（登录、建单、审批、执行、配置变更、导入导出）",
 "bug_project": "缺陷所属项目（来自平台 bPName）",
 "bug_scenario": "项目下的测试场景（平台 bTestScenceName）",
 "bug_import_batch": "缺陷导入批次（文件、行数统计、状态、操作人）",
 "bug_defect": "缺陷明细（平台字段映射 + 本地备注/测试阶段 + src_id=平台 bugId）",
 "bug_config": "内网拉取配置（地址/加密 Token/分页/自动拉取/详情链接模板），单行 id='pull'",
 "bug_dict": "缺陷编码字典（状态/等级/类型/测试类型 编码 → 中文），内置 36 条默认",
}
COLNOTE = {
 "id": "主键（32 位随机串，不用自增，便于多端生成/导入）",
 "username": "登录名",
 "display_name": "显示名（界面统一显示「显示名（用户名）」）",
 "pwd_hash": "PBKDF2-SHA256 散列（60000 轮 / 16B 盐 / 32B 密钥）",
 "roles": "角色，逗号分隔",
 "enabled": "1 启用 / 0 停用",
 "must_change_pwd": "1 = 首次登录必须改密码",
 "code": "业务编码（环境标识/级别代码/模块代码）",
 "name": "名称",
 "level": "环境级别（引用 scr_level.code）",
 "conn_name": "目标库连接名（历史字段，现优先用 host/port/user）",
 "conn_host": "默认目标地址（环境级，可被库级覆盖）",
 "conn_port": "默认端口",
 "conn_user": "默认账号",
 "conn_pwd_enc": "默认口令密文（AES-GCM 共享密文，跨机可解）",
 "db_name": "默认库名（批量下发时按环境取该模块的库）",
 "required_approvals": "需要几票（由流程算，保存环境时覆盖）",
 "executor_required": "是否必须由流程指定执行人",
 "allow_ddl": "1 允许 DDL",
 "allow_dml": "1 允许 DML",
 "forbid_patterns": "禁词/禁用模式（正则，命中即拒绝）",
 "sort_no": "排序",
 "remark": "备注",
 "created_at": "创建时间（字符串 yyyy-MM-dd HH:mm:ss，由程序生成）",
 "created_by": "创建人",
 "updated_at": "更新时间",
 "env_id": "所属环境",
 "env_code": "环境标识（冗余，列表/审计直接显示）",
 "module_code": "模块代码（多模块时逗号拼接）",
 "module_name": "模块名称",
 "module_codes": "流程配置里多选的模块（JSON 数组）",
 "shard": "分片号（0=不分片）",
 "host": "该库专用地址（覆盖环境级）",
 "port": "该库专用端口",
 "user": "该库专用账号",
 "pwd_enc": "该库专用口令密文",
 "flow_id": "绑定的审批流（模块级：同模块各分片共用）",
 "req_no": "单号 SCR-yyyyMMdd-nnn",
 "title": "变更任务名称（人工填写，必填）",
 "sql_text": "变更脚本（MySQL text，上限 65535 字节 ≈ 800-900 行）",
 "rollback_sql": "回滚/应对 SQL",
 "reason": "变更原因",
 "applicant": "申请人",
 "status": "状态：draft/pending/approved/running/executed/failed/rejected/cancelled",
 "sql_hash": "提交时 sha256(sql_text)，执行与预演都校验",
 "approvals": "已获票数（去重审批人）",
 "stmt_count": "语句条数",
 "exec_at": "执行时间",
 "exec_by": "执行人",
 "exec_result": "执行结果摘要",
 "exec_affected": "影响行数汇总",
 "rollout_id": "所属批量链（父单）",
 "rollout_seq": "在链中的第几环（=环境顺序）",
 "db_names": "本次目标的库清单（JSON 数组）",
 "tables_json": "变更范围声明（勾选的表，JSON；界面已不传，老单仍校验）",
 "request_id": "所属单据",
 "action": "动作码：draft/submit/check/approve/reject/withdraw/cancel/execute/execute_error/execute_failed/skip",
 "actor": "操作人",
 "role": "操作人角色（快照）",
 "comment": "说明（检核摘要也写这里）",
 "at": "时间",
 "seq_no": "第几条语句",
 "stmt_type": "语句类型（SELECT/ALTER/INSERT…）",
 "statement_text": "语句原文（执行明细）",
 "duration_ms": "耗时",
 "connect_ms": ">0 真实建连耗时 / -1 复用连接 / 0 老记录",
 "error": "错误原文",
 "db_index": "第几个库",
 "db_total": "共几个库",
 "seq": "第几条语句",
 "stmt_total": "共几条语句",
 "elapsed_sec": "已耗时",
 "k": "键（schema_version）",
 "v": "值",
 "target": "目标（单号/环境/库，多库逗号拼接）",
 "detail": "详情",
 "flow_no": "流程编号 FLOW-xxx",
 "approvers": "审批人（JSON 用户 id 数组）",
 "executor_id": "执行人（用户 id）",
 "rule": "计票规则 all=全部 / any=任一",
 "env_ids": "按流程申请的 环境顺序（JSON 数组，有顺序）",
 "child_count": "子单数量",
 "aborted_at": "撤回时间",
 "source": "批量来源：batch（批量申请）/ pipeline（流程批量申请）",
 "file_name": "文件名（内网拉取时为导出文件名）",
 "total": "总行数",
 "inserted": "新增行数",
 "updated": "更新行数",
 "failed": "失败行数",
 "skipped": "跳过行数（未选范围/中止）",
 "bug_no": "缺陷编号（平台唯一，upsert 去重键）",
 "project_id": "所属项目",
 "scenario_id": "所属测试场景",
 "batch_id": "最近一次导入批次",
 "test_type": "测试类型（平台 bBelongTest，编码）",
 "found_system": "发现系统（bFindSysName）",
 "belong_system": "所属系统",
 "description": "缺陷描述（原文换行保留）",
 "submitter": "提交人（bCreator）",
 "severity": "严重等级（编码 10601-10604）",
 "handler": "处理人（bPrincipal）",
 "bug_type": "缺陷类型（编码 108xx）",
 "close_note": "结项缺陷说明",
 "solution": "解决方案",
 "created_at_src": "平台里的创建时间（统计/趋势按它过滤）",
 "src_id": "平台内部 bugId（拼“在浏览器打开”链接）",
 "local_note": "本地备注（不回写平台）",
 "test_phase": "测试阶段（SIT-第2轮 等）",
 "imported_at": "导入时间",
 "pm_project_id": "预留：关联交付项目",
 "pm_module_id": "预留：关联模块",
 "base_url": "内网地址",
 "token_enc": "Bearer Token（AES-GCM 共享密文；界面只显示打码预览）",
 "page_num": "导出分页页码",
 "page_size": "导出每页条数",
 "bp_name": "项目筛选 bPName",
 "detail_url": "缺陷详情链接模板（{base}/{bugId}/{bugNo}）",
 "auto_enabled": "1 = 定时自动拉取",
 "auto_minutes": "自动拉取间隔（分钟，默认 5）",
 "last_run_at": "上次拉取时间",
 "last_state": "上次结果 done/error",
 "last_result": "上次结果摘要（含首个错误）",
 "kind": "字典类别 status/severity/type/testtype",
 "label": "中文名",
 "batch_no": "预留批次号",
}

lines = []
A = lines.append
import json
VER = json.load(io.open(os.path.join(os.path.dirname(OUT), "..", "manifest.json"), encoding="utf-8"))["version"]
A("# 数据库结构说明（审核库）")
A("")
A(f"> 由 `backend-src/Store.cs` 的建表 DDL + 历史补列 + 索引定义自动生成，与插件版本 **{VER}** 对应。")
A("> 审核库支持 **MySQL 8** 与 **SQLite**（单机），两边方言一致：主键为 32 位随机串、时间为字符串、布尔用 int。")
A("")
A(f"共 **{len(tables)} 张表**：`scr_*` {sum(1 for t in tables if t[0].startswith('scr_'))} 张（变更申请/审批/执行）+ `bug_*` {sum(1 for t in tables if t[0].startswith('bug_'))} 张（测试缺陷）。")
A("")
A("## 一、总览")
A("")
A("| # | 表 | 作用 | 主键 | 列数 | 索引 |")
A("|---|---|---|---|---|---|")
for i, (name, cols, cons) in enumerate(tables, 1):
    a = len(cols) + len(patch.get(name, {}))
    A(f"| {i} | `{name}` | {PURPOSE.get(name, '')} | `id` | {a} | {len(idx.get(name, []))} |")
A("")
A("## 二、逐表结构")
A("")
for name, cols, cons in tables:
    A(f"### `{name}`")
    A("")
    A(PURPOSE.get(name, ""))
    A("")
    if idx.get(name):
        A("索引：" + "、".join(f"`{n}`({c})" for n, c in idx[name]))
        A("")
    A("| 列 | 类型 | 约束/默认 | 说明 |")
    A("|---|---|---|---|")
    for c, t, extra in cols:
        A(f"| `{c}` | {t} | {extra or '—'} | {COLNOTE.get(c, '')} |")
    for c, d in patch.get(name, {}).items():
        A(f"| `{c}` | {d.split()[0]} | 后补列 | {COLNOTE.get(c, '')} |")
    if cons:
        A("")
        A("表级约束：" + "；".join(f"`{x}`" for x in cons))
    A("")

A("## 三、索引设计依据")
A("")
A("- 列表类查询按 `scope + 多选筛选 + order by 时间 + limit` 建复合索引（列顺序对齐 where 再 order by）；")
A("- 详情类按 `request_id`（+ `db_name, seq_no`）；")
A("- 审批门槛按 `request_id, action, actor`；")
A("- `scr_exec_log` / `scr_action` 是写入热表，**故意只保留少量索引**（索引越多写放大越狠）；")
A("- `like '%关键词%'` 用不上 B 树索引，不为它加索引。")
A("")
A("## 四、维护约定")
A("")
A("- 新增列：`Store.PatchColumns` 加一条 `alter table … add column …`，并在读写路径上自愈（`EnsureXxxColumns`）；")
A("- 改表后同步更新本文档（本文档由代码生成，重跑 `tools/gen-db-doc.py` 即可）；")
A("- **绝不删列删表**：升级只做 建表/加列/建索引/加宽，类型不一致只提示。")

io.open(OUT, "w", encoding="utf-8", newline="\n").write("\n".join(lines) + "\n")
print("wrote", OUT, "tables:", len(tables), "lines:", len(lines))
