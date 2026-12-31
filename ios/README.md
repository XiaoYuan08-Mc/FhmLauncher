# 繁花梦 iOS 启动器（NCLR）

iOS 上没有 JIT，JVM 起不来，所以这一端的游戏侧用 Horizon（Rust + wgpu 的 Minecraft 客户端实现）当引擎，启动器界面用 Objective-C 与 SwiftUI 写。Bundle ID `cn.mcfhm.launcher`，显示名「繁花梦」，只支持 Microsoft 正版登录，版本固定 Minecraft 26.3，启动后自动进入由 `api.mcfhm.cn` 下发的线路。

NCLR 上游由 **ZRXMAXLNX** 与 **可心** 开发，本仓库是繁花梦的定制分支，沿用 LGPL-3.0。

## 构建

需要 macOS、Xcode、Rust 1.100 工具链和 iOS 编译目标。

```bash
rustup target add aarch64-apple-ios wasm32-unknown-unknown
export HORIZON_DIR="$PWD/.local/horizon"
bash scripts/prepare-horizon.sh       # 拉 Horizon 源码并打 ios/patches 下的补丁
bash scripts/build-launcher.sh        # 完整引擎构建，产物在 dist/
```

`ios/ios/build-launcher.sh` 是不带引擎的旧入口构建，只用 `main_launcher_only.m`；新版界面走 `main_l1.m`，由 `scripts/build-launcher.sh` 驱动。构建完可以用 `scripts/verify-launcher-ipa.sh dist/<ipa>` 复核包内符号。

发布包是未签名 IPA，装到设备要自己用 Apple 开发者证书或侧载工具重签：

```bash
CODE_SIGN_IDENTITY="iPhone Distribution: 公司名 (TEAMID)" \
PROVISIONING_PROFILE="$PWD/enterprise.mobileprovision" \
HORIZON_DIR="$PWD/.local/horizon" PROFILE=release bash scripts/build-launcher.sh
```

签名方式不影响 JIT 限制，wasm 模组始终走 wasmtime 的 pulley 解释器。

## 结构

```
ios/
├─ ios/                 Xcode 工程、启动器主程序（main_l1.m）、侧栏与资源
├─ port/                Rust 端口：winit 分支、hzr-export 资源导出链、hzr-device 组装
├─ patches/             Horizon 的 iOS 补丁（Metal、触摸输入、快速进服等）
├─ mods/                TouchController 移植（.hmod）
└─ scripts/             准备引擎、构建、校验 IPA
```

## 资源分发

仓库、CI 构建和发布的 IPA 都不包含 Mojang 或 Microsoft 的 Minecraft 专有资源。客户端 JAR、资源索引和由它们生成的数据表都在用户设备上现算：`hzr-export` 读取玩家自己下载的 `client.jar`，生成 38 组 Horizon 数据表，`hzr-device` 组装成设备侧资源目录，全程不出本机。

`.gitignore` 已排除 `*.jar`、`.local/`、`horizon-client/`、`assets/objects/` 和 `*.ipa`。请不要在 Issue 或 PR 里上传游戏文件。

## 许可

LGPL-3.0，见 `LICENSE`。Horizon 与 winit 等第三方组件沿用各自的许可证。Minecraft、Mojang、Xbox 是各自权利人的商标，本项目与 Mojang Studios、Microsoft 没有隶属或授权关系。
