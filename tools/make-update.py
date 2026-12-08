# -*- coding: utf-8 -*-
"""生成 latest.json（给插件「版本更新」用）。

用法（在 sqlcr 根目录，打包之后）：
    python tools/make-update.py                      # 用 updates/base-url.txt 里的地址
    python tools/make-update.py --base-url http://…/updates --notes "修复 xxx"
输出：updates/latest.json（含 version / url / sha256 / notes / publishedAt）
把 dist 里的 .dbxp 和这个 latest.json 一起提交到 git 的 updates/ 目录即可。
"""
import argparse, hashlib, io, json, os, re, time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
UPD = os.path.join(ROOT, "updates")


def base_url_from_file():
    """updates/base-url.txt 里第一行非注释内容 = latest.json 所在目录的 raw 地址。"""
    p = os.path.join(UPD, "base-url.txt")
    if os.path.exists(p):
        for line in io.open(p, encoding="utf-8"):
            line = line.strip()
            if line and not line.startswith("#"):
                return line
    return ""

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--base-url", default="", help="latest.json/dbxp 所在目录的 raw 地址；默认读 updates/base-url.txt")
    ap.add_argument("--notes", default="", help="更新说明")
    ap.add_argument("--dbxp", default="", help="指定 .dbxp；默认取 dist 下版本号最大的")
    ap.add_argument("--min-version", default="", help="最低可运行版本（低于它的客户端禁止登录）；默认=当前版本，传 0 表示不限制")
    a = ap.parse_args()

    man = json.load(io.open(os.path.join(ROOT, "manifest.json"), encoding="utf-8"))
    ver = man["version"]
    base = (a.base_url or base_url_from_file()).rstrip("/")
    dbxp = a.dbxp
    if not dbxp:
        cands = [f for f in os.listdir(os.path.join(ROOT, "dist"))
                 if f.endswith(".dbxp") and ver in f] if os.path.isdir(os.path.join(ROOT, "dist")) else []
        dbxp = os.path.join(ROOT, "dist", cands[0]) if cands else ""
    if not dbxp or not os.path.exists(dbxp):
        raise SystemExit("找不到与版本 %s 对应的 .dbxp，请先打包或传 --dbxp" % ver)

    sha = hashlib.sha256(io.open(dbxp, "rb").read()).hexdigest()
    doc = {
        "version": ver,
        "url": ((base + "/") if base else "") + os.path.basename(dbxp),
        "sha256": sha,
        "notes": a.notes or ("版本 " + ver),
        "publishedAt": time.strftime("%Y-%m-%d"),
    }
    # 强制更新：默认要求所有客户端升到本版本；传 --min-version 0 可关闭
    minv = (a.min_version or "").strip()
    if minv != "0":
        doc["minVersion"] = minv or ver
    out = os.path.join(ROOT, "updates")
    os.makedirs(out, exist_ok=True)
    p = os.path.join(out, "latest.json")
    io.open(p, "w", encoding="utf-8", newline="\n").write(json.dumps(doc, ensure_ascii=False, indent=2))
    print("已生成", p)
    print(json.dumps(doc, ensure_ascii=False, indent=2))

if __name__ == "__main__":
    main()
