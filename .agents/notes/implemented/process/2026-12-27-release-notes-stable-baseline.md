# Agent Note: 正式版 Release Notes 按上一个正式版标签计算变更范围

Status: implemented — `.github/workflows/release.yml` 的 `Generate release notes` 步骤按发布类型区分基准标签：正式版仅回溯至上一个正式版标签，预发布版仍回溯至上一个任意 `v*` 标签。

## Problem

在 [统一发布流水线与服务端打包](2026-12-25-unified-release-pipeline-and-server-packaging.md) 落地后，`Generate release notes` 步骤通过 `git tag --list "v*" --sort=-creatordate` 取最近一个 `v*` 标签作为对比基准。正式版发布前通常会经过若干 `-rc` 预发布标签，导致正式版 Release Notes（例如 `v0.6.0`）仅对比到紧邻的 `v0.6.0-rc.2`，正文只剩下版本号递增提交而丢失实质更新内容；同时未限制 `--merged HEAD` 与语义化大小比较，在多分支或重跑旧标签场景下存在选错基准的风险。

## Decision

在 `.github/workflows/release.yml` 的 `Generate release notes` 步骤中传入 `IS_PRERELEASE: ${{ needs.prepare.outputs.is_prerelease }}`，并改用内嵌 Python 的语义化版本解析器选择 `prev_tag`。

- 仅从 `git tag --merged HEAD --list "v*" --sort=-creatordate` 返回的当前提交祖先标签中挑选候选，跳过当前 `tag_name` 与非 `vX.Y.Z[-prerelease]` 格式标签，且要求候选版本严格小于当前版本（预发布段按数字/非数字分词比较，避免依赖 Git 的 `versionsort.suffix` 配置）。
- 正式版（`IS_PRERELEASE=false`）仅保留无预发布段的正式版标签，按语义化版本号降序取第一个作为 `prev_tag`（如 `v0.6.0` 对标 `v0.5.10`）；若不存在更早正式版标签则回退至最近 30 条非合并提交。
- 预发布版（`IS_PRERELEASE=true`）保留所有合法语义化 `v*` 标签，按语义化版本号降序取第一个作为 `prev_tag`（如 `v0.6.0-rc.2` 对标 `v0.6.0-rc.1`）。
- 保留区间内全部非合并提交（不过滤 `chore: bump version` 提交），并在 `## 更新内容` 标题下显式写入 `> 变更范围：自 \`<prev_tag>\` 至 \`<tag_name>\``。

## Alternatives considered

1. 统一按最近任意 `v*` 标签计算：放弃，正式版用户关注相对上一个正式版的完整变化，仅对比最后一个 RC 会丢失全部特性与修复记录。
2. 启用 GitHub 自带 `generate_release_notes: true`：放弃，仓库正文已固定包含产物表、校验和、使用说明、GHCR 镜像 digest 与中文分类分组，切回自动生成会破坏统一模板且无法按本项目规则区分正式版与预发布版基准。
3. 过滤 `chore: bump version` 提交：放弃，部分发版提交会一并携带实际改动（如 `d5ac734 chore: bump version to 0.5.10 and expose healthz`），直接按前缀过滤会隐藏真实变更。

## Consequences

正式版 Release Notes 完整汇总自上一个正式版以来的所有非合并提交，预发布版继续展示相邻预发布标签间的增量变化，并明确标注变更范围。跨多个 RC 的正式版日志会保留中间的版本号递增提交。

由于改为 `--merged HEAD` 与语义化版本比较，未合入当前提交的其他分支标签或更高版本标签不会干扰 `prev_tag` 选择。
