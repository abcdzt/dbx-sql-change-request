#!/usr/bin/env python3
"""Build a DBX .dbxp package for the SQL Change Request plugin.

The official `dbx-plugin package` only supports Rust/Go sidecars, and this plugin ships a
C#/.NET sidecar, so the package is assembled here in the exact format DBX expects:

    <plugin-id>-<version>-<target>.dbxp  (ZIP)
      manifest.json
      checksums.json      {"algorithm":"sha256","files":{path: sha256}}
      assets/... ui/... bin/<target>/...

Install with: DBX → 插件中心 → 设置 → 允许安装未签名开发包 → 本地安装。
"""
import hashlib
import json
import os
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TARGET = sys.argv[1] if len(sys.argv) > 1 else "windows-x64"
OUTDIR = os.path.join(ROOT, "dist")

INCLUDE = ["assets", "ui", "bin"]           # bin holds bin/<target>/*.exe
ALWAYS = ["manifest.json"]
SKIP_NAMES = {"demo-data.json"}             # local preview fixture, not shipped
BIN_OVERRIDE = os.environ.get("SCR_BIN_DIR", "").strip()
SIGNTOOL = os.environ.get("SCR_SIGNTOOL", "").strip()
CERT_PFX = os.environ.get("SCR_CERT_PFX", "").strip()
CERT_SHA1 = os.environ.get("SCR_CERT_THUMBPRINT", "").strip()
TS_URL = os.environ.get("SCR_TS_URL", "http://timestamp.digicert.com").strip()


def sign_file(path):
    import subprocess
    if not SIGNTOOL:
        return False
    if not (CERT_PFX or CERT_SHA1):
        sys.exit("SCR_SIGNTOOL 已设置，但缺少 SCR_CERT_PFX 或 SCR_CERT_THUMBPRINT")
    args = [SIGNTOOL, "sign", "/fd", "SHA256"]
    if TS_URL:
        args += ["/tr", TS_URL, "/td", "SHA256"]
    if CERT_SHA1:
        args += ["/sha1", CERT_SHA1]
    else:
        args += ["/f", CERT_PFX]
        pw = os.environ.get("SCR_CERT_PASSWORD", "")
        if pw:
            args += ["/p", pw]
    args.append(path)
    r = subprocess.run(args, capture_output=True, text=True)
    if r.returncode != 0:
        sys.exit("签名失败: %s\n%s\n%s" % (path, r.stdout, r.stderr))
    print("   signed %s" % path)
    return True


def collect():
    files = []
    for name in ALWAYS:
        p = os.path.join(ROOT, name)
        if os.path.isfile(p):
            files.append((name, p))
    for d in INCLUDE:
        if d == "bin" and BIN_OVERRIDE:
            src = os.path.join(BIN_OVERRIDE, TARGET)
            if not os.path.isdir(src):
                sys.exit("SCR_BIN_DIR has no %s subdirectory: %s" % (TARGET, src))
            for dirpath, _, filenames in os.walk(src):
                for fn in filenames:
                    full = os.path.join(dirpath, fn)
                    rel = "bin/%s/%s" % (TARGET, os.path.relpath(full, src).replace(os.sep, "/"))
                    files.append((rel, full))
            continue
        base = os.path.join(ROOT, d)
        if not os.path.isdir(base):
            continue
        for dirpath, _, filenames in os.walk(base):
            for fn in filenames:
                if fn.startswith(".") or fn.endswith((".pdb", ".map")):
                    continue
                if d == "ui" and fn in SKIP_NAMES:
                    continue
                full = os.path.join(dirpath, fn)
                rel = os.path.relpath(full, ROOT).replace(os.sep, "/")
                if rel.startswith("bin/") and "/" in rel[len("bin/"):]:
                    if not rel.startswith("bin/%s/" % TARGET):
                        continue
                files.append((rel, full))
    return sorted(files)


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main():
    manifest = json.load(open(os.path.join(ROOT, "manifest.json"), encoding="utf-8"))
    pid, version = manifest["id"], manifest["version"]
    files = collect()
    if not files:
        sys.exit("no files to package")

    exe = (manifest.get("entrypoints", {}).get("backend") or {}).get("executable")
    if exe and not any(rel == exe for rel, _ in files):
        sys.exit("manifest backend executable is not part of the package: %s" % exe)

    if exe and SIGNTOOL:
        for rel, path in files:
            if rel == exe:
                sign_file(path)

    checksums = {"algorithm": "sha256", "files": {rel: sha256(path) for rel, path in files}}
    os.makedirs(OUTDIR, exist_ok=True)
    out = os.path.join(OUTDIR, "%s-%s-%s.dbxp" % (pid, version, TARGET))
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for rel, path in files:
            zi = zipfile.ZipInfo(rel, date_time=(1980, 1, 1, 0, 0, 0))
            zi.compress_type = zipfile.ZIP_DEFLATED
            zi.external_attr = (0o755 if rel.startswith("bin/") else 0o644) << 16
            with open(path, "rb") as fh:
                z.writestr(zi, fh.read())
        z.writestr(zipfile.ZipInfo("checksums.json", date_time=(1980, 1, 1, 0, 0, 0)),
                   json.dumps(checksums, indent=2, ensure_ascii=False))
    print("built %s (%d files, %.1f MiB)" % (out, len(files) + 1, os.path.getsize(out) / 1048576))
    for rel, path in files[:12]:
        print("   %-56s %10d" % (rel, os.path.getsize(path)))
    if len(files) > 12:
        print("   ... 共 %d 个文件" % len(files))


if __name__ == "__main__":
    main()
