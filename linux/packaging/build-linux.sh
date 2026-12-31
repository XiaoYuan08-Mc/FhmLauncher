#!/usr/bin/env bash
# 在 Linux 上原生构建：tar.gz / deb / AppDir，装了 appimagetool 时顺带出 AppImage。
# 用法：./packaging/build-linux.sh [x64|arm64|both]
set -euo pipefail

ARCH="${1:-x64}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CSPROJ="$ROOT/src/FhmLinux/FhmLinux.csproj"
ART="$ROOT/artifacts"

build_one() {
  local a="$1"
  local rid="linux-$a"
  local pub="$ART/publish/$rid"
  echo "publish $rid ..."
  dotnet publish "$CSPROJ" -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false \
    -o "$pub" --nologo
  [ -x "$pub/FhmLinux" ] || { echo "missing executable: $pub/FhmLinux"; exit 1; }
  python3 "$ROOT/packaging/package-linux.py" --publish "$pub" --arch "$a" --out "$ART"

  local appdir="$ART/appdir/linux-$a/AppDir"
  local host want aiarch
  host="$(uname -m)"
  want="x86_64"; aiarch="x86_64"
  [ "$a" = "arm64" ] && { want="aarch64"; aiarch="aarch64"; }
  if command -v appimagetool >/dev/null 2>&1 && [ "$host" = "$want" ]; then
    echo "build AppImage ($aiarch) ..."
    ARCH="$aiarch" appimagetool "$appdir" "$ART/FhmLauncher-linux-$a.AppImage"
  else
    echo "跳过 AppImage（需要本机架构为 $want 且已装 appimagetool）：AppDir 在 $appdir"
  fi
}

if [ "$ARCH" = "both" ]; then
  build_one x64
  build_one arm64
else
  build_one "$ARCH"
fi
