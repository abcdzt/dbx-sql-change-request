// Store.cs —— 审核库配置 / DTO / 建表 DDL / 双方言 SQL 访问
// 说明：本文件曾被补丁脚本误清空，现从已构建的 SqlChangeRequest.dll（0.9.29 版本）反编译恢复，
//      逻辑与当时源码一致（编译 + 运行自检通过），但**原来的中文注释在反编译中丢失**。

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace SqlChangeRequest;

public static class Roles
{
	public const string Admin = "admin";

	public const string Requester = "requester";

	public const string Approver = "approver";

	public const string Executor = "executor";

	public static readonly string[] All = new string[4] { "admin", "requester", "approver", "executor" };
}
public sealed class UserDto
{
	public string Id = "";

	public string Username = "";

	public string DisplayName = "";

	public List<string> Roles = new List<string>();

	public bool Enabled = true;

	public string CreatedAt = "";

	public string CreatedBy = "";

	public bool HasPassword = true;

	public bool MustChangePwd;
}
public sealed class EnvDto
{
	public string Id = "";

	public string Code = "";

	public string Name = "";

	public string Level = "test";

	public string ConnName = "";

	public string ConnHost = "";

	public int ConnPort = 3306;

	public string ConnUser = "";

	public string ConnPwdEnc = "";

	public bool HasConnPwd;

	public string FlowId = "";

	public string FlowName = "";

	public string DbName = "";

	public int RequiredApprovals = 1;

	public int ExecutorRequired = 1;

	public bool AllowDdl = true;

	public bool AllowDml = true;

	public string ForbidPatterns = "";

	public bool Enabled = true;

	public int SortNo = 100;

	public string Remark = "";

	public string CreatedAt = "";

	public string CreatedBy = "";

	public bool ConnectionFound;

	public int DbCount;

	public string Modules = "";
}
public sealed class EnvPick
{
	public string Module = "";

	public List<string> DbNames = new List<string>();
}
public sealed class EnvDbDto
{
	public string Id = "";

	public string EnvId = "";

	public string EnvCode = "";

	public string ModuleCode = "";

	public string ModuleName = "";

	public string DbName = "";

	public int Shard;

	public string ConnName = "";

	public string Host = "";

	public int Port;

	public string User = "";

	public string PwdEnc = "";

	public bool HasPwd;

	public bool Enabled = true;

	public int SortNo = 100;

	public string Remark = "";

	public string FlowId = "";

	public string FlowName = "";

	public string CreatedAt = "";

	public string CreatedBy = "";

	public bool ConnectionFound;
}
public sealed class RequestRow
{
	public string Id = "";

	public string ReqNo = "";

	public string Title = "";

	public string EnvId = "";

	public string EnvCode = "";

	public string DbName = "";

	public string ChangeType = "ddl";

	public string Risk = "low";

	public string Applicant = "";

	public string ApplicantLabel = "";

	/// <summary>true = 这一行是"批量申请父单"（合成行），点开要进链路详情而不是申请详情</summary>
	public bool IsRollout = false;

	public string RolloutProgress = "";

	/// <summary>单次 / 批量 / 流程批量（由申请入口决定）</summary>
	public string RequestType = "";
	public int RolloutChildCount = 0;

	public string Status = "pending";

	public int Approvals;

	public string CreatedAt = "";

	public string UpdatedAt = "";

	public string ExecAt = "";

	public string ExecBy = "";

	public string ExecByLabel = "";

	public int StatementCount;

	public string Reason = "";

	public string RolloutId = "";

	public int RolloutSeq;

	public string ModuleCode = "";

	public List<string> DbNames = new List<string>();

	public List<string> Tables = new List<string>();

	public string FlowId = "";

	public int RequiredApprovals;

	public string FlowText = "";

	public string DbText => string.Join(", ", DbNames);

	public string TableText => string.Join(", ", Tables);
}
public sealed class FlowDto
{
	public string Id = "";

	public string FlowNo = "";

	public string Name = "";

	public List<string> ApproverIds = new List<string>();

	public string ExecutorId = "";            // 兼容旧字段（= 第一个执行人）

	public List<string> ExecutorIds = new List<string>();   // 多个执行人：任一人都可执行

	public List<string> ExecutorNames = new List<string>();

	public string Rule = "all";

	public bool Enabled = true;

	public string Remark = "";

	public string CreatedAt = "";

	public string CreatedBy = "";

	public List<string> ApproverNames = new List<string>();

	public string ExecutorName = "";

	public int ApproverCount;

	public int RequiredVotes;

	public bool UsedByEnv;

	public bool UsedByModule;

	public int UsedModuleCount;
}
public sealed class ModuleDto
{
	public string DefaultFlowId = "";
	public string Id = "";

	public string Code = "";

	public string Name = "";

	public int SortNo = 100;

	public int UsedCount;
}
public sealed class LevelDto
{
	public string Id = "";

	public string Code = "";

	public int SortNo = 100;

	public int UsedCount;
}
public sealed class RolloutRow
{
	public string Id = "";

	public string RolloutNo = "";

	public string Title = "";

	public string Applicant = "";

	public string ApplicantLabel = "";

	public string Status = "active";

	public int ChildCount;

	public string CreatedAt = "";

	public string UpdatedAt = "";

	public string AbortedAt = "";

	public string Progress = "";

	public List<RequestRow> Children = new List<RequestRow>();
}
public sealed class ActionRow
{
	public string Action = "";

	public string Actor = "";

	public string ActorLabel = "";

	public string Role = "";

	public string Comment = "";

	public string SqlHash = "";

	public string At = "";
}
public sealed class ExecLogRow
{
	public int SeqNo;

	public string DbName = "";

	public string StatementText = "";

	public string StmtType = "";

	public string Status = "";

	public long Affected;

	public long DurationMs;

	/// <summary>-1 = 复用已有连接（同实例多库）；>0 = 本次真实建连耗时；0 = 未记录。</summary>
	public long ConnectMs;

	public string Error = "";

	public string At = "";
}
public sealed class AuditRow
{
	public string At = "";

	public string Actor = "";

	public string ActorLabel = "";

	public string Action = "";

	public string Target = "";

	public string Detail = "";

	public string Host = "";
}
public sealed class StoreConfig
{
	public string Provider { get; set; } = "mysql";

	public string Host { get; set; } = "";

	public int Port { get; set; } = 3306;

	public string Username { get; set; } = "";

	public string PasswordEnc { get; set; } = "";

	public string ConnectionId { get; set; } = "";

	public string ConnectionName { get; set; } = "";

	public string Database { get; set; } = "";

	public string SqlitePath { get; set; } = "";

	public bool AutoCreateDatabase { get; set; } = true;

	public Dictionary<string, string> ConnAliases { get; set; } = new Dictionary<string, string>();

	public bool UseManualConnection => !string.IsNullOrWhiteSpace(Host);
}
public sealed class AuditStore
{
	private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};

	private static bool AutoCreateTried;

	public static readonly string[] Schema = new[]
	{
		"create table if not exists scr_user (\r\n            id varchar(32) not null primary key,\r\n            username varchar(64) not null,\r\n            display_name varchar(64) default '',\r\n            pwd_hash varchar(255) default '',\r\n            roles varchar(120) default 'requester',\r\n            enabled int default 1,\r\n            must_change_pwd int default 0,\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )", "create table if not exists scr_env (\r\n            id varchar(32) not null primary key,\r\n            code varchar(40) default '',\r\n            name varchar(80) default '',\r\n            level varchar(16) default 'test',\r\n            conn_name varchar(120) default '',\r\n            conn_host varchar(120) default '',\r\n            conn_port int default 3306,\r\n            conn_user varchar(80) default '',\r\n            conn_pwd_enc varchar(500) default '',\r\n            db_name varchar(120) default '',\r\n            required_approvals int default 1,\r\n            executor_required int default 1,\r\n            allow_ddl int default 1,\r\n            allow_dml int default 1,\r\n            forbid_patterns varchar(1000) default '',\r\n            enabled int default 1,\r\n            sort_no int default 100,\r\n            remark varchar(500) default '',\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )", "create table if not exists scr_request (\r\n            id varchar(32) not null primary key,\r\n            req_no varchar(40) default '',\r\n            title varchar(200) default '',\r\n            env_id varchar(32) default '',\r\n            env_code varchar(40) default '',\r\n            db_name varchar(120) default '',\r\n            change_type varchar(16) default 'ddl',\r\n            risk varchar(16) default 'low',\r\n            sql_text text,\r\n            rollback_sql text,\r\n            reason varchar(500) default '',\r\n            applicant varchar(64) default '',\r\n            status varchar(24) default 'pending',\r\n            sql_hash varchar(80) default '',\r\n            approvals int default 0,\r\n            stmt_count int default 0,\r\n            created_at varchar(32) default '',\r\n            updated_at varchar(32) default '',\r\n            exec_at varchar(32) default '',\r\n            exec_by varchar(64) default '',\r\n            exec_result varchar(1000) default '',\r\n            exec_affected int default 0\r\n        )", "create table if not exists scr_action (\r\n            id varchar(32) not null primary key,\r\n            request_id varchar(32) default '',\r\n            action varchar(24) default '',\r\n            actor varchar(64) default '',\r\n            role varchar(40) default '',\r\n            comment varchar(1000) default '',\r\n            at varchar(32) default '',\r\n            host varchar(80) default ''\r\n        )", "create table if not exists scr_exec_log (\r\n            id varchar(32) not null primary key,\r\n            request_id varchar(32) default '',\r\n            db_name varchar(120) default '',\r\n            seq_no int default 0,\r\n            statement_text text,\r\n            stmt_type varchar(24) default '',\r\n            status varchar(16) default '',\r\n            affected int default 0,\r\n            duration_ms int default 0,\r\n            connect_ms int default 0,\r\n            error varchar(1000) default '',\r\n            at varchar(32) default ''\r\n        )", "create table if not exists scr_level (\r\n            id varchar(32) not null primary key,\r\n            code varchar(40) default '',\r\n            sort_no int default 100,\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )", "create table if not exists scr_module (\r\n            id varchar(32) not null primary key,\r\n            code varchar(40) default '',\r\n            name varchar(80) default '',\r\n            sort_no int default 100,\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )", "create table if not exists scr_flow (\r\n            id varchar(32) not null primary key,\r\n            flow_no varchar(40) default '',\r\n            name varchar(80) default '',\r\n            approvers text,\r\n            executor_id varchar(32) default '',\r\n            executors text,\r\n            rule varchar(8) default 'all',\r\n            enabled int default 1,\r\n            remark varchar(300) default '',\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )", "create table if not exists scr_env_db (\r\n            id varchar(32) not null primary key,\r\n            env_id varchar(32) default '',\r\n            env_code varchar(40) default '',\r\n            module_code varchar(40) default '',\r\n            module_name varchar(80) default '',\r\n            db_name varchar(120) default '',\r\n            shard int default 0,\r\n            conn_name varchar(120) default '',\r\n            host varchar(120) default '',\r\n            port int default 0,\r\n            user varchar(80) default '',\r\n            pwd_enc varchar(500) default '',\r\n            flow_id varchar(32) default '',\r\n            enabled int default 1,\r\n            sort_no int default 100,\r\n            remark varchar(300) default '',\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )", "create table if not exists scr_rollout (\r\n            id varchar(32) not null primary key,\r\n            rollout_no varchar(40) default '',\r\n            title varchar(200) default '',\r\n            sql_text text,\r\n            rollback_sql text,\r\n            reason varchar(500) default '',\r\n            applicant varchar(64) default '',\r\n            status varchar(24) default 'active',\r\n            sql_hash varchar(80) default '',\r\n            child_count int default 0,\r\n            created_at varchar(32) default '',\r\n            updated_at varchar(32) default '',\r\n            aborted_at varchar(32) default ''\r\n        )",
		// 流程申请配置：名称 + 模块 + 有执行顺序的环境清单（按流程申请时直接用它铺链路）
		"create table if not exists scr_pipeline (\r\n            id varchar(32) not null primary key,\r\n            name varchar(120) default '',\r\n            module_code varchar(40) default '',\r\n            module_name varchar(80) default '',\r\n            env_ids text,\r\n            enabled int default 1,\r\n            remark varchar(300) default '',\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )",
		"create table if not exists scr_meta (k varchar(64) not null primary key, v varchar(500) default '')",
		// 执行进度（10 秒一次，覆盖写）：侧车重启/DBX 关掉后，详情页还能说清"上次断在哪个库第几条"
		"create table if not exists scr_exec_progress (\r\n            request_id varchar(32) not null primary key,\r\n            db_name varchar(120) default '',\r\n            db_index int default 0,\r\n            db_total int default 0,\r\n            seq int default 0,\r\n            stmt_total int default 0,\r\n            elapsed_sec int default 0,\r\n            host varchar(80) default '',\r\n            at varchar(32) default ''\r\n        )",
				"create table if not exists scr_audit (\r\n            id varchar(32) not null primary key,\r\n            at varchar(32) default '',\r\n            actor varchar(64) default '',\r\n            action varchar(40) default '',\r\n            target varchar(512) default '',\r\n            detail varchar(1000) default '',\r\n            host varchar(80) default ''\r\n        )",
		// ---- 缺陷管理（测试域，从 upstream-pt 的 qa_* 搬过来，表统一 bug_ 前缀）----,
		"create table if not exists bug_project (\r\n            id varchar(32) not null primary key,\r\n            name varchar(200) default '',\r\n            created_at varchar(32) default '',\r\n            updated_at varchar(32) default ''\r\n        )",
		"create table if not exists bug_scenario (\r\n            id varchar(32) not null primary key,\r\n            project_id varchar(32) default '',\r\n            name varchar(200) default '',\r\n            created_at varchar(32) default '',\r\n            updated_at varchar(32) default ''\r\n        )",
		"create table if not exists bug_import_batch (\r\n            id varchar(32) not null primary key,\r\n            batch_no varchar(40) default '',\r\n            file_name varchar(300) default '',\r\n            total int default 0,\r\n            inserted int default 0,\r\n            updated int default 0,\r\n            failed int default 0,\r\n            skipped int default 0,\r\n            status varchar(16) default 'done',\r\n            create_by varchar(64) default '',\r\n            created_at varchar(32) default '',\r\n            remark varchar(300) default '',\r\n            inserted_ids text\r\n        )",
		"create table if not exists bug_defect (\r\n            id varchar(32) not null primary key,\r\n            bug_no varchar(64) not null unique,\r\n            project_id varchar(32) default '',\r\n            scenario_id varchar(32) default '',\r\n            batch_id varchar(32) default '',\r\n            test_type varchar(64) default '',\r\n            found_system varchar(200) default '',\r\n            belong_system varchar(200) default '',\r\n            title varchar(500) default '',\r\n            description text,\r\n            submitter varchar(100) default '',\r\n            severity varchar(40) default '',\r\n            status varchar(64) default '',\r\n            handler varchar(64) default '',\r\n            bug_type varchar(128) default '',\r\n            close_note text,\r\n            solution text,\r\n            created_at_src varchar(32) default '',\r\n            src_id varchar(64) default '',\r\n            updated_at_src varchar(32) default '',\r\n            local_note text,\r\n            manual_verdict varchar(2) default '',\r\n            manual_verdict_note text,\r\n            pm_project_id varchar(32) default '',\r\n            pm_module_id varchar(32) default '',\r\n            test_phase varchar(64) default '',\r\n            imported_at varchar(32) default '',\r\n            updated_at varchar(32) default ''\r\n        )",
		"create table if not exists scr_table_change (\r\n            id varchar(32) not null primary key,\r\n            request_id varchar(32) default '',\r\n            req_no varchar(40) default '',\r\n            env_code varchar(40) default '',\r\n            db_name varchar(120) default '',\r\n            table_name varchar(120) default '',\r\n            op varchar(16) default '',\r\n            ddl text,\r\n            cols_before text,\r\n            cols_after text,\r\n            diff text,\r\n            exec_by varchar(64) default '',\r\n            exec_at varchar(32) default ''\r\n        )",
		"create table if not exists bug_config (\r\n            id varchar(32) not null primary key,\r\n            base_url varchar(300) default '',\r\n            token_enc varchar(2000) default '',\r\n            page_num int default 1,\r\n            page_size int default 10000,\r\n            bp_name varchar(200) default '',\r\n            detail_url varchar(400) default '',\r\n            auto_enabled int default 0,\r\n            auto_minutes int default 5,\r\n            last_run_at varchar(32) default '',\r\n            last_state varchar(16) default '',\r\n            last_result varchar(500) default '',\r\n            updated_at varchar(32) default '',\r\n            updated_by varchar(64) default ''\r\n        )",
		"create table if not exists bug_dim (\r\n            id varchar(32) not null primary key,\r\n            kind varchar(16) default '',\r\n            value varchar(120) default '',\r\n            cnt int default 0,\r\n            updated_at varchar(32) default ''\r\n        )",
		"create table if not exists bug_dict (\r\n            id varchar(32) not null primary key,\r\n            kind varchar(16) default '',\r\n            code varchar(40) default '',\r\n            label varchar(80) default '',\r\n            sort_no int default 100,\r\n            created_at varchar(32) default '',\r\n            created_by varchar(64) default ''\r\n        )"
	};

	/// <summary>
	/// 历史上由 Migrate() 的 alter table 补进来的列（不在 CREATE TABLE 里）。
	/// 自检必须把它们也算作"期望结构"，否则这类列被删掉时发现不了。
	/// </summary>
	/// <summary>
	/// 需要加宽的列：历史结构定得太短，长字符串会被 MySQL 严格模式拒收（1406 Data too long）。
	/// 自检发现实际列比这里窄，就排一条 modify column 进升级计划（加宽 varchar 是 INPLACE，不重建表）。
	/// </summary>
	public static readonly (string Table, string Column, int Width, string Def)[] WidenColumns = new (string, string, int, string)[1]
	{
		("scr_audit", "target", 512, "target varchar(512) default ''")
	};

	public static readonly string[] PatchColumns = new[]
	{
		"alter table scr_module add column default_flow_id varchar(32) null",
		"alter table scr_request add column flow_snapshot text null",
		"alter table scr_pipeline add column module_codes text",
		"alter table scr_pipeline add column sort_no int default 100",
		"alter table scr_request add column rollout_id varchar(32) default ''",
		"alter table scr_request add column rollout_seq int default 0",
		"alter table scr_request add column module_code varchar(40) default ''",
		"alter table scr_request add column db_names text",
		"alter table scr_request add column tables_json text",
		"alter table scr_request add column flow_id varchar(32) default ''",
		"alter table scr_request add column required_approvals int default 0",
		"alter table scr_exec_log add column db_name varchar(120) default ''",
		"alter table scr_exec_log add column connect_ms int default 0",
		"alter table scr_env add column flow_id varchar(32) default ''",
		"alter table scr_env add column conn_host varchar(120) default ''",
		"alter table scr_env add column conn_port int default 3306",
		"alter table scr_env add column conn_user varchar(80) default ''",
		"alter table scr_env add column conn_pwd_enc varchar(500) default ''",
		"alter table scr_env_db add column host varchar(120) default ''",
		"alter table scr_env_db add column port int default 0",
		"alter table scr_env_db add column user varchar(80) default ''",
		"alter table scr_env_db add column pwd_enc varchar(500) default ''",
		"alter table scr_env_db add column flow_id varchar(32) default ''",
		"alter table scr_flow add column executors text",
		"alter table scr_user add column must_change_pwd int default 0",
		"alter table scr_action add column sql_hash varchar(80) default ''",
		"alter table bug_defect add column src_id varchar(64) default ''",
		"alter table bug_defect add column updated_at_src varchar(32) default ''",
		"alter table bug_defect add column manual_verdict varchar(2) default ''",
		"alter table bug_defect add column manual_verdict_note text",
		"alter table bug_import_batch add column inserted_ids text",
		"alter table bug_config add column detail_url varchar(400) default ''",
		"alter table bug_config add column auto_enabled int default 0",
		"alter table bug_config add column auto_minutes int default 5",
		"alter table bug_config add column last_run_at varchar(32) default ''",
		"alter table bug_config add column last_state varchar(16) default ''",
		"alter table bug_config add column last_result varchar(500) default ''"
	};

	public static readonly (string Name, string Table, string Cols)[] IndexDefs = new[]
	{
		("scr_user_name_idx", "scr_user", "username"),
		("scr_env_code_idx", "scr_env", "code"),
		("scr_env_sort_idx", "scr_env", "sort_no, code"),
		("scr_env_db_env_idx", "scr_env_db", "env_id, enabled, module_code, shard, db_name"),
		("scr_env_db_lookup_idx", "scr_env_db", "env_id, db_name"),
		("scr_request_applicant_idx", "scr_request", "applicant, created_at"),
		("scr_request_status_idx", "scr_request", "status, created_at"),
		("scr_request_env_idx", "scr_request", "env_id, created_at"),
		("scr_request_created_idx", "scr_request", "created_at"),
		("scr_request_rollout_idx", "scr_request", "rollout_id, rollout_seq"),
		("scr_request_reqno_idx", "scr_request", "req_no"),
		("scr_action_req_idx", "scr_action", "request_id, at"),
		("scr_action_approve_idx", "scr_action", "request_id, action, actor"),
		("scr_exec_log_req_idx", "scr_exec_log", "request_id, db_name, seq_no"),
		("scr_audit_at_idx", "scr_audit", "at"),
		("scr_rollout_no_idx", "scr_rollout", "rollout_no"),
		("scr_rollout_applicant_idx", "scr_rollout", "applicant, created_at"),
		// 列表同时按"环境多选 + 状态多选"筛：单列索引只能命中其中一个
		("scr_request_envstatus_idx", "scr_request", "env_id, status, created_at"),
		// 流程配置列表：只列启用的、按时间倒序
		("scr_pipeline_enabled_idx", "scr_pipeline", "enabled, created_at"),
		// 缺陷列表/分析：列表按创建时间倒序 + 状态/等级/处理人多选筛；分析按 handler×status 聚合
		("bug_defect_created_idx", "bug_defect", "created_at_src"),
		("bug_defect_status_idx", "bug_defect", "status, created_at_src"),
		("bug_defect_sev_idx", "bug_defect", "severity, status"),
		("bug_defect_handler_idx", "bug_defect", "handler, status"),
		("bug_defect_batch_idx", "bug_defect", "batch_id"),
		("bug_defect_proj_idx", "bug_defect", "project_id, scenario_id"),
		("bug_scenario_lookup_idx", "bug_scenario", "project_id, name"),
		("bug_project_name_idx", "bug_project", "name"),
		("bug_batch_created_idx", "bug_import_batch", "created_at"),
		("scr_table_change_req_idx", "scr_table_change", "request_id, exec_at"),
		("scr_table_change_table_idx", "scr_table_change", "table_name, exec_at"),
		("bug_dict_kind_idx", "bug_dict", "kind, code"),
		("bug_dim_kind_idx", "bug_dim", "kind, value")
	};

	private static readonly string[] LegacyIndexes = new string[2] { "scr_env_db_module_idx", "scr_rollout_created_idx" };

	public DbxStore Dbx { get; }

	public StoreConfig Cfg { get; set; } = new StoreConfig();

	public string DataDir { get; }

	public string PluginDir { get; }

	public string ConfigPath { get; }

	public string DefaultSqlitePath { get; }

	public bool ConfigFileExists { get; private set; }

	public bool IsMySql => string.Equals(Cfg.Provider, "mysql", StringComparison.OrdinalIgnoreCase);

	public AuditStore(DbxStore dbx, string pluginId)
	{
		Dbx = dbx;
		DataDir = dbx.DataDir;
		PluginDir = Path.Combine(Dbx.DataDir, "plugin-data", pluginId);
		Directory.CreateDirectory(PluginDir);
		ConfigPath = Path.Combine(PluginDir, "config.json");
		DefaultSqlitePath = Path.Combine(PluginDir, "audit.db");
		Load();
	}

	public void Load()
	{
		try
		{
			if (File.Exists(ConfigPath))
			{
				ConfigFileExists = true;
				StoreConfig storeConfig = JsonSerializer.Deserialize<StoreConfig>(File.ReadAllText(ConfigPath), JsonOpts);
				if (storeConfig != null)
				{
					Cfg = storeConfig;
				}
			}
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[config] " + ex.Message);
		}
		if (string.IsNullOrWhiteSpace(Cfg.SqlitePath))
		{
			Cfg.SqlitePath = DefaultSqlitePath;
		}
	}

	public void Save()
	{
		File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Cfg, JsonOpts), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		ConfigFileExists = true;
	}

	public string Describe()
	{
		if (!IsMySql)
		{
			return "SQLite 本机文件：" + Cfg.SqlitePath;
		}
		if (Cfg.UseManualConnection)
		{
			return $"MySQL 审核库：{Cfg.Host}:{Cfg.Port} / {Cfg.Username} / {Cfg.Database}";
		}
		string text = (string.IsNullOrWhiteSpace(Cfg.ConnectionName) ? Cfg.ConnectionId : Cfg.ConnectionName);
		return "MySQL 审核库（经 DBX 保存的连接）：" + text + " / " + Cfg.Database;
	}

	public DbConnection Open(bool ensureDatabase = true)
	{
		if (!IsMySql)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(Cfg.SqlitePath));
			SqliteConnection sqliteConnection = new SqliteConnection("Data Source=" + Cfg.SqlitePath + ";Cache=Shared");
			sqliteConnection.Open();
			using SqliteCommand sqliteCommand = sqliteConnection.CreateCommand();
			sqliteCommand.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
			sqliteCommand.ExecuteNonQuery();
			return sqliteConnection;
		}
		string password;
		DbxStore.ConnectionInfo connectionInfo;
		if (Cfg.UseManualConnection)
		{
			password = Secrets.Unprotect(Cfg.PasswordEnc);
			connectionInfo = new DbxStore.ConnectionInfo
			{
				Name = Cfg.Username + "@" + Cfg.Host,
				Host = Cfg.Host,
				Port = ((Cfg.Port <= 0) ? 3306 : Cfg.Port),
				Username = Cfg.Username
			};
		}
		else
		{
			if (string.IsNullOrWhiteSpace(Cfg.ConnectionId))
			{
				throw new InvalidOperationException("尚未配置审核库：请在门户页填写 MySQL 地址/账号/口令（或在 DBX 里选一个连接）");
			}
			(connectionInfo, password) = Dbx.WithPassword(Cfg.ConnectionId);
		}
		try
		{
			return DbxStore.Open(connectionInfo, password, Cfg.Database);
		}
		catch (Exception ex) when (ensureDatabase && Cfg.AutoCreateDatabase && !string.IsNullOrWhiteSpace(Cfg.Database) && LooksLikeUnknownDatabase(ex) && !AutoCreateTried)
		{
			AutoCreateTried = true;
			try
			{
				using MySqlConnection mySqlConnection = DbxStore.Open(connectionInfo, password);
				using MySqlCommand mySqlCommand = mySqlConnection.CreateCommand();
				mySqlCommand.CommandText = "create database if not exists `" + Cfg.Database + "` default character set utf8mb4";
				mySqlCommand.ExecuteNonQuery();
			}
			catch (Exception ex2)
			{
				Console.Error.WriteLine("[store] create database skipped: " + ex2.Message.Split('\n')[0]);
			}
			try
			{
				return DbxStore.Open(connectionInfo, password, Cfg.Database);
			}
			catch (Exception ex3)
			{
				throw new InvalidOperationException($"无法连接审核库 `{Cfg.Database}`（{connectionInfo.Host}:{connectionInfo.Port}/{connectionInfo.Username}）：{ex3.Message}\n" + "请确认：① 地址/账号/口令正确；② 该审核库已存在且账号有建表权限；或改用有 CREATE DATABASE 权限的账号让插件自动建库。");
			}
		}
		catch (Exception ex4)
		{
			throw new InvalidOperationException($"无法连接审核库 `{Cfg.Database}`（{connectionInfo.Host}:{connectionInfo.Port}/{connectionInfo.Username}）：{ex4.Message}\n" + "请确认：① 地址/账号/口令正确；② 该审核库已存在且账号有建表权限；或改用有 CREATE DATABASE 权限的账号让插件自动建库。");
		}
	}

	private static bool LooksLikeUnknownDatabase(Exception ex)
	{
		for (Exception ex2 = ex; ex2 != null; ex2 = ex2.InnerException)
		{
			string text = ex2.Message ?? "";
			if (text.Contains("Unknown database", StringComparison.OrdinalIgnoreCase) || text.Contains("1049") || text.Contains("Unknown DataBase", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	/* ================= 结构自检与增量升级 ================= */

	/// <summary>结构版本号＝插件版本（记录"审核库结构升级到哪个版本"）。</summary>
	public static string PluginSchemaVersion = "0.0.0";
	/// <summary>插件版本（仅用于界面显示；库结构版本见 PluginSchemaVersion）。</summary>
	public static string PluginVersionText = "0.0.0";

	/// <summary>期望结构：从建表 DDL 解析出「表 → 列名 → 列定义」。</summary>
	public static Dictionary<string, Dictionary<string, string>> ExpectedSchema()
	{
		Dictionary<string, Dictionary<string, string>> dictionary = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
		string[] schema = Schema;
		foreach (string input in schema)
		{
			Match match = Regex.Match(input, "create\\s+table\\s+(?:if\\s+not\\s+exists\\s+)?`?(?<t>[A-Za-z0-9_]+)`?\\s*\\((?<body>.*)\\)\\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
			if (!match.Success)
			{
				continue;
			}
			string value = match.Groups["t"].Value;
			Dictionary<string, string> dictionary2 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			string[] array = match.Groups["body"].Value.Split(',');
			foreach (string text in array)
			{
				string text2 = text.Trim();
				if (text2.Length != 0)
				{
					Match match2 = Regex.Match(text2, "^`?(?<c>[A-Za-z0-9_]+)`?\\s+(?<type>[A-Za-z]+\\s*\\(\\s*\\d+\\s*\\)|[A-Za-z]+)");
					if (match2.Success)
					{
						string value2 = match2.Groups["c"].Value;
						if (!string.Equals(value2, "primary", StringComparison.OrdinalIgnoreCase))
						{
							dictionary2[value2] = text2;
						}
					}
				}
			}
			dictionary[value] = dictionary2;
		}
		string[] patchColumns = PatchColumns;
		foreach (string text3 in patchColumns)
		{
			Match match3 = Regex.Match(text3, "alter\\s+table\\s+`?(?<t>[A-Za-z0-9_]+)`?\\s+add\\s+(?:column\\s+)?(?<rest>.+)$", RegexOptions.IgnoreCase);
			if (!match3.Success)
			{
				continue;
			}
			string value3 = match3.Groups["t"].Value;
			string text4 = match3.Groups["rest"].Value.Trim();
			Match match4 = Regex.Match(text4, "^`?(?<c>[A-Za-z0-9_]+)`?");
			if (match4.Success && dictionary.TryGetValue(value3, out Dictionary<string, string>? value4))
			{
				string value5 = match4.Groups["c"].Value;
				if (!value4.ContainsKey(value5))
				{
					value4[value5] = text4;
				}
			}
		}
		return dictionary;
	}

	/// <summary>实际库结构：表 → 列 → 类型。</summary>
	public static Dictionary<string, Dictionary<string, string>> ActualSchema(DbConnection cn, bool isMySql, string? database)
	{
		Dictionary<string, Dictionary<string, string>> dictionary = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
		if (isMySql)
		{
			foreach (Dictionary<string, object> item in Query(cn, "select table_name, column_name, column_type from information_schema.columns where table_schema=@d", ("@d", database ?? "")))
			{
				string key = S(item, "table_name");
				string key2 = S(item, "column_name");
				string value = S(item, "column_type");
				if (!dictionary.TryGetValue(key, out Dictionary<string, string>? value2))
				{
					value2 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
					dictionary[key] = value2;
				}
				value2[key2] = value;
			}
		}
		else
		{
			foreach (Dictionary<string, object> item2 in Query(cn, "select name from sqlite_master where type='table'"))
			{
				string text = S(item2, "name");
				Dictionary<string, string> dictionary2 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				using DbCommand dbCommand = cn.CreateCommand();
				dbCommand.CommandText = "pragma table_info(" + text + ")";
				using DbDataReader dbDataReader = dbCommand.ExecuteReader();
				while (dbDataReader.Read())
				{
					dictionary2[dbDataReader.GetString(1)] = dbDataReader.GetString(2);
				}
				dictionary[text] = dictionary2;
			}
		}
		return dictionary;
	}

	/// <summary>
	/// 自检：期望结构 vs 实际审核库，给出「可自动升级的增量 DDL」与差异报告。
	/// 只做增量（建表 / 加列 / 建索引 / 重建索引），绝不删列删表。
	/// </summary>
	/// <summary>从 column_type（如 varchar(160)）取出字符长度；非 varchar 返回 0。</summary>
	static int VarcharWidth(string columnType)
	{
		var m = Regex.Match(columnType ?? "", "^\\s*varchar\\s*\\(\\s*(?<n>\\d+)\\s*\\)", RegexOptions.IgnoreCase);
		return m.Success && int.TryParse(m.Groups["n"].Value, out int n) ? n : 0;
	}

	public object CheckSchema(DbConnection cn, bool isMySql, string? database)
	{
		Dictionary<string, Dictionary<string, string>> dictionary = ExpectedSchema();
		Dictionary<string, Dictionary<string, string>> dictionary2 = ActualSchema(cn, isMySql, database);
		List<string> list = new List<string>();
		List<object> list2 = new List<object>();
		int missingTables = 0;
		int missingColumns = 0;
		int typeWarnings = 0;
		int widenCount = 0;
		foreach (KeyValuePair<string, Dictionary<string, string>> item in dictionary)
		{
			string key = item.Key;
			Dictionary<string, string> value = item.Value;
			bool flag = dictionary2.TryGetValue(key, out Dictionary<string, string>? value2);
			if (!flag)
			{
				missingTables++;
				string text = Schema.FirstOrDefault((string x) => x.Contains(" " + key + " (", StringComparison.OrdinalIgnoreCase));
				if (text != null)
				{
					list.Add(text);
				}
				list2.Add(new
				{
					name = key,
					exists = false,
					missingColumns = new List<object>(),
					extraColumns = new List<string>(),
					typeDiff = new List<object>()
				});
				continue;
			}
			List<object> list3 = new List<object>();
			List<string> list4 = new List<string>();
			List<object> list5 = new List<object>();
			List<object> list3Widen = new List<object>();
			foreach (KeyValuePair<string, string> item2 in value)
			{
				string key2 = item2.Key;
				string value3 = item2.Value;
				if (!value2.ContainsKey(key2))
				{
					missingColumns++;
					list3.Add(new { name = key2, ddl = value3 });
					list.Add("alter table " + key + " add column " + value3);
					continue;
				}
				string text2 = value2[key2] ?? "";
				// 先看是不是"需要加宽"的列：比期望窄就排 modify column（数据不丢），不再当作普通类型差异提示
				var wide = Array.Find(WidenColumns, (w) => w.Table.Equals(key, StringComparison.OrdinalIgnoreCase)
					&& w.Column.Equals(key2, StringComparison.OrdinalIgnoreCase));
				if (isMySql && wide.Width > 0)      // SQLite 试算库不支持 alter ... modify column，只在 MySQL 审核库上做
				{
					int actualWidth = VarcharWidth(text2);
					if (actualWidth > 0 && actualWidth < wide.Width)
					{
						widenCount++;
						list3Widen.Add(new { name = key2, actual = text2, wanted = "varchar(" + wide.Width + ")" });
						list.Add("alter table " + key + " modify column " + wide.Def);
						continue;
					}
				}
				string value4 = Regex.Match(value3, "^\\S+\\s+(?<t>[A-Za-z]+(\\s*\\(\\s*\\d+\\s*\\))?)").Groups["t"].Value.Trim();
				if (!TypeCompatible(value4, text2))
				{
					typeWarnings++;
					list5.Add(new { name = key2, expected = value4, actual = text2 });
				}
			}
			foreach (string key3 in value2.Keys)
			{
				if (!value.ContainsKey(key3))
				{
					list4.Add(key3);
				}
			}
			list2.Add(new
			{
				name = key,
				exists = true,
				missingColumns = list3,
				widenColumns = list3Widen,
				extraColumns = list4,
				typeDiff = list5
			});
		}
		List<string> list6 = new List<string>();
		List<object> list7 = new List<object>();
		(string, string, string)[] indexDefs = IndexDefs;
		for (int i = 0; i < indexDefs.Length; i++)
		{
			var (text3, text4, text5) = indexDefs[i];
			if (!dictionary2.ContainsKey(text4))
			{
				continue;
			}
			List<string> list8 = IndexColumnsOn(cn, text3, text4, database, isMySql);
			List<string> list9 = text5.Split(',').Select((string x) => x.Trim()).ToList();
			if (list8.Count == 0)
			{
				list6.Add("create index " + text3 + " on " + text4 + " (" + text5 + ")");
				list7.Add(new
				{
					name = text3,
					table = text4,
					expected = text5,
					actual = ""
				});
			}
			else if (!list8.SequenceEqual(list9, StringComparer.OrdinalIgnoreCase))
			{
				list6.Add("drop index " + text3 + " on " + text4);
				list6.Add("create index " + text3 + " on " + text4 + " (" + text5 + ")");
				list7.Add(new
				{
					name = text3,
					table = text4,
					expected = text5,
					actual = string.Join(",", list8)
				});
			}
		}
		string stored = MetaGet(cn, "schema_version");
		bool versionSame = string.Equals(stored, PluginSchemaVersion, StringComparison.OrdinalIgnoreCase);
		return new
		{
			pluginVersion = PluginVersionText,
			schemaVersion = PluginSchemaVersion,
			dbSchemaVersion = stored,
			versionSame = versionSame,
			needsUpgrade = (list.Count > 0 || list6.Count > 0 || !versionSame),
			missingTables = missingTables,
			missingColumns = missingColumns,
			widenColumns = widenCount,
			typeWarnings = typeWarnings,
			indexIssues = list7.Count,
			tables = list2,
			indexIssuesDetail = list7,
			plan = list.Concat(list6).ToList(),
			note = "只会执行「建表 / 加列 / 加宽列 / 建索引 / 重建索引」这类增量操作，不会删列删表，数据不会丢；列类型不一致只提示、不自动改（改类型有锁表与数据风险，请人工评估）。"
		};
	}

	/// <summary>类型是否兼容（同族即可；长度要求实际不小于期望；整数族互认）。</summary>
	private static bool TypeCompatible(string expected, string actual)
	{
		string text = Norm(expected);
		string text2 = Norm(actual);
		if (text == text2)
		{
			int num = Len(expected);
			int num2 = Len(actual);
			return num == 0 || num2 == 0 || num2 >= num;
		}
		HashSet<string> hashSet = new HashSet<string> { "int", "integer", "bigint", "smallint", "tinyint", "mediumint" };
		if (hashSet.Contains(text) && hashSet.Contains(text2))
		{
			return true;
		}
		HashSet<string> hashSet2 = new HashSet<string> { "text", "longtext", "mediumtext", "tinytext", "varchar", "char", "nvarchar" };
		if (hashSet2.Contains(text) && hashSet2.Contains(text2))
		{
			return true;
		}
		return false;
		static string Norm(string t)
		{
			string text3 = t.ToLowerInvariant().Trim();
			Match match = Regex.Match(text3, "([a-z]+)\\s*\\(?\\s*(\\d+)?");
			return match.Success ? match.Groups[1].Value : text3;
		}
		static int Len(string t)
		{
			Match match = Regex.Match(t, "\\((\\d+)");
			return match.Success ? int.Parse(match.Groups[1].Value) : 0;
		}
	}

	/// <summary>执行增量升级：按顺序跑计划里的 DDL，返回逐条结果。</summary>
	public List<object> UpgradeSchema(DbConnection cn, IEnumerable<string> plan)
	{
		List<object> list = new List<object>();
		foreach (string text in plan)
		{
			try
			{
				Exec(cn, text);
				list.Add(new { ddl = text, ok = true, error = "" });
				Console.Error.WriteLine("[schema] applied: " + text);
			}
			catch (Exception ex)
			{
				list.Add(new
				{
					ddl = text,
					ok = false,
					error = ex.Message.Split('\n')[0]
				});
				Console.Error.WriteLine("[schema] failed: " + text + " -> " + ex.Message.Split('\n')[0]);
			}
		}
		return list;
	}

	public static string MetaGet(DbConnection cn, string key)
	{
		try
		{
			List<Dictionary<string, object>> list = Query(cn, "select v from scr_meta where k=@k", ("@k", key));
			return list.Count == 0 ? "" : S(list[0], "v");
		}
		catch
		{
			return "";
		}
	}

	public static void MetaSet(DbConnection cn, string key, string value)
	{
		try
		{
			if (Query(cn, "select k from scr_meta where k=@k", ("@k", key)).Count == 0)
			{
				Exec(cn, "insert into scr_meta (k, v) values (@k, @v)", ("@k", key), ("@v", value ?? ""));
			}
			else
			{
				Exec(cn, "update scr_meta set v=@v where k=@k", ("@v", value ?? ""), ("@k", key));
			}
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[meta] 写入失败: " + ex.Message.Split('\n')[0]);
		}
	}

	public static DbConnection OpenArbitrary(StoreConfig cfg, string? password)
	{
		if (string.Equals(cfg.Provider, "sqlite", StringComparison.OrdinalIgnoreCase))
		{
			string text = (string.IsNullOrWhiteSpace(cfg.SqlitePath) ? "audit.db" : cfg.SqlitePath);
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(text)));
			SqliteConnection sqliteConnection = new SqliteConnection("Data Source=" + text + ";Cache=Shared");
			sqliteConnection.Open();
			using SqliteCommand sqliteCommand = sqliteConnection.CreateCommand();
			sqliteCommand.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
			sqliteCommand.ExecuteNonQuery();
			return sqliteConnection;
		}
		DbxStore.ConnectionInfo ci = new DbxStore.ConnectionInfo
		{
			Name = cfg.Username + "@" + cfg.Host,
			Host = cfg.Host,
			Port = ((cfg.Port <= 0) ? 3306 : cfg.Port),
			Username = cfg.Username
		};
		try
		{
			return DbxStore.Open(ci, password ?? "", cfg.Database);
		}
		catch (Exception ex)
		{
			string text2 = ex.Message ?? "";
			if (text2.Contains("Unknown database", StringComparison.OrdinalIgnoreCase) || text2.Contains("1049"))
			{
				using (MySqlConnection mySqlConnection = DbxStore.Open(ci, password ?? ""))
				{
					using MySqlCommand mySqlCommand = mySqlConnection.CreateCommand();
					mySqlCommand.CommandText = "create database if not exists `" + cfg.Database + "` default character set utf8mb4";
					mySqlCommand.ExecuteNonQuery();
				}
				return DbxStore.Open(ci, password ?? "", cfg.Database);
			}
			throw;
		}
	}

	public static void ApplySchema(DbConnection cn)
	{
		string[] schema = Schema;
		foreach (string commandText in schema)
		{
			using DbCommand dbCommand = cn.CreateCommand();
			dbCommand.CommandText = commandText;
			dbCommand.ExecuteNonQuery();
		}
	}

	public static List<string> ColumnsOf(DbConnection cn, string table, bool isMySql, string? database)
	{
		List<string> list = new List<string>();
		if (isMySql)
		{
			foreach (Dictionary<string, object> item in Query(cn, "select column_name from information_schema.columns where table_schema=@d and table_name=@t", ("@d", database ?? ""), ("@t", table)))
			{
				list.Add(S(item, "column_name"));
			}
		}
		else
		{
			using DbCommand dbCommand = cn.CreateCommand();
			dbCommand.CommandText = "pragma table_info(" + table + ")";
			using DbDataReader dbDataReader = dbCommand.ExecuteReader();
			while (dbDataReader.Read())
			{
				list.Add(dbDataReader.GetString(1));
			}
		}
		return list;
	}

	public static void EnsureIndexesOn(DbConnection cn, string? database, bool isMySql)
	{
		try
		{
			HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (isMySql)
			{
				foreach (Dictionary<string, object> item in Query(cn, "select table_name from information_schema.tables where table_schema=@d", ("@d", database ?? "")))
				{
					hashSet.Add(S(item, "table_name"));
				}
			}
			else
			{
				foreach (Dictionary<string, object> item2 in Query(cn, "select name from sqlite_master where type='table'"))
				{
					hashSet.Add(S(item2, "name"));
				}
			}
			if (hashSet.Count == 0)
			{
				return;
			}
			string[] legacyIndexes = LegacyIndexes;
			foreach (string index in legacyIndexes)
			{
				DropIndexOn(cn, index, null, database, isMySql);
			}
			(string, string, string)[] indexDefs = IndexDefs;
			for (int i = 0; i < indexDefs.Length; i++)
			{
				var (text, text2, text3) = indexDefs[i];
				if (!hashSet.Contains(text2))
				{
					continue;
				}
				List<string> second = (from x in text3.Split(',')
					select x.Trim()).ToList();
				List<string> list = IndexColumnsOn(cn, text, text2, database, isMySql);
				if (list.Count > 0)
				{
					if (list.SequenceEqual<string>(second, StringComparer.OrdinalIgnoreCase))
					{
						continue;
					}
					DropIndexOn(cn, text, text2, database, isMySql);
				}
				try
				{
					Exec(cn, $"create index {text} on {text2} ({text3})");
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine("[index] " + text + " 跳过: " + ex.Message.Split('\n')[0]);
				}
			}
		}
		catch (Exception ex2)
		{
			Console.Error.WriteLine("[index] 建索引失败: " + ex2.Message.Split('\n')[0]);
		}
	}

	private static List<string> IndexColumnsOn(DbConnection cn, string index, string table, string? database, bool isMySql)
	{
		List<string> list = new List<string>();
		try
		{
			if (isMySql)
			{
				foreach (Dictionary<string, object> item in Query(cn, "select column_name from information_schema.statistics where table_schema=@d and table_name=@t and index_name=@n order by seq_in_index", ("@d", database ?? ""), ("@t", table), ("@n", index)))
				{
					list.Add(S(item, "column_name"));
				}
			}
			else
			{
				using DbCommand dbCommand = cn.CreateCommand();
				dbCommand.CommandText = "pragma index_info(" + index + ")";
				using DbDataReader dbDataReader = dbCommand.ExecuteReader();
				while (dbDataReader.Read())
				{
					list.Add(dbDataReader.GetString(2));
				}
			}
		}
		catch
		{
		}
		return list;
	}

	private static void DropIndexOn(DbConnection cn, string index, string? table, string? database, bool isMySql)
	{
		try
		{
			if (isMySql)
			{
				string text = table;
				if (string.IsNullOrEmpty(text))
				{
					text = (from x in Query(cn, "select table_name from information_schema.statistics where table_schema=@d and index_name=@n limit 1", ("@d", database ?? ""), ("@n", index))
						select S(x, "table_name")).FirstOrDefault();
				}
				if (string.IsNullOrEmpty(text))
				{
					return;
				}
				Exec(cn, "drop index " + index + " on " + text);
			}
			else
			{
				Exec(cn, "drop index if exists " + index);
			}
			Console.Error.WriteLine("[index] dropped: " + index);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[index] drop " + index + " 跳过: " + ex.Message.Split('\n')[0]);
		}
	}

	public void EnsureIndexes()
	{
		try
		{
			using DbConnection cn = Open();
			EnsureIndexesOn(cn, Cfg.Database, IsMySql);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[index] 建索引失败: " + ex.Message.Split('\n')[0]);
		}
	}

	private List<string> IndexColumns(DbConnection cn, string index, string table)
	{
		List<string> list = new List<string>();
		try
		{
			if (IsMySql)
			{
				foreach (Dictionary<string, object> item in Query(cn, "select column_name from information_schema.statistics where table_schema=@d and table_name=@t and index_name=@n order by seq_in_index", ("@d", Cfg.Database), ("@t", table), ("@n", index)))
				{
					list.Add(S(item, "column_name"));
				}
			}
			else
			{
				using DbCommand dbCommand = cn.CreateCommand();
				dbCommand.CommandText = "pragma index_info(" + index.Replace("\"", "") + ")";
				using DbDataReader dbDataReader = dbCommand.ExecuteReader();
				while (dbDataReader.Read())
				{
					list.Add(dbDataReader.GetString(2));
				}
			}
		}
		catch
		{
		}
		return list;
	}

	private void DropIndex(DbConnection cn, string index, string? table)
	{
		try
		{
			if (IsMySql)
			{
				string text = table;
				if (string.IsNullOrEmpty(text))
				{
					text = (from x in Query(cn, "select table_name from information_schema.statistics where table_schema=@d and index_name=@n limit 1", ("@d", Cfg.Database), ("@n", index))
						select S(x, "table_name")).FirstOrDefault();
				}
				if (string.IsNullOrEmpty(text))
				{
					return;
				}
				Exec(cn, "drop index " + index + " on " + text);
			}
			else
			{
				Exec(cn, "drop index if exists " + index);
			}
			Console.Error.WriteLine("[index] dropped: " + index);
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[index] drop " + index + " 跳过: " + ex.Message.Split('\n')[0]);
		}
	}

	public void Migrate()
	{
		try
		{
			List<string> list = ColumnNames("scr_request");
			if (list.Count == 0)
			{
				return;
			}
			if (!list.Contains("rollout_id"))
			{
				using DbConnection cn = Open();
				Exec(cn, "alter table scr_request add column rollout_id varchar(32) default ''");
				Exec(cn, "alter table scr_request add column rollout_seq int default 0");
				Console.Error.WriteLine("[store] migrated: scr_request + rollout_id/rollout_seq");
			}
			if (!list.Contains("module_code"))
			{
				using DbConnection cn2 = Open();
				Exec(cn2, "alter table scr_request add column module_code varchar(40) default ''");
				Exec(cn2, "alter table scr_request add column db_names text");
				Exec(cn2, "alter table scr_request add column tables_json text");
				Console.Error.WriteLine("[store] migrated: scr_request + module_code/db_names/tables_json");
			}
			List<string> list2 = ColumnNames("scr_exec_log");
			if (list2.Count > 0 && !list2.Contains("db_name"))
			{
				using DbConnection cn3 = Open();
				Exec(cn3, "alter table scr_exec_log add column db_name varchar(120) default ''");
				Console.Error.WriteLine("[store] migrated: scr_exec_log + db_name");
			}
			if (list2.Count > 0 && !list2.Contains("connect_ms"))
			{
				using DbConnection cn3b = Open();
				Exec(cn3b, "alter table scr_exec_log add column connect_ms int default 0");
				Console.Error.WriteLine("[store] migrated: scr_exec_log + connect_ms");
			}
			List<string> list3 = ColumnNames("scr_env");
			List<string> list4 = ColumnNames("scr_user");
			if (list4.Count > 0 && !list4.Contains("must_change_pwd"))
			{
				using DbConnection cn4 = Open();
				Exec(cn4, "alter table scr_user add column must_change_pwd int default 0");
				Console.Error.WriteLine("[store] migrated: scr_user + must_change_pwd");
			}
			if (list3.Count > 0 && !list3.Contains("flow_id"))
			{
				using DbConnection cn5 = Open();
				Exec(cn5, "alter table scr_env add column flow_id varchar(32) default ''");
				Console.Error.WriteLine("[store] migrated: scr_env + flow_id");
			}
			if (list3.Count > 0 && !list3.Contains("conn_host"))
			{
				using DbConnection cn6 = Open();
				Exec(cn6, "alter table scr_env add column conn_host varchar(120) default ''");
				Exec(cn6, "alter table scr_env add column conn_port int default 3306");
				Exec(cn6, "alter table scr_env add column conn_user varchar(80) default ''");
				Exec(cn6, "alter table scr_env add column conn_pwd_enc varchar(500) default ''");
				Console.Error.WriteLine("[store] migrated: scr_env + conn_host/conn_port/conn_user/conn_pwd_enc");
			}
			if (list3.Count > 0 && !list3.Contains("conn_pwd_enc"))
			{
				using DbConnection cn7 = Open();
				Exec(cn7, "alter table scr_env add column conn_pwd_enc varchar(500) default ''");
				Console.Error.WriteLine("[store] migrated: scr_env + conn_pwd_enc");
			}
			List<string> list5 = ColumnNames("scr_env_db");
			if (list5.Count > 0 && !list5.Contains("host"))
			{
				using DbConnection cn8 = Open();
				Exec(cn8, "alter table scr_env_db add column host varchar(120) default ''");
				Exec(cn8, "alter table scr_env_db add column port int default 0");
				Exec(cn8, "alter table scr_env_db add column user varchar(80) default ''");
				Exec(cn8, "alter table scr_env_db add column pwd_enc varchar(500) default ''");
				Console.Error.WriteLine("[store] migrated: scr_env_db + host/port/user/pwd_enc");
			}
			if (list5.Count > 0 && !list5.Contains("pwd_enc"))
			{
				using DbConnection cn9 = Open();
				Exec(cn9, "alter table scr_env_db add column pwd_enc varchar(500) default ''");
				Console.Error.WriteLine("[store] migrated: scr_env_db + pwd_enc");
			}
			List<string> list6 = ColumnNames("scr_env_db");
			if (list6.Count > 0 && !list6.Contains("flow_id"))
			{
				using DbConnection cn10 = Open();
				Exec(cn10, "alter table scr_env_db add column flow_id varchar(32) default ''");
				Console.Error.WriteLine("[store] migrated: scr_env_db + flow_id");
			}
			List<string> list7 = ColumnNames("scr_action");
			if (list7.Count > 0 && !list7.Contains("sql_hash"))
			{
				using DbConnection cn11 = Open();
				Exec(cn11, "alter table scr_action add column sql_hash varchar(80) default ''");
				Console.Error.WriteLine("[store] migrated: scr_action + sql_hash");
			}
			List<string> list8 = ColumnNames("scr_request");
			if (list8.Count > 0 && !list8.Contains("flow_id"))
			{
				using DbConnection cn12 = Open();
				Exec(cn12, "alter table scr_request add column flow_id varchar(32) default ''");
				Console.Error.WriteLine("[store] migrated: scr_request + flow_id");
			}
			if (list8.Count > 0 && !list8.Contains("required_approvals"))
			{
				using DbConnection cn13 = Open();
				Exec(cn13, "alter table scr_request add column required_approvals int default 0");
				Console.Error.WriteLine("[store] migrated: scr_request + required_approvals");
			}
			foreach (var patch in new[] { ("scr_module", "default_flow_id", "varchar(32) null"), ("scr_request", "flow_snapshot", "text null"),
                ("bug_defect", "manual_verdict", "varchar(2) default ''"), ("bug_defect", "manual_verdict_note", "text") })
			{
				var cols = ColumnNames(patch.Item1);
				if (cols.Count > 0 && !cols.Contains(patch.Item2))
				{
					using var migration = Open();
					Exec(migration, $"alter table {patch.Item1} add column {patch.Item2} {patch.Item3}");
				}
			}
			EnsureIndexes();
			try
			{
				using DbConnection cn14 = Open();
				WidenNarrowColumns();          // 已知过窄的列自动加宽（老库升级免手点）
				MetaSet(cn14, "schema_version", PluginSchemaVersion);
			}
			catch
			{
			}
			Console.Error.WriteLine("[store] migrate done (schema_version=" + PluginSchemaVersion + ")");
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[store] migrate skipped: " + ex.Message.Split('\n')[0]);
		}
	}

	private List<string> ColumnNames(string table)
	{
		List<string> list = new List<string>();
		using DbConnection dbConnection = Open();
		if (IsMySql)
		{
			foreach (Dictionary<string, object> item in Query(dbConnection, "select column_name from information_schema.columns where table_schema=@d and table_name=@t", ("@d", Cfg.Database), ("@t", table)))
			{
				list.Add(S(item, "column_name"));
			}
		}
		else
		{
			using DbCommand dbCommand = dbConnection.CreateCommand();
			dbCommand.CommandText = "pragma table_info(" + table.Replace("\"", "") + ")";
			using DbDataReader dbDataReader = dbCommand.ExecuteReader();
			while (dbDataReader.Read())
			{
				list.Add(dbDataReader.GetString(1));
			}
		}
		return list;
	}

	public List<string> MissingTables()
	{
		// 从 Schema 的 create table 语句里推导"期望表"，别再手写清单 ——
		// 之前写死 8 张，scr_level/scr_module/scr_flow/scr_pipeline/scr_meta 永远查不到。
		List<string> source = Schema
			.Select(x => System.Text.RegularExpressions.Regex.Match(x, @"create\s+table\s+if\s+not\s+exists\s+(\w+)",
				System.Text.RegularExpressions.RegexOptions.IgnoreCase))
			.Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		HashSet<string> have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		using DbConnection cn = Open();
		if (IsMySql)
		{
			foreach (Dictionary<string, object> item in Query(cn, "select table_name from information_schema.tables where table_schema=@d", ("@d", Cfg.Database)))
			{
				have.Add(S(item, "table_name"));
			}
		}
		else
		{
			foreach (Dictionary<string, object> item2 in Query(cn, "select name from sqlite_master where type='table'"))
			{
				have.Add(S(item2, "name"));
			}
		}
		return source.Where((string w) => !have.Contains(w)).ToList();
	}

	/// <summary>
	/// 自动加宽「历史定得太窄」的列（见 WidenColumns）。多库申请的审计目标串会很长，
	/// 老库 target 还是 varchar(160) 时会导致 1406 Data too long 把整次检核打挂 —— 启动时就修掉。
	/// 只加宽、不缩窄、不动数据；SQLite 不支持 alter ... modify column，跳过。
	/// </summary>
	void WidenNarrowColumns()
	{
		if (!IsMySql || WidenColumns.Length == 0) return;
		try
		{
			using DbConnection cn = Open();
			Dictionary<string, Dictionary<string, string>> actual = ActualSchema(cn, true, Cfg.Database);
			foreach (var w in WidenColumns)
			{
				if (!actual.TryGetValue(w.Table, out Dictionary<string, string>? cols)) continue;
				if (!cols.TryGetValue(w.Column, out string? type)) continue;
				int now = VarcharWidth(type ?? "");
				if (now <= 0 || now >= w.Width) continue;
				try
				{
					Exec(cn, "alter table " + w.Table + " modify column " + w.Def);
					Console.Error.WriteLine($"[store] widened: {w.Table}.{w.Column} {type} -> varchar({w.Width})");
				}
				catch (Exception ex)
				{
					// 加宽失败不影响使用（审计写入本身还有裁剪+降级兜底）
					Console.Error.WriteLine("[store] widen failed for " + w.Table + "." + w.Column + ": " + ex.Message.Split('\n')[0]);
				}
			}
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine("[store] widen check failed: " + ex.Message.Split('\n')[0]);
		}
	}

	public void EnsureSchema()
	{
		using (DbConnection dbConnection = Open())
		{
			string[] schema = Schema;
			foreach (string commandText in schema)
			{
				using DbCommand dbCommand = dbConnection.CreateCommand();
				dbCommand.CommandText = commandText;
				dbCommand.ExecuteNonQuery();
			}
			EnsureIndexes();
		}
		Migrate();
	}

	public static void Exec(DbConnection cn, string sql, params (string Name, object? Value)[] ps)
	{
		ExecCount(cn, sql, ps);
	}

	/// <summary>同 Exec，但返回受影响行数（批量导入用它区分新增/更新）。</summary>
	public static int ExecCount(DbConnection cn, string sql, params (string Name, object? Value)[] ps)
	{
		using DbCommand dbCommand = cn.CreateCommand();
		dbCommand.CommandText = sql;
		for (int i = 0; i < ps.Length; i++)
		{
			(string Name, object? Value) tuple = ps[i];
			string item = tuple.Name;
			object item2 = tuple.Value;
			DbParameter dbParameter = dbCommand.CreateParameter();
			dbParameter.ParameterName = item;
			dbParameter.Value = item2 ?? DBNull.Value;
			dbCommand.Parameters.Add(dbParameter);
		}
		return dbCommand.ExecuteNonQuery();
	}

	public static List<Dictionary<string, object?>> Query(DbConnection cn, string sql, params (string Name, object? Value)[] ps)
	{
		List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
		using DbCommand dbCommand = cn.CreateCommand();
		dbCommand.CommandText = sql;
		for (int i = 0; i < ps.Length; i++)
		{
			(string Name, object? Value) tuple = ps[i];
			string item = tuple.Name;
			object item2 = tuple.Value;
			DbParameter dbParameter = dbCommand.CreateParameter();
			dbParameter.ParameterName = item;
			dbParameter.Value = item2 ?? DBNull.Value;
			dbCommand.Parameters.Add(dbParameter);
		}
		using DbDataReader dbDataReader = dbCommand.ExecuteReader();
		while (dbDataReader.Read())
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
			for (int j = 0; j < dbDataReader.FieldCount; j++)
			{
				dictionary[dbDataReader.GetName(j)] = (dbDataReader.IsDBNull(j) ? null : dbDataReader.GetValue(j));
			}
			list.Add(dictionary);
		}
		return list;
	}

	public static object? Scalar(DbConnection cn, string sql, params (string Name, object? Value)[] ps)
	{
		using DbCommand dbCommand = cn.CreateCommand();
		dbCommand.CommandText = sql;
		for (int i = 0; i < ps.Length; i++)
		{
			(string Name, object? Value) tuple = ps[i];
			string item = tuple.Name;
			object item2 = tuple.Value;
			DbParameter dbParameter = dbCommand.CreateParameter();
			dbParameter.ParameterName = item;
			dbParameter.Value = item2 ?? DBNull.Value;
			dbCommand.Parameters.Add(dbParameter);
		}
		object obj = dbCommand.ExecuteScalar();
		return (obj == DBNull.Value) ? null : obj;
	}

	public static string S(Dictionary<string, object?> row, string key)
	{
		if (!row.TryGetValue(key, out object value) || value == null)
		{
			return "";
		}
		return Convert.ToString(value) ?? "";
	}

	public static int I(Dictionary<string, object?> row, string key)
	{
		if (!row.TryGetValue(key, out object value) || value == null)
		{
			return 0;
		}
		if (!int.TryParse(Convert.ToString(value), out var result))
		{
			return 0;
		}
		return result;
	}

	public static long L(Dictionary<string, object?> row, string key)
	{
		if (!row.TryGetValue(key, out object value) || value == null)
		{
			return 0L;
		}
		if (!long.TryParse(Convert.ToString(value), out var result))
		{
			return 0L;
		}
		return result;
	}

	public static string Limit(int limit, int offset = 0)
	{
		int n = Math.Clamp(limit, 1, 5000);
		// MySQL / SQLite 都支持 limit n offset m（分页不能让前端拉全表：数据一多就慢）
		return offset > 0 ? " limit " + n + " offset " + Math.Max(0, offset) : " limit " + n;
	}

	public static string NewId(string prefix)
	{
		return prefix + Guid.NewGuid().ToString("N").Substring(0, 12);
	}
}
