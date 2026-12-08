# -*- coding: utf-8 -*-
"""生成 DBX 市场提交材料（publishers / candidates / release-candidates）。

用法：
    python tools/make-marketplace.py \
        --repo https://github.com/<you>/dbx-sql-change-request \
        --tag v1.6.2 \
        --license Proprietary

不传 --repo 时用占位地址，仅用于本地预览 JSON 结构；提交前必须换成真实的公开仓库地址。
"""
import argparse, hashlib, io, json, os

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "marketplace")
TARGET = "windows-x64"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", default="https://github.com/EXAMPLE/dbx-sql-change-request",
                    help="插件的公开源码仓库（HTTPS）")
    ap.add_argument("--tag", default="", help="Release 标签，默认 v<version>")
    ap.add_argument("--license", default="Proprietary", help="SPDX 标识，例如 MIT / Apache-2.0")
    a = ap.parse_args()

    man = json.load(io.open(os.path.join(ROOT, "manifest.json"), encoding="utf-8"))
    ver = man["version"]
    tag = a.tag or ("v" + ver)
    repo = a.repo.rstrip("/")
    pkg = "zhanght.database-change-%s-%s.dbxp" % (ver, TARGET)
    path = os.path.join(ROOT, "dist", pkg)
    if not os.path.exists(path):
        raise SystemExit("找不到 %s，请先 bash tools/build.sh 打包" % path)

    data = io.open(path, "rb").read()
    sha = hashlib.sha256(data).hexdigest()
    size = len(data)

    name_en = "DBX Database Change"
    desc_en = ("Database change management: raise a change request, approve it by role, "
               "then execute it against configured environments and databases. "
               "Every request, approval and execution is recorded in a separate audit schema.")
    name_zh = man["localizations"]["zh-CN"]["name"]
    desc_zh = man["localizations"]["zh-CN"]["description"]

    candidate = {
        "schemaVersion": 1,
        "id": man["id"],
        "publisher": man["publisher"],
        "version": ver,
        "name": name_en,
        "description": desc_en,
        "icon": repo + "/raw/" + tag + "/assets/plugin.svg",
        "tags": ["database", "ddl", "change-management", "approval", "audit", "mysql", "workflow"],
        "permissions": man.get("permissions", []),
        "source": repo + "/tree/" + tag,
        "homepage": repo,
        "license": a.license,
        "releaseNotes": "Initial marketplace release: change request → approval → execution, "
                        "per-module split orders, batch approval/execution in submission order, "
                        "long-running DDL watchdog, forced-update gate.",
        "localizations": {"zh-CN": {"name": name_zh, "description": desc_zh}},
        "targets": [{
            "target": TARGET,
            "url": repo + "/releases/download/" + tag + "/" + pkg,
            "sha256": sha,
            "size": size,
        }],
    }
    publisher = {"id": man["publisher"], "name": man["publisher"], "status": "unverified"}
    release = {
        "pluginId": man["id"],
        "version": ver,
        "candidates": [{
            "target": TARGET,
            "url": candidate["targets"][0]["url"],
            "sha256": sha,
            "size": size,
        }],
    }

    for sub, fname, doc in (("publishers", man["publisher"] + ".json", publisher),
                            ("candidates", man["id"] + ".json", candidate)):
        d = os.path.join(OUT, sub)
        os.makedirs(d, exist_ok=True)
        io.open(os.path.join(d, fname), "w", encoding="utf-8", newline="\n").write(
            json.dumps(doc, ensure_ascii=False, indent=2) + "\n")
        print("生成", os.path.join(d, fname))
    io.open(os.path.join(OUT, "release-candidates.json"), "w", encoding="utf-8", newline="\n").write(
        json.dumps(release, ensure_ascii=False, indent=2) + "\n")
    print("生成", os.path.join(OUT, "release-candidates.json"))
    print("包：%s（%d 字节）\nsha256：%s" % (pkg, size, sha))


if __name__ == "__main__":
    main()