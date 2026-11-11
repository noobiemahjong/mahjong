# Agent Note: NU1903（CVE-2026-111497）与 ILCompiler 版本固定

Status: implemented — Mahjong.Client 显式引用 Microsoft.DotNet.ILCompiler 10.0.14（厂商修复版），裸 `dotnet build Mahjong.sln -warnaserror` 恢复 exit 0。

## Problem

本机 .NET SDK 10.0.401 的 NuGet 审计在 2026-11-09 起把 `Microsoft.DotNet.ILCompiler 10.0.12` 判为 `NU1903`（high，GHSA-p3jp-9v83-76w9 / CVE-2026-111497：.NET Brotli 解码越界写）。该包由 `PublishAot` 经 SDK 隐式注入，版本随 SDK 走；`Directory.Build.props` 的 `TreatWarningsAsErrors=true` 把审计告警提升为 error，于是 `dotnet build Mahjong.sln -warnaserror` 在 **restore 阶段**就失败，本地 L1 门禁与所有后续提交被堵。

受影响的只是 AOT 工具链包；本仓产品代码不使用 Brotli、不做 HTTP 解压，实际暴露面为零，但审计是机械判定，门禁不因「实际不可达」自动放过。

## Decision

`src/Mahjong.Client/Mahjong.Client.csproj` 增加一条显式包引用，把 ILC 固定到厂商列出的修复版：

```xml
<ItemGroup>
  <PackageReference Include="Microsoft.DotNet.ILCompiler" Version="10.0.14" />
</ItemGroup>
```

- 10.0.14 是 GHSA-p3jp-9v83-76w9 在 .NET 10 的 patched version（OSV：`>= 10.0.0,y < 10.0.14`）；NuGet 上 10.0.13/10.0.14 均已发布。
- 用 `Include` 而非 `Update`：实测 `PackageReference Update="Microsoft.DotNet.ILCompiler"` 不生效（restore 仍解析到 SDK 的 10.0.12 → 依旧 NU1903），因为 SDK 的隐式引用在版本解析后覆盖；显式 `Include` 才能让 SDK 采用该版本。实测 `dotnet list package` 解析为 10.0.14、`dotnet build -warnaserror --no-incremental` 0 警告 0 错误。
- 副作用边界：AOT 产物由 ILC 生成，改 ILC 版本属于**工具链变更**；本批只证明「能构建、单测绿」，**AOT 导出与独立 exe 冒烟须在 M1 T-4 复跑**（T-4 §3 的 L3 门禁）。若 T-4 发现 10.0.14 与 SDK 的 runtime pack 不匹配导致 AOT 失败，回退路径 = 撤销该 pin、改用 `NuGetAuditSuppress` 精确抑制该 GHSA 并登记承接（不静默、不 `-p:NuGetAudit=false` 长期放行）。

## Alternatives considered

- **升级 SDK 到内含 10.0.14 的 band**：最干净，但 SDK 是机器级安装且 `global.json` 锁定 10.0.401；改 SDK 版本超出仓库可控范围，且会牵动 CI 镜像与 AOT 模板。
- **`NuGetAuditSuppress` 抑制该 GHSA**：一行搞定且不动依赖，但厂商已发布修复版时抑制真实高危告警，等于把问题留给下一个人；列为 AOT 失败时的回退，不作为首选。
- **门禁命令统一加 `-p:NuGetAudit=false`**：不动仓库，但门禁口径漂移——同一命令在 CI 与本地结论不同，且会同时放过未来的其它审计告警。
- **`PackageReference Update`**：见 Decision，实测不生效。

## Consequences

- **本决策已回退**（2026-11-11）：10.0.14 与 SDK 10.0.401 的 NativeAOT runtime pack 不匹配导致 AOT 发布失败，pin 已撤销、改用 `NuGetAuditSuppress` 精确抑制 GHSA-p3jp-9v83-76w9，见 [2026-11-11-aot-runtime-pack-fallback](2026-11-11-aot-runtime-pack-fallback.md)。
- 裸命令 `dotnet build Mahjong.sln -warnaserror` 恢复 exit 0 / 0 警告 / 0 错误；`dotnet test --filter "FullyQualifiedName~Session.Replay"` 117 通过 / 0 失败。
- 依赖清单里出现显式 ILC 版本：后续升级 SDK 时需复核该 pin 是否仍必要（SDK 自带版本 ≥10.0.14 时删除该条并在此 Note 更新）。
- **承接**：M1 T-4 的 AOT 导出与 `tools/aot-smoke` 必须在本 pin 生效后重跑并记录结果；失败则按回退路径处置。
- 该 pin 作为 M1 T-3 提交的「少了它就过不了门禁」配套，与该批功能改动同一个提交；提交体与本文都写明它与 T-3 实现无关，AOT 复验归 T-4。
