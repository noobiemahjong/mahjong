# Agent Note: 发布流水线默认公网地址注入与 Windows 客户端打包

Status: implemented — 通过 GitHub Actions Variable `DEFAULT_PUBLIC_SERVER_URL` 在构建期向 Android APK 与新增 Windows 客户端包注入默认公网地址，且不覆盖旧版用户已有配置

## Problem

Android APK 与桌面客户端此前默认的 `PublicServerUrl` 为空串，新安装玩家需要手动输入公网服务器地址；同时 `.github/workflows/release.yml` 仅打包 Android 客户端、Windows 服务端与 Docker 镜像，缺少可直接分发的 Windows 桌面客户端产物。

## Decision

1. **区分「未设置」与「玩家显式修改/清空」**：在 `ClientSettingsData` 追加 `bool PublicServerUrlCustomized = false`（默认 `false` 兼容旧版 `settings.json`），并提供 `WithDefaultPublicServerUrl(string?)`：仅当传入地址合法且 `PublicServerUrlCustomized == false` 且当前 `PublicServerUrl` 为空时才填入默认值。
2. **构建期配置载体**：在 `src/Mahjong.Client/project.godot` 的 `[application]` 下新增 `config/default_public_server_url=""`；`ClientSettings.LoadInitial()` 启动时读取该项并调用 `WithDefaultPublicServerUrl`（仅变更时写盘）。`SettingsDialog.CommitPublicServer()` 仅在用户实际改变 `PublicServerUrl`（含清空）时置 `PublicServerUrlCustomized = true`。
3. **CI 变量注入与 Windows 客户端打包**：在 `.github/workflows/release.yml` 的 `build-android` 中读取 `vars.DEFAULT_PUBLIC_SERVER_URL`（非空时校验为 `http(s)://` 且无引号/换行）写入 `project.godot`；新增 `build-windows-client` job（`windows-latest`、缓存 Godot 4.7.2 mono Win64 与导出模板、同步内容、注入版本号与默认地址、导出 NativeAOT `Mahjong.exe`、复制 `content/*.json` 与 `content/tables/*`、打包 `Mahjong-<tag>-client-win-x64.zip` 与校验和）并接入 `publish` 与 Release Notes。

## Alternatives considered

- **把默认地址硬编码进 C# 源码**：放弃，换域名或测试服需要改代码发提交；使用 GitHub Actions Variable 可在不改仓库代码的情况下切换默认地址。
- **每次启动强制覆盖 `PublicServerUrl`**：放弃，会覆盖已安装旧版玩家的自填服务器或显式清空操作。
- **在 Windows 客户端使用 `include_filter` 把 `content/` 塞进 PCK**：放弃，保持与现有 [aot-smoke.ps1](../../../../tools/aot-smoke/aot-smoke.ps1) 的外置 `content/` 布局一致，`ContentPaths` 无需额外改动。

## Consequences

- 在仓库 Settings → Secrets and variables → Actions → Variables 配置 `DEFAULT_PUBLIC_SERVER_URL` 后，新打出的 Android APK 与 Windows 客户端首次启动即预填该地址，旧版玩家若已填写自定义地址或新玩家手动修改/清空后均不受后续升级影响。
- 仓库 `src/Mahjong.Client/project.godot` 中 `config/default_public_server_url` 保持为空串，CI 仅在构建副本中注入。
- 每次 `v*` 标签发布新增 `Mahjong-<tag>-client-win-x64.zip` 产物，首次运行 `build-windows-client` 会缓存 Godot 4.7.2 mono Win64 编辑器与导出模板。
