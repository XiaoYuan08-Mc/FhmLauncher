# FHMClientKit

繁花梦 Paper 服的进服准入插件。校验由启动器完成，客户端不用装 mod。

## 流程

1. 玩家在启动器点「启动」，启动器把正版 access token 交给 `/api/launcher/session`，换一张 180 秒有效期、带 nonce 的 RSA 票据。
2. 票据提交到 `/api/launcher/handshake` 排队；插件（或 API 中转）取走，用公钥验签，检查过期与 nonce 重放，按 UUID 记下。
3. 玩家进服时插件只认这张票据，UUID 与玩家名对上才放行；票据一次性消费。
4. 放行后弹服务器协议，拒绝直接断连。
5. 没有合法票据的连接按 `verification.fail-notice` 的文案断开。

## 构建

`build.ps1` 直接用服务端自带 `libraries` 里的 paper-api 作 classpath，不走 Gradle：

```powershell
$env:FHM_SERVER_DIR = '<服务端目录>'
$env:JAVA_HOME = '<JDK 25>'
.\build.ps1
```

产物 `build/FHMClientKit-1.3.0.jar`，丢进 `plugins/` 即可。

## 配置

`src/main/resources/config.yml` 会一起打进 jar。仓库里的 `launcher-key`、`relay-key` 留空，自建服要按自己的密钥填：

- `verification.launcher-key`：32 字节 AES 密钥的 Base64，必须和启动器内置的一致。
- `verification.relay-key`：API 中转队列的鉴权头，必须和 API 侧 `launcherRelayKey` 一致。
- `verification.launcher-ticket-seconds`、`protocol.*`、`resource-pack.*`、`client-mods` 按需改，改完 `/fhm reload`。

## 命令

`/fhm info`、`/fhm reset <玩家>`、`/fhm accept`、`/fhm decline`、`/fhm pack`、`/fhm reload`，需要 `fhm.admin`。

## clientmod

`clientmod/` 是早期的 Fabric 客户端 mod，1.3.0 起准入改由启动器完成，这部分只留作参考，不参与构建。
