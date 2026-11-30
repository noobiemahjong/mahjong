# Agent Note: M2.5 T-1 客户端素材清单、同步脚本与统一 Theme

Status: implemented — 客户端美术/字体/音频入库为独立清单，不进服务端 `contentHash`；`MahjongTheme.tres` 成为默认主题。

## Problem

M2.5 要把旧项目的美术、字体、音频搬进 Godot。服务端 `content/manifest.json` 的 `contentHash` 决定回放与握手兼容；客户端资源进了它，每换一张图就让所有回放与联机版本失配。

## Decision

1. 素材放 `content/{art,fonts,audio}`，各带自己的 `manifest.json`（`source/target/usage/ninePatch`），不写 `content/manifest.json`；`ClientAssetManifestTests` 钉住 `contentHash`。
2. `tools/sync-content.ps1` 把 `content/` 镜像到 `src/Mahjong.Client/content/`（该目录已在 `.gitignore`）。
3. 牌面路径是 Core 里的纯函数 `TileArtPaths`（可单测），Godot 侧 `TileTextureCatalog` 只加载。
4. 统一主题是手写 `.tres` + `project.godot` 的 `gui/theme/custom`；`UiFont.Apply` 读同一份，不再用系统字体。

## Alternatives considered

- 把客户端资源并入 `contentHash`：任何美术改动都使回放失配，放弃。
- 用 Godot 项目目录直接放素材、不留 `content/` 单一来源：服务端/测试读不到，且与 `content/` 约定冲突。

## Consequences

- 改素材走 `tools/import-client-assets.ps1`（只读旧项目）后再同步；新增素材必须进清单，否则 `AllManifestEntries_ExistOnDiskAndCountsMatch` 失败。
- 导出包需包含 `content/{art,fonts,audio}`，归 T-7。
