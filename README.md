# FhmLauncher

![繁花梦启动器](windows/FhmLauncher/Assets/banner.jpg)

「繁花梦」Minecraft 服务器的启动器，五个平台各自实现，共用同一套账号、线路、封禁与进服票据。接口地址 `https://api.mcfhm.cn`。

| 端 | 技术栈 | 目录 |
| --- | --- | --- |
| Windows | C# / WPF / .NET 10 | [`windows/`](windows/) |
| Android | Java / Kotlin，基于 FCL 分支 | [`android/`](android/) |
| iOS | Objective-C / SwiftUI，游戏侧为 Horizon（Rust） | [`ios/`](ios/) |
| macOS | C# / Avalonia 11.3 / .NET 10 | [`macos/`](macos/) |
| Linux | C# / Avalonia 11.3 / .NET 10 | [`linux/`](linux/) |

## 做什么

- 只支持 Microsoft 正版登录，没有离线账户。
- 线路自动选择：IPv6 直连优先，樱花映射与 CDN 兜底，全部失败不回退到线上入口。
- 整合包下发：读 `/api/config` 拿推荐整合包，支持 Modrinth `.mrpack` 与完整客户端 zip，装完自动装配原版或 Fabric 版本。
- 进服准入：启动器把正版 access token 交给 `/api/launcher/session` 换 180 秒票据，再提交 `/api/launcher/handshake`；服务端插件轮询取走验签，通过才放行。客户端不需要装任何准入 mod。
- 公告、封禁详情、版本闸门、自带更新（exe 直链，SHA256 + RSA 签名校验）。

## 构建

各端的构建与打包命令写在对应目录里：

- Windows：`cd windows/FhmLauncher && dotnet publish -c Release`，产出 `FhmLauncher.exe`（自包含单文件）。服务端插件在 `windows/FHMClientKit`。
- Android：`./gradlew :FCL:assembleRelease`，或 `build-android.ps1`（中文路径下自动挂英文盘符）；需要 JDK 21、Android SDK 与 NDK。
- iOS：`ios/ios/build-launcher.sh`（本机 Xcode 工具链），Rust 端口在 `ios/port`，Minecraft 侧补丁在 `ios/patches`。
- macOS：`macos/packaging/build-macos.sh arm64|x64`，或 Windows 上用 `build-macos.ps1`。
- Linux：`linux/packaging/build-linux.sh x64|arm64|both`，装了 `appimagetool` 时顺带出 AppImage。

## 仓库说明

- 不含发布产物。exe、apk、ipa、AppImage、deb、zip 都在 [Releases](https://github.com/XiaoYuan08-Mc/FhmLauncher/releases)。
- 不含需要单独准备的运行时资产：安卓的 JRE 包、LWJGL aar、原生 `.so`，iOS 的 Horizon 源码包，以及 Windows 的 `fhm_core.dll`（缺失时启动器自动回退到 C# 实现，功能少一部分但不影响启动游戏）。
- 密钥与签名文件不入库：安卓签名 keystore、`private_key.pepk`、`local.properties` 都在本地。服务端插件的 `launcher-key` / `relay-key` 在仓库里留空，自建服要自己填。

## 许可与致谢

Windows、macOS、Linux、iOS 启动器部分为本项目代码。Android 端是 [Fold Craft Launcher](https://github.com/FCL-Team/FoldCraftLauncher) 的分支，沿用 GPLv3；iOS 端的游戏引擎基于开源项目 Horizon（Rust + wgpu 的 Minecraft 客户端实现），沿用 LGPL，详见 `ios/LICENSE`。第三方组件的版权与许可各自保留。
