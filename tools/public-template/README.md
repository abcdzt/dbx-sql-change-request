# DBX Database Change (数据库变更)

A [DBX](https://github.com/t8y2/dbx) plugin for managing database changes end to end:
**raise a change request → approve it by role → execute it against the selected environments and databases**, with every step written to a separate audit schema so it can be reviewed later.

## Why

Teams that change production-like databases need more than a SQL editor: they need to know *who* asked for *which* script, *who* approved it, *where* it actually ran, and *what happened* on each shard. This plugin keeps that whole loop inside DBX instead of a spreadsheet plus chat messages.

## Features

- **Change request** — pick environment → module/databases → paste the script; the script is hashed on submit, so any later edit invalidates the approval.
- **Role-based approval** — approvers and executors are configured per environment/module; rules are frozen into a snapshot when the request is created, so later config changes never rewrite in-flight approvals.
- **Execution** — runs in a background worker with live progress (current database, statement index, elapsed time); supports parallel shards, `stopOnError`, and a watchdog that kills never-ending statements.
- **Cross-module single request** — one request can span several modules; it is split into a parent order plus one child order per module, each approved and executed independently, with the parent only aggregating progress.
- **Batch approval / batch execution** — analyse several requests together, then approve or execute them strictly in submission order (one at a time, stop on the first failure).
- **Audit trail** — requests, approvals, executions, per-statement results and DDL structure changes are stored in the audit schema and can be searched/exported.
- **Long-DDL safety** — DDL is never dry-run for real (MySQL commits implicitly); the plugin uses `PREPARE` for syntax validation, detects "drop/truncate then re-add" scripts, and marks unverifiable statements instead of failing them.
- **Forced update** — the sidecar refuses to serve requests when the installed version is below the `minVersion` published in `latest.json`.

## Requirements

| Item | Notes |
|---|---|
| DBX | 0.6+ with plugin host API 1.x |
| OS | Windows x64 (the sidecar is a self-contained .NET build) |
| Audit store | MySQL (shared, recommended) or SQLite (single machine) |
| Build | .NET SDK 10, Python 3.9+, bash (Windows: Git Bash) |

## Build

```bash
bash tools/build.sh            # sidecar + .dbxp into dist/
bash tools/build.sh single     # optional: single-file self-extracting sidecar
```

The package is written to `dist/<plugin-id>-<version>-windows-x64.dbxp`.

Install it in DBX: **Plugin Center → Settings → allow unsigned development packages → install local `.dbxp`**.

## Configuration

1. Open the plugin, configure the **audit store** (MySQL connection string or a local SQLite file). The schema is created automatically.
2. **Environments**: define each environment, its MySQL endpoint (or a DBX connection name), and its databases per module.
3. **Modules**: module code + display name; a module groups the shards of one business domain.
4. **Approval flows**: approver list, rule (`any` / `all`), executor list. Bind a flow to an environment, to a module, or leave it as the environment default.
5. **Users**: roles are `requester`, `approver`, `executor`, `admin`.

## Data & security notes

- The plugin declares **no host permissions** (`permissions: []`): the UI only talks to its own sidecar over JSON-RPC.
- Database credentials are stored either in the audit store (encrypted with the machine key) or resolved from DBX connections; passwords are never written to logs.
- Executed scripts are recorded with their SHA-256; a changed script cannot be executed against an approval made for the old hash.
- The sidecar runs with the current user's privileges. Review the code before pointing it at production databases.

## Repository layout

```text
backend-src/     C# sidecar (JSON-RPC over stdio)
ui/              sandboxed workbench UI (plain JS/CSS, no build step)
assets/          plugin icon
tools/           build / package / release helpers
docs/            design notes (Chinese)
```

## License

Apache License 2.0 — see [LICENSE](LICENSE).

---

## 中文简介

DBX 插件「数据库变更」：变更申请 → 按角色审批 → 在指定环境/库执行，全过程落在独立审核库里可回溯。支持跨模块拆单（主单 + 每模块子单，各自审批各自执行）、批量审批/批量执行（按提交时间串行）、长 DDL 看门狗与强制更新。构建：`bash tools/build.sh`，产物在 `dist/`。