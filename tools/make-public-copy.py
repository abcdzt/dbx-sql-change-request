# -*- coding: utf-8 -*-
"""生成可公开发布的脱敏副本（用于 GitHub 开源仓库）。

用法：
    python tools/make-public-copy.py            # 输出到 ../sqlcr-public
    python tools/make-public-copy.py --out D:/tmp/public

做三件事：白名单拷贝、文本脱敏（内网地址 / 连接串 / 邮箱）、输出扫描报告。
不动当前工作副本。
"""
import argparse, os, re, shutil, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_OUT = os.path.join(os.path.dirname(ROOT), "sqlcr-public")

# 只拷贝这些（相对 ROOT）
INCLUDE_DIRS = ["backend-src", "ui", "assets", "tools", "docs"]
INCLUDE_FILES = ["manifest.json"]
# 目录内的排除项
SKIP_DIR_NAMES = {"bin", "obj", ".vs", "node_modules", "__pycache__", "dist", "bin-folder", ".git"}
SKIP_PATHS = {
    "assets/assoc",            # 内部系统对照表，涉密
    "tools/tests",             # 内部测试夹具（含对照表、真实库脚本）
    "docs/市场发布说明.md",     # 提交说明里有内网地址，单独重写
    "docs/DBX比较架构接口分析.md",  # 内部实现调研，非插件文档
}
SKIP_FILES = {"恢复说明-审核库误删.md"}

TEXT_EXT = {".cs", ".csproj", ".js", ".css", ".html", ".json", ".md", ".py", ".sh", ".txt", ".yml", ".yaml", ".svg"}

IP_RE = re.compile(r"\b(?:(?:10|172|192)\.\d{1,3}\.\d{1,3}\.\d{1,3}|47\.101\.159\.7)\b")
SCR1_RE = re.compile(r"SCR1:[A-Za-z0-9_\-]{20,}")
EMAIL_RE = re.compile(r"[\w.+-]+@upstream\.cn")
# 常见内部库名/系统名（按需再加）
NAME_RULES = [
    (re.compile(r"\bdemo\b", re.I), "example"),
    (re.compile(r"\bjxns\b", re.I), "example"),
]

report = []

PUBLIC_ID = "zhanght.database-change"
OLD_ID = "zhanght.database-change"
# 顺序敏感：先整体替换 id 与内部路径，再清理残留的公司/客户名
RULES = [
    (OLD_ID, PUBLIC_ID),
    ("D:\\600-code\\demo_niss", "D:\\code\\project"),
]


def sanitize(text, rel):
    orig = text
    text = SCR1_RE.sub("SCR1:<REDACTED>", text)
    text = IP_RE.sub("db.example.com", text)
    text = EMAIL_RE.sub("dev@example.com", text)
    for a, b in RULES:
        text = text.replace(a, b)
    text = re.sub(r"(?i)demo", "demo", text)
    text = re.sub(r"(?i)upstream", "upstream", text)
    if text != orig:
        report.append(rel)
    return text


def copy_tree(out):
    for d in INCLUDE_DIRS:
        src = os.path.join(ROOT, d)
        if not os.path.isdir(src):
            continue
        for cur, dirs, files in os.walk(src):
            rel_cur = os.path.relpath(cur, ROOT).replace("\\", "/")
            dirs[:] = [x for x in dirs if x not in SKIP_DIR_NAMES]
            for f in files:
                rel = (rel_cur + "/" + f).lstrip("./")
                if rel in SKIP_FILES or any(rel == p or rel.startswith(p + "/") for p in SKIP_PATHS):
                    continue
                if os.path.splitext(f)[1].lower() not in TEXT_EXT and f != "plugin.svg":
                    continue
                s = os.path.join(cur, f)
                t = os.path.join(out, rel)
                os.makedirs(os.path.dirname(t), exist_ok=True)
                if os.path.splitext(f)[1].lower() in TEXT_EXT:
                    try:
                        txt = open(s, encoding="utf-8").read()
                        open(t, "w", encoding="utf-8", newline="\n").write(sanitize(txt, rel))
                    except UnicodeDecodeError:
                        shutil.copy2(s, t)
                else:
                    shutil.copy2(s, t)
    for f in INCLUDE_FILES:
        s = os.path.join(ROOT, f)
        if os.path.exists(s):
            txt = open(s, encoding="utf-8").read()
            open(os.path.join(out, f), "w", encoding="utf-8", newline="\n").write(sanitize(txt, f))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=DEFAULT_OUT)
    a = ap.parse_args()
    out = os.path.abspath(a.out)
    if os.path.exists(out):
        shutil.rmtree(out)
    os.makedirs(out, exist_ok=True)
    copy_tree(out)
    # 模板文件（README / LICENSE / .gitignore / GitHub Actions / 提交说明）
    tpl = os.path.join(ROOT, "tools", "public-template")
    if os.path.isdir(tpl):
        for cur, _dirs, files in os.walk(tpl):
            for f in files:
                s2 = os.path.join(cur, f)
                rel = os.path.relpath(s2, tpl).replace("\\", "/")
                t2 = os.path.join(out, rel)
                os.makedirs(os.path.dirname(t2), exist_ok=True)
                if os.path.splitext(f)[1].lower() in TEXT_EXT:
                    open(t2, "w", encoding="utf-8", newline="\n").write(
                        sanitize(open(s2, encoding="utf-8").read(), rel))
                else:
                    shutil.copy2(s2, t2)
    print("输出:", out)
    print("脱敏过的文件(%d):" % len(report))
    for r in report:
        print("  -", r)
    # 复扫
    left = []
    for cur, dirs, files in os.walk(out):
        for f in files:
            p = os.path.join(cur, f)
            if os.path.splitext(f)[1].lower() not in TEXT_EXT:
                continue
            try:
                txt = open(p, encoding="utf-8").read()
            except UnicodeDecodeError:
                continue
            if IP_RE.search(txt) or SCR1_RE.search(txt) or EMAIL_RE.search(txt):
                left.append(os.path.relpath(p, out))
    print("残留需人工确认(%d):" % len(left))
    for r in left:
        print("  !", r)
    return 0 if not left else 2


if __name__ == "__main__":
    sys.exit(main())