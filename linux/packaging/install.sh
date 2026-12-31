#!/bin/sh
# 繁花梦启动器便携包安装脚本
# 默认装到 ~/.local/share/fhm-launcher，不需要 root；加 --system 装到 /opt（需要 sudo）。
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"
MODE="user"
[ "${1:-}" = "--system" ] && MODE="system"

if [ "$MODE" = "system" ]; then
  PREFIX="/opt/fhm-launcher"
  BIN="/usr/local/bin/fhm-launcher"
  APPS="/usr/share/applications"
  ICONS="/usr/share/icons/hicolor/512x512/apps"
  SUDO="sudo"
else
  PREFIX="${XDG_DATA_HOME:-$HOME/.local/share}/fhm-launcher"
  BIN="${HOME}/.local/bin/fhm-launcher"
  APPS="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
  ICONS="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/512x512/apps"
  SUDO=""
fi

echo "安装到 $PREFIX"
$SUDO mkdir -p "$PREFIX" "$(dirname "$BIN")" "$APPS" "$ICONS"
$SUDO cp -a "$HERE/." "$PREFIX/"
$SUDO chmod +x "$PREFIX/FhmLinux"
$SUDO ln -sf "$PREFIX/FhmLinux" "$BIN"
$SUDO cp -f "$PREFIX/share/icons/hicolor/512x512/apps/fhm-launcher.png" "$ICONS/fhm-launcher.png" 2>/dev/null || true
$SUDO sed "s|^Exec=.*|Exec=$BIN %U|" "$PREFIX/share/applications/fhm-launcher.desktop" > "$APPS/fhm-launcher.desktop"

if command -v update-desktop-database >/dev/null 2>&1; then update-desktop-database "$APPS" >/dev/null 2>&1 || true; fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then gtk-update-icon-cache -q -t -f "$(dirname "$(dirname "$(dirname "$ICONS")")")" >/dev/null 2>&1 || true; fi

echo "完成。菜单里搜「繁花梦」或直接运行 fhm-launcher。"
