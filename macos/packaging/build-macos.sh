#!/usr/bin/env bash
set -euo pipefail

# 在 macOS 上构建（需要 .NET 10 SDK）。Windows 上请用 build-macos.ps1。
ARCH="${1:-arm64}"          # arm64 | x64
RID="osx-${ARCH}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CSPROJ="$ROOT/src/FhmMac/FhmMac.csproj"
PUB="$ROOT/artifacts/publish/$RID"
APP="$ROOT/artifacts/bundle/$RID/FhmLauncher.app"
ZIP="$ROOT/artifacts/FhmLauncher-macOS-$ARCH.zip"

echo "publish $RID ..."
dotnet publish "$CSPROJ" -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false \
  -o "$PUB" --nologo

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$PUB/"* "$APP/Contents/MacOS/"
cp "$ROOT/packaging/Info.plist" "$APP/Contents/Info.plist"
cp "$ROOT/packaging/AppIcon.icns" "$APP/Contents/Resources/AppIcon.icns"
printf 'APPL????' > "$APP/Contents/PkgInfo"
chmod +x "$APP/Contents/MacOS/FhmMac"

# 没有开发者证书时用 ad-hoc 签名，至少保证本机可启动。
codesign --force --deep --sign - "$APP"

rm -f "$ZIP"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$ZIP"
echo "built $ZIP"
