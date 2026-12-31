# FhmLauncher（Windows）

C# / WPF 写的桌面启动器，.NET 10，自包含单文件发布，目标机不用装 .NET 运行时。

## 构建

```powershell
cd windows/FhmLauncher
dotnet publish -c Release
```

产物在 `bin/Release/net10.0-windows/win-x64/publish/FhmLauncher.exe`，可以直接发出去。

## 结构

```
FhmLauncher/
├─ Services/           网络、装配、更新与启动链路
│  ApiClient           配置/状态/公告拉取，大文件分段下载
│  LaunchCoordinator   登录 → 协议 → 整合包 → Java → 拉起游戏
│  ModpackService      mrpack / zip 安装与校验
│  GameInstaller       原版与 Fabric 版本、库、资源、natives 装配
│  GameLauncher        JVM 参数与 --quickPlayMultiplayer
│  MicrosoftAuthService 设备码登录，令牌落本地
│  RustCore            fhm_core.dll 的 P/Invoke 封装，带 C# 回退
│  UpdateService       下载、校验、覆盖自身并重启
├─ Views/              主页、个人主页、更新日志、设置、关于，以及安装/公告/登录/更新弹窗
├─ Models/             接口模型
└─ Themes/             浅色与深色主题字典
```

## 数据目录

exe 旁边两个文件夹：`.minecraft` 放游戏数据，`FhmLauncher` 放配置、日志、缓存、Java 运行时。exe 所在目录不可写时整体回退到 `%AppData%`。

## 环境变量

| 变量 | 作用 |
| --- | --- |
| `FHM_API_BASE` | 覆盖接口地址，测试环境用 |
| `FHM_DATA_ROOT` | 覆盖数据目录，便携部署和自动化测试用 |

## 说明

- `fhm_core.dll` 是本项目 Rust 核心（下载、Java 扫描、启动参数、票据验签）的预编译产物，不随仓库分发。没有它时 `RustCore` 自动走 C# 实现，游戏仍能正常启动。
- 界面自检可以离屏渲染截图：`$env:FHM_MOCK="1"; $env:FHM_SHOT="<输出目录>"`，跑一次就退出。
