# Agent Note: AOT 工具链回退到 SDK 自带 ILC（撤销 10.0.14 pin）

Status: implemented — 撤销 ILCompiler 10.0.14 显式引用，改用 NuGetAuditSuppress 精确抑制 GHSA-p3jp-9v83-76w9，AOT 发布恢复。

## Problem

SDK 10.0.401 的 NativeAOT 发布只解析自带的 10.0.12 工具链与配套 runtime pack。为压掉 NU1903 而把 `Microsoft.DotNet.ILCompiler` 显式 pin 到 10.0.14 后，restore 只解析出 ILC 包、配套 `Microsoft.NETCore.App.Runtime.NativeAOT.win-x64` 与 `runtime.win-x64.microsoft.dotnet.ilcompiler` 条目消失，`dotnet publish -c ExportRelease -r win-x64` 在 `Microsoft.NETCore.Native.Publish.targets` 报 `The PrivateSdkAssemblies ItemGroup is required for _ComputeAssembliesToCompileToNative`，Godot 导出（`tools/aot-smoke` step 2）随之失败，M1 T-4 的 L3 门禁被堵。

## Decision

- 撤销 `src/Mahjong.Client/Mahjong.Client.csproj` 里的 `PackageReference Microsoft.DotNet.ILCompiler 10.0.14`，工具链回到 SDK 自带的 10.0.12。
- 用精确抑制代替版本固定：`<NuGetAuditSuppress Include="https://github.com/advisories/GHSA-p3jp-9v83-76w9" />`，只压这一条 advisory，不改变其它审计行为。
- 不改 SDK band、不改 `global.json`、不给门禁命令加 `-p:NuGetAudit=false`（后者会让本地与 CI 的门禁口径漂移）。
- 承接：SDK 自带 ILC ≥ 10.0.14 时删除该抑制条目，并在本 Note 更新。

## Alternatives considered

- **升级到内含 10.0.14 的 SDK band**：最干净，但 SDK 是机器级安装、`global.json` 锁定 10.0.401，且牵动 CI 镜像与 AOT 导出模板；超出仓库可控范围。
- **保留 pin、接受 AOT 失败**：等于让 L3 门禁长期红，不可接受。
- **`-p:NuGetAudit=false` 长期放行**：会同时放过未来其它审计告警，且同一命令在 CI 与本地结论不同。
- **`PackageReference Update` 覆盖版本**：实测不生效（SDK 隐式引用在版本解析后覆盖），见 [pin Note](2026-11-09-nu1903-ilcompiler-pin.md)。

## Consequences

- `dotnet build Mahjong.sln -warnaserror` 恢复 exit 0 / 0 警告 / 0 错误；AOT 导出与 `tools/aot-smoke` 可继续跑。
- 残余风险：AOT 产物仍由受 CVE-2026-111497 影响的 ILC 10.0.12 生成；本仓不引用 Brotli、不做 HTTP 解压，暴露面为零，但审计项由抑制条目承担，升级 SDK 后必须移除。
- 原决策 Note [2026-11-09-nu1903-ilcompiler-pin.md](2026-11-09-nu1903-ilcompiler-pin.md) 保留为历史记录，其「pin」做法由本文回退；两篇互相链接，重提时先读本文。
