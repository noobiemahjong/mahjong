# Agent Note: 统一发布流水线与服务端打包（Android + Windows Server + Docker GHCR）

Status: implemented — `.github/workflows/release-android.yml` 重构为 `.github/workflows/release.yml`，由 `prepare` 门禁驱动三个构建作业并行执行（Android APK、Windows `win-x64` 独立服务端 zip、多架构 Docker OCI 归档），全部成功后由 `publish` 统一推送 GHCR 镜像标签与 GitHub Release。

## Problem

M3 引入公网无头服务器 `Mahjong.Server` 后，原有 `.github/workflows/release-android.yml` 仅串行打包并发布 Android APK，缺少 Windows 独立服务端包与 Docker 镜像发布，也无法保证多端产物同批原子发布。

## Decision

- `Dockerfile` 的构建阶段改为 `FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build` 并配合 `ARG TARGETARCH` 执行 `dotnet restore/publish -a "$TARGETARCH"`，避免在 QEMU 仿真下运行 .NET SDK，同时产出 `linux/amd64` 与 `linux/arm64` 双架构镜像。
- `.github/workflows/release.yml` 拆分为三阶段：`prepare`（版本解析、密钥校验、全量 `dotnet build/test`）、并行构建（`build-android`、`build-windows-server`、`build-docker`）与 `publish`（仅在 `push: tags: ['v*']` 且三个构建全部成功时触发；`workflow_dispatch` 保持 dry-run 只出产物）。
- Windows 服务端使用 `win-x64` 自包含单文件发布（`PublishSingleFile=true`、`IncludeNativeLibrariesForSelfExtract=true`），打包 `Mahjong.Server.exe`、`content/*.json`、`content/tables/` 与 `start-server.bat`，在打包前运行无参冒烟断言 `M0.1 SERVER OK`。
- Docker 构建阶段输出多架构 OCI 归档 `build/docker/mahjong-server-oci.tar` 作为 workflow artifact；`publish` 阶段合并校验 `SHA256SUMS.txt` 后，通过 `skopeo copy --all` 将同一份多架构归档推送至 `ghcr.io/<owner>/mahjong-server`。正式版打 `vX.Y.Z`、`X.Y.Z` 与 `latest`；预发布版只打 `vX.Y.Z-rc.N` 与 `X.Y.Z-rc.N`，不更新 `latest`。
- `publish` 生成的 `RELEASE_NOTES.md` 统一汇总 Android APK、Windows 服务端 zip 与 GHCR 镜像标签及多架构 digest，并随 GitHub Release 上传合并后的 `SHA256SUMS.txt`。

## Alternatives considered

1. `build-docker` 直接 push 到 GHCR，不经过 `publish`：放弃，若 Android 或 Windows 打包失败，GHCR 会出现孤立标签或污染 `latest`，不符合三端全部完成后再统一发布的约束。
2. Windows 服务端采用框架依赖发布：放弃，自包含单文件解压即用，降低部署环境门槛。
3. 保留 `release-android.yml` 并另建两个独立 workflow：放弃，三个 workflow 难以统一校验与原子发版，也会重复跑 `dotnet test` 与生成不一致的 Release Notes。

## Consequences

标签发版时三类产物共享同一次 `prepare` 校验与版本号，构建并行缩短总耗时，且任意一端失败都不会产生半成品 GitHub Release 或 GHCR 标签。

`build-docker` 使用 `type=oci` artifact 在 job 间传递镜像归档，会消耗一份临时 artifact 存储配额；`publish` 安装 `skopeo` 并执行 `--all` 复制以保留多架构 manifest list。远程 GHCR 与标签发版链路待首次推送 tag 时验证。
