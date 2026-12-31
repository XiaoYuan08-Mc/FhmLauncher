# FhmLauncher（Linux）

Avalonia 11.3 + .NET 10 写的 Linux 端，自包含发布，不需要用户装 .NET。功能与 macOS 端一致：正版登录、线路自动选择、整合包下发、进服准入、Java 扫描与准备、日志导出。

![主页](docs/screenshots/light/01-home.png)

## 构建

Linux 上原生构建：

```bash
./packaging/build-linux.sh x64        # 或 arm64 / both
```

装好 `appimagetool` 且本机架构对得上时顺带出 AppImage，否则只出 AppDir。Windows 上交叉构建用 `packaging/build-linux.ps1`。

产物：`artifacts/` 下的 `FhmLauncher-linux-<arch>.tar.gz`、`fhm-launcher_<版本>_<arch>.deb`，以及 AppImage。

## 运行

```bash
chmod +x FhmLauncher-linux-x64.AppImage
./FhmLauncher-linux-x64.AppImage

# Ubuntu 22.04+ 没装 libfuse2 时
./FhmLauncher-linux-x64.AppImage --appimage-extract-and-run

sudo dpkg -i fhm-launcher_1.4.0_amd64.deb
```

便携包解压后跑 `install.sh`，装到用户目录，不需要 root。

## 数据目录

按 XDG 走：

```
~/.local/share/FhmLauncher/minecraft     版本、库、资源、实例、存档
~/.local/share/FhmLauncher/launcher      settings、auth、logs、cache、runtime
```

`FHM_DATA_ROOT` 可整体覆盖。

## 结构

```
linux/
├─ src/FhmLinux/        Avalonia 工程（Services / ViewModels / Views / Themes）
├─ packaging/           build-linux.ps1|sh、package-linux.py、desktop 入口、AppRun
└─ docs/screenshots/    浅色与深色两套页面截图
```

令牌优先存系统密钥环（libsecret），不可用时回退到 0600 权限的文件。
