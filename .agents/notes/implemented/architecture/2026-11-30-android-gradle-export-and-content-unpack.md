# Agent Note: Android Gradle 导出、条件 NativeAOT 与包内内容解包

Status: implemented — 已在 Godot 4.7.2 + .NET 10 + Android 真机（arm64-v8a）完成 APK 导出、安装与单机牌桌实测。

## Problem

在 Windows 开发机上将 `Mahjong.Client`（Godot 4.7.2 + `net10.0`）导出到 Android 时遇到三个阻塞：Godot 4.7.2 预构建 Android 模板只支持 `net9.0`；`Mahjong.Client.csproj` 无条件开启 `PublishAot=true`，导致 Windows 主机交叉编译 `android-arm64` 时 ILCompiler 报错 `Cross-OS native compilation is not supported`；Android APK 内 `res://content/` 打包在 `.pck` 中，`Mahjong.Core.Content.ContentPaths.Resolve()` 无法通过文件系统直接读取规则 JSON 与 6 个查表 `.bytes`。

## Decision

Android 导出预设在 `src/Mahjong.Client/export_presets.cfg` 中启用 `gradle_build/use_gradle_build=true`（arm64-v8a、`min_sdk="26"`、`target_sdk="36"`、`include_filter="content/*.json, content/tables/*.bytes"`），并在 `src/Mahjong.Client/project.godot` 启用 `textures/vram_compression/import_etc2_astc=true` 与传感器横屏 `window/handheld/orientation=4`；本地生成的 `src/Mahjong.Client/android/` Gradle 模板目录由 `.gitignore` 忽略。

`src/Mahjong.Client/Mahjong.Client.csproj` 将 `PublishAot` 改为条件属性 `Condition="!$([System.String]::Copy('$(RuntimeIdentifier)').StartsWith('android'))"`，Windows 桌面端继续走 NativeAOT，Android 端走 Godot 4.7.2 匹配的 `Microsoft.NETCore.App.Runtime.Mono.android-arm64` 运行时。

新增 `src/Mahjong.Client/ClientContentPaths.cs` 作为客户端内容目录解析入口：保留 `MAHJONG_CONTENT_DIR` 与桌面文件系统解析优先；在 Android 或包内资源回退场景下，用 Godot `FileAccess` 将 `res://content/` 的 5 个 JSON 与 6 个查表 `.bytes` 校验解包到 `user://content/`（以 `manifest.json` 字节一致作为缓存命中与原子完成标记），再把真实目录交给 `ContentCatalog`/`TableCatalog`，保持 `Mahjong.Core` 零引擎依赖。

## Alternatives considered

1. 降级工程到 `net9.0` 以使用预构建 Android 模板：放弃，全仓依赖 `net10.0` 工具链与既有桌面 AOT 配方，降级会撕裂目标框架基线。
2. 在 Android 端强行开启 NativeAOT 或 Mono AOT（`RunAOTCompilation=true`）：放弃，ILCompiler 不支持 Windows 到 Android 交叉编译，Godot 4.7.2 Android 模板加载的是 MonoVM 而非 NativeAOT 宿主，且 `Godot.NET.Sdk/4.7.2` 走 `net10.0` 而非 `net10.0-android` 管线。
3. 把 Godot `FileAccess` 逻辑下沉到 `Mahjong.Core.Content.ContentPaths`：放弃，会破坏 `Mahjong.Core` 引擎无关与零外部依赖的架构边界。

## Consequences

Windows 桌面端 AOT 发布路径与 `Mahjong.Core` 纯 C# 边界保持不变；Android 真机（实测 `3200×2136` 平板）可打包安装并正常完成内容解包、6 表加载与单机对局。

Android 端在 Godot 官方接入 Android NativeAOT 之前运行在 MonoVM 上，后续发布包通过 Release 导出与裁剪控制体积；本机或 CI 导出 Android 前需先在 `src/Mahjong.Client/android/` 安装对应版本的 Android 构建模板并同步 `content/`。
