<div align="center">
  <img src="content/art/ui/icon.png" alt="Mahjong" width="96" />
  <h1>Mahjong</h1>
  <p><strong>开源四人麻将 · Godot 4.7.2 + .NET 10 NativeAOT</strong></p>
  <p>
    <a href="https://github.com/noobiemahjong/mahjong/actions/workflows/ci.yml"><img src="https://github.com/noobiemahjong/mahjong/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
    <a href="https://github.com/noobiemahjong/mahjong/releases"><img src="https://img.shields.io/github/v/release/noobiemahjong/mahjong?include_prereleases&label=Release" alt="Release" /></a>
    <img src="https://img.shields.io/badge/Godot-4.7.2%20Mono-478CBF?logo=godotengine&logoColor=white" alt="Godot 4.7.2 Mono" />
    <img src="https://img.shields.io/badge/.NET-10%20NativeAOT-512BD4?logo=dotnet&logoColor=white" alt=".NET 10 NativeAOT" />
    <img src="https://img.shields.io/badge/Platform-Windows%20%7C%20Android%20arm64%20%7C%20Docker-2ea44f" alt="Platform" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache--2.0-blue.svg" alt="License Apache-2.0" /></a>
  </p>
</div>

开源的四人麻将游戏，基于 Godot 4.7.2 与 C#（.NET 10）构建。内核与引擎解耦、采用确定性固定 tick 与同构同步架构，支持单机人机、局域网/公网联机、观战、断线重连、独立无头服务器与赛后全景回放。

## 游戏截图

### 主界面

![主界面](docs/assets/screenshots/main-menu.png)

*主界面支持单机游玩、局域网与互联网联机、本地/服务器回放及个人档案设置。*

### 对局中

![对局中](docs/assets/screenshots/in-game.png)

*四朝向牌桌呈现手牌、弃牌河、副露、听牌提示与倒计时罗盘。*

### 局间结算

![局间结算](docs/assets/screenshots/round-settlement.png)

*每局结束展示赢家牌型、中马结果与四家得分变动。*

## 核心特性

- **单机对局**：1 名真人与 3 名 Bot 完整跑完 8 局闭环，支持牌效表驱动的 `TableBotPolicy` 与听牌提示。
- **局域网联机**：UDP 自动发现与房间码直连，支持房主内嵌权威会话、多端镜像同步、观战与断线重连。
- **全景同构回放**：支持 `--record` 录制 `.mjr` v2 回放文件，并通过只读播放器按同构镜像流重建任意帧。
- **确定性内核**：`Mahjong.Core` 零引擎与网络依赖，固定种子可复现整场发牌、裁决与状态哈希。
- **公网联机与独立服务端**：`Mahjong.Server` 提供单端口多房间 TCP、HTTP Minimal API 与 WebSocket（`/ws` 单端口 WSS 模式，适配 Tailscale Funnel、Hugging Face Spaces 与反向代理），支持房间码建房/加入、服务端回放留存（默认 30 局）与按需下载，配套多架构 Docker 镜像与 Windows 独立包。
- **跨端原生发布**：桌面端 Windows `x64` 与移动端 Android `arm64-v8a` 支持 NativeAOT 导出，GitHub Actions 并行构建 Windows 客户端、Android APK、Windows 独立服务端与多架构 Docker 镜像，统一推送 GitHub Releases 与 GHCR。

## 玩法规则速览

| 项目 | 说明 |
| --- | --- |
| 牌副与鬼牌 | 136 张无花牌，红中作鬼牌 |
| 局数 | 一场 8 局，维护连庄计数 |
| 胡牌方式 | 自摸与抢杠（含平胡、七对、十三幺），无点炮、无立直 |
| 碰杠与跟庄 | 支持明杠、暗杠、补杠、首圈跟庄与抢杠承包 |
| 中马计分 | 翻 4 匹马（含红中马），按胡牌金额、跟庄、连庄、中马、收尾五步结算 |

详细配置与计分细则见 [规则变体](docs/cookbook/rules-variants.md) 与 [计分系统](docs/subsystems/scoring.md)。

## 架构概览

```mermaid
flowchart LR
  Client["Mahjong.Client (Godot 4.7.2)"] --> Session["Mahjong.Session"]
  Server["Mahjong.Server"] --> Session
  Session --> Core["Mahjong.Core (纯 C# 确定性内核)"]
  Core --> Tables["content/tables/*.bytes"]
```

模块职责、tick 循环与同步原语见 [架构说明](docs/architecture.md)，目标架构与协议设计见 [设计文档](docs/DESIGN.md)。

## 下载与试玩

- **客户端与 Windows 独立服务端**：前往 [GitHub Releases](https://github.com/noobiemahjong/mahjong/releases) 下载 Windows `x64` 客户端压缩包、Android `arm64-v8a` APK、Windows `x64` 自包含单文件服务端压缩包及 `SHA256SUMS.txt` 校验文件。
- **Docker 服务端镜像**：从 GitHub Packages 拉取多架构镜像（`linux/amd64` / `linux/arm64`）：`docker pull ghcr.io/noobiemahjong/mahjong-server:latest`。部署、环境变量与运维命令见 [公网服务器部署手册](docs/cookbook/server.md)。

## 从源码构建

环境前提：

- Windows 10/11（桌面端 AOT 导出另需 MSVC C++ 工作负载与 Windows 10 SDK）
- [.NET SDK 10.0.401](https://dotnet.microsoft.com/download)（由 `global.json` 锁定）
- [Godot 4.7.2](https://godotengine.org/)（mono / .NET 版）

常用命令：

```sh
pwsh -NoProfile -File tools/sync-content.ps1
dotnet build Mahjong.sln -warnaserror
dotnet test Mahjong.sln
dotnet run --project src/Mahjong.Server -- --serve
docker build -t mahjong-server .
pwsh -NoProfile -File tools/doc-gate/doc-gate.ps1 -Fail
```

用 Godot 打开 `src/Mahjong.Client` 运行 `Startup.tscn` 即可启动客户端；完整步骤与导出指南见 [开发手册](docs/handbook.md)、[构建指南](docs/cookbook/build.md) 与 [公网服务器部署手册](docs/cookbook/server.md)。

## 文档与路线

| 文档 | 内容 |
| --- | --- |
| [开发手册](docs/handbook.md) | 环境准备、跑起来、工作方式与目录导览 |
| [构建指南](docs/cookbook/build.md) | 构建、单测、无头服务端打包与 Docker 镜像构建 |
| [服务器部署](docs/cookbook/server.md) | 公网容器运行、环境变量、WSS 反代与排障 |
| [架构说明](docs/architecture.md) | 模块组成、核心循环、seam 与扩展点 |
| [设计文档](docs/DESIGN.md) | 目标架构、游戏循环、网络协议、回放与部署 |
| [里程碑](docs/milestones/README.md) | 阶段计划与任务状态 |
| [查表数据](docs/TABLES.md) | `content/tables/` 二进制表格式与来源 |
| [决策记录](.agents/notes/README.md) | 设计取舍与被否决方案 |
| [开发约定](AGENTS.md) | 跨目录规矩、提交格式与红线 |

## 许可证

本项目基于 [Apache License 2.0](LICENSE) 开源。
