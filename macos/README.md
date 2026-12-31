# FhmLauncher（macOS）

Avalonia 11.3 + .NET 10 写的 macOS 端，可以交叉发布 `osx-arm64` / `osx-x64`。跟 Windows 端共用一套服务逻辑，界面重画成 Avalonia。

![主页](docs/screenshots/light/01-home.png)

## 构建

在 macOS 上（需要 .NET 10 SDK）：

```bash
./packaging/build-macos.sh arm64     # 或 x64
```

脚本会 publish、拼出 `FhmLauncher.app`、做 ad-hoc 签名，最后打成 zip。Windows 上交叉构建用 `packaging/build-macos.ps1`。

产物：`artifacts/FhmLauncher-macOS-<arch>.zip`。

## 运行

解压得到 `FhmLauncher.app`，拖进「应用程序」。首次打开被 Gatekeeper 拦时右键 →「打开」，或者：

```bash
xattr -dr com.apple.quarantine /Applications/FhmLauncher.app
codesign --force --deep --sign - /Applications/FhmLauncher.app   # Windows 上打的包没有 Apple 签名
```

正式分发要用 Developer ID 重签并公证。

## 数据目录

默认 `~/Library/Application Support/FhmLauncher`，`FHM_DATA_ROOT` 可覆盖。令牌存系统钥匙串，钥匙串不可用时回退到 0600 文件。

```
macos/
├─ src/FhmMac/          Avalonia 工程（Services / ViewModels / Views / Themes）
├─ packaging/           build-macos.ps1|sh、Info.plist、AppIcon.icns、zip-macos.py
└─ docs/screenshots/    浅色与深色两套页面截图
```
