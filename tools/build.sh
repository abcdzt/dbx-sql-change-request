#!/usr/bin/env bash
# Rebuild the sidecar and the .dbxp package in one step.
#   bash tools/build.sh              # 默认：非自解压（小 exe + 同目录 DLL）—— 对杀软最友好
#   bash tools/build.sh single       # 备用：自解压单文件
set -euo pipefail
cd "$(dirname "$0")/.."

MODE="${1:-folder}"
if [ "$MODE" = "single" ]; then
  OUT=bin; PUB_ARGS="-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true"
  BIN_OVERRIDE=""
  echo "== 1/2 发布 Sidecar（自解压单文件） =="
else
  OUT=bin-folder; PUB_ARGS="-p:PublishSingleFile=false"
  BIN_OVERRIDE="bin-folder"
  echo "== 1/2 发布 Sidecar（非自解压：小 exe + 同目录 DLL） =="
fi

dotnet publish backend-src -c Release -r win-x64 --self-contained true \
  $PUB_ARGS -p:DebugType=none -o "$OUT/windows-x64"

echo "== 2/2 打包 .dbxp =="
SCR_BIN_DIR="$BIN_OVERRIDE" python tools/package.py windows-x64
echo
echo "安装：DBX → 插件中心 → 设置 → 勾选“允许安装未签名开发包” → 本地安装 dist/*.dbxp"
