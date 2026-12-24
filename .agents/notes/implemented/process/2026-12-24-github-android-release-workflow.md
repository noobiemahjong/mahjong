# Agent Note: GitHub Actions 标签触发 Android Release APK 发布流水线

Status: implemented — 新增 `.github/workflows/release-android.yml`，通过 `v*` tag push 自动测试、按语义化标签注入版本号、使用仓库 Actions secrets 签名并发布 Android arm64-v8a Release APK。

## Problem

项目 Android APK 此前仅在本机通过私有脚本导出，缺少可重复的云端构建与发布路径。发版时手动修改 `project.godot` 与 `export_presets.cfg` 中的版本号容易遗漏或与 Git tag 脱节，也缺乏统一校验与 Release 产物归档。

## Decision

在 `.github/workflows/release-android.yml` 中建立 `ubuntu-latest` 发版流水线，以 `push.tags: ['v*']` 触发正式/预发布发版，同时保留 `workflow_dispatch`（仅上传 Actions Artifact、不创建 Release）供试跑。

版本号解析规则固定为：从 tag 去掉前导 `v` 得到 `version_name`（要求满足 `major.minor.patch[-prerelease]` 且 `minor`/`patch < 100`）；`version_code` 编码为 `major * 1000000 + minor * 10000 + patch * 100 + pre_num`（正式版 `pre_num=99`，预发布取末尾整数并限制在 `0..98`，无数字后缀时回退为 `1`），使同版本的预发布与正式版严格递增。

打包前先跑一次 `dotnet restore`、`dotnet build -c Release -warnaserror` 与 `dotnet test --no-build -c Release` 作为最低质量闸门。随后安装 JDK 17、Android SDK 36 / build-tools 36.1.0 / NDK 27.2.12479018，并缓存下载 Godot 4.7.2 mono Linux 编辑器与导出模板，按与 [Android Gradle 导出与包内内容解包](../architecture/2026-11-30-android-gradle-export-and-content-unpack.md) 一致的布局准备 `src/Mahjong.Client/android/` 与 `~/.config/godot/editor_settings-4.7.tres`。

内容同步使用 `rsync` 将 `content/{tables,art,fonts,audio}` 与顶层 `content/*.json` 镜像到 `src/Mahjong.Client/content/`，且置于 `dotnet test` 之前，以满足 `ClientAssetManifestTests.ClientContentRulesAndManifest_MatchRootContent` 在干净检出目录上的校验；随后在导出前用 Python 原地写入本次构建的 `project.godot`（`config/version`）与 `export_presets.cfg`（`version/name`、`version/code`），不回写仓库提交。

签名凭据通过 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_ALIAS`、`ANDROID_KEYSTORE_PASSWORD` 三个 GitHub Actions secrets 注入；运行期解码至 `${RUNNER_TEMP}/mahjong-release.keystore`，通过 `GODOT_ANDROID_KEYSTORE_RELEASE_*` 传递给 Godot `--export-release "Android"`，导出后用 `apksigner verify` 校验签名并生成 `SHA256SUMS.txt`，`if: always()` 步骤负责清理临时 keystore 文件。

产物命名固定为 `Mahjong-<tag>-android-arm64.apk` 并附带 `SHA256SUMS.txt`；流水线检出完整历史（`fetch-depth: 0`），按上个 `v*` 标签到当前提交的 Conventional Commits 分类生成 `build/android/RELEASE_NOTES.md`（含安装包元数据表、SHA-256、安装说明、更新内容与构建环境），由 `softprops/action-gh-release@v2` 通过 `body_path` 写入 Release 正文，tag 包含 `-` 时自动标记为 Pre-release。

## Alternatives considered

1. 使用 `windows-latest` 运行发版流水线：放弃，Windows runner 计费权重为 Linux 的 2 倍，Android SDK/NDK 与 `linux-bionic-arm64` 工具链在 `ubuntu-latest` 上更简洁且成本更低。
2. 用 `github.run_number` 作为 `version_code`：放弃，重跑旧 tag 或手动 `workflow_dispatch` 会扰乱版本号单调关系，语义化编码可保证同版本预发布升级到正式版顺序稳定。
3. 每次发版前提交改动 `project.godot` 与 `export_presets.cfg`：放弃，CI 按 tag 在构建副本注入版本号可避免为发版制造额外提交，且不会与开发分支冲突。
4. 在 workflow 中跳过单元测试或全量复跑 `ci.yml`：放弃，跳过测试会在红灯提交上产出坏包，而 doc-gate 与 commit-msg hook 测试已由 `ci.yml` 覆盖，发版前跑 `dotnet test` 在质量与速度间更平衡。

## Consequences

推送 `vX.Y.Z` 或 `vX.Y.Z-rc.N` 标签即可自动产出签名一致的 Android arm64-v8a Release APK、校验和与 Release Notes，无需本机环境介入。

仓库维护者需在 GitHub 仓库的 Actions secrets 中预先配置 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_ALIAS` 与 `ANDROID_KEYSTORE_PASSWORD`，并确保标签遵循 `minor`/`patch < 100` 且预发布数字后缀在 `0..98` 内。

由于 `godot-4.7.2-stable-mono` 下载缓存命中与否会影响耗时，首次运行会下载并解压 Godot 4.7.2 mono 与导出模板；工作区内的 `src/Mahjong.Client/android/` 与 `content/` 继续保持由 `.gitignore` 忽略。
