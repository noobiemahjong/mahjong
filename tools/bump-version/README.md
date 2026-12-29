# bump-version

统一递增全仓语义化版本号与 Android `version/code` 的本地工具，编码规则与 [.github/workflows/release.yml](../../.github/workflows/release.yml) 保持一致。

## 同步文件

1. `Directory.Build.props`：`<Version Condition="'$(Version)' == ''">X.Y.Z</Version>`
2. `src/Mahjong.Client/project.godot`：`config/version`
3. `src/Mahjong.Client/export_presets.cfg`：`version/name` 与 `version/code`
4. `src/Mahjong.Client/Startup.cs`：`ProjectSettings.GetSetting("application/config/version", ...)` 兜底值
5. `src/Mahjong.Tests/Server/ServerHttpApiTests.cs`：`Assert.Equal("...", health.Version);`

## versionCode 规则

- 合法格式：`major.minor.patch` 或 `major.minor.patch-prerelease`（要求 `minor < 100`、`patch < 100`）。
- 正式版 `preNum = 99`；预发布版取末尾数字（`0..98`，无数字后缀默认 `1`）。
- `versionCode = major * 1000000 + minor * 10000 + patch * 100 + preNum`（例：`0.7.1` → `70199`）。

## 用法

```powershell
# 预览指定版本（不写盘）
pwsh -File tools/bump-version/bump-version.ps1 0.7.1 -DryRun

# 写入指定版本
pwsh -File tools/bump-version/bump-version.ps1 0.7.1

# 基于当前 Directory.Build.props 自动递增
pwsh -File tools/bump-version/bump-version.ps1 patch
pwsh -File tools/bump-version/bump-version.ps1 minor
pwsh -File tools/bump-version/bump-version.ps1 major

# 预发布版本
pwsh -File tools/bump-version/bump-version.ps1 0.8.0-rc.1
```

脚本按 UTF-8 无 BOM 读写并保留原文件换行符；任一目标文件匹配数不符合断言时直接报错并退出非 0。
