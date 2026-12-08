# Publishing to the DBX Marketplace

Official flow (see `t8y2/dbx-store` → `CONTRIBUTING.md`): **one pull request** against
`t8y2/dbx-store:main` carrying `publishers/<publisher>.json` (first time only) and
`candidates/<plugin-id>.json`. DBX maintainers review, comment `/sign`, the protected
signing workflow signs the pinned bytes and finalizes `plugins/<id>.json` + `catalog/index.json`
inside the same PR. Merge happens only after that.

## 1. Publish this repository

```bash
git init && git add -A && git commit -m "DBX database change plugin 1.6.2"
git branch -M main
git remote add origin https://github.com/<you>/dbx-sql-change-request.git
git push -u origin main
git tag v1.6.2 && git push origin v1.6.2
```

## 2. Build and publish the unsigned candidate

```bash
bash tools/build.sh                       # -> dist/<id>-<version>-windows-x64.dbxp
sha256sum dist/*.dbxp
```

Create a GitHub **Release** for tag `v1.6.2` and upload the exact `.dbxp` file
(and optionally `marketplace/release-candidates.json`). The URL must be HTTPS and
version-addressed; `.dbxp` files must never be committed to git.

## 3. Generate the candidate metadata from that same file

```bash
python tools/make-marketplace.py \
    --repo https://github.com/<you>/dbx-sql-change-request \
    --tag  v1.6.2 \
    --license Apache-2.0
```

This writes:

```text
marketplace/publishers/<publisher>.json
marketplace/candidates/<plugin-id>.json
marketplace/release-candidates.json
```

`sha256` and `size` are computed from the file in `dist/`, so **the file you upload
to the Release and the file you hashed must be the same bytes** (do not rebuild in
between, and do not edit the package by hand).

## 4. Open the pull request

Fork `t8y2/dbx-store`, then:

```text
publishers/<publisher>.json      <- marketplace/publishers/<publisher>.json
candidates/<plugin-id>.json      <- marketplace/candidates/<plugin-id>.json
```

PR template must state:

- capabilities: one workbench, no connection-provider, no filesystem provider
- permissions: `[]`
- data access: only through the plugin's own sidecar to user-configured databases
- network access: none from the UI sandbox; the sidecar connects to user-configured MySQL and to an optional update URL
- native sidecar: self-contained Windows x64 `.NET` executable over stdio JSON-RPC, runs as the current user, reads/writes `%APPDATA%\com.dbx.app\plugin-data\<plugin-id>`

CI stays red with `open candidate(s) awaiting DBX Store signing` until a maintainer
runs `/sign`. That is expected.

## 5. Next releases

Ship a new version by repeating steps 2–4 with a new tag/version; only
`candidates/<plugin-id>.json` needs to change (listing fields you omit keep their
current values).