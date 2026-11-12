# Agent Note: Session 依赖守卫按目录分面

Status: implemented — 引用集放行三项 `System.Net.*`，源码 token 对 `Network/` 豁免、`Thread.Sleep` 与 `Random.Shared` 全目录禁，自检样本随之翻面。

## Problem

`Mahjong.Session` 的守卫原本把 `System.Net.*` 整表禁用，用来保证会话层不偷偷做网络 IO。发现层落进 `Network/` 后需要 `System.Net.Sockets`、`System.Net.Primitives`（`IPEndPoint`）与 `System.Net.NetworkInformation`（网卡枚举），整表禁会把每个新文件判红；反过来若直接删掉 `System.Net` 条目，会话逻辑文件也能随便发 HTTP、开 socket。

## Decision

- 引用集（`IsForbiddenReferenceName`）：放行 `System.Net.Sockets`、`System.Net.Primitives`、`System.Net.NetworkInformation` 三项；仍禁 `System.Net.Http`、其它 `System.Net.*`（如 `System.Net.NameResolution`）、Godot*、`Mahjong.Client`/`Mahjong.Server`（D-M2-03、S1）。
- 源码 token：路径含 `/Network/` 的文件豁免 12 个 token（`System.Net`、`Socket`、`System.IO`、`Thread`、`Task.Delay`、`Task.Run`、`lock`、`DateTime.Now`、`DateTime.UtcNow`、`DateTimeOffset`、`Stopwatch`、`Environment.TickCount`）；`Thread.Sleep` 与 `Random.Shared` 先于豁免判定、全目录禁；不含 `/Network/` 的逻辑文件零豁免（S18）。
- 自检：4 个 Fact 的条目数不变，样本按新分面更新——`System.Net.Primitives` 由 `True` 翻为 `False`，补 `System.Net.Sockets` 与 `System.Net.NetworkInformation` 的 `False`，以及 `System.Net.Http`、`System.Net.NameResolution` 的 `True`；另加「豁免命中」与「逻辑文件仍命中」正负样例（CR-M2T1-05）。

## Alternatives considered

- 发现层独立工程：能保住整表禁，但要新 csproj、AOT root 与一条新依赖边；`Network/` 的目录边界已在 D-M2-02 定好，重复隔离没有额外收益。
- 给 Session 全量放行 `System.Net.*`：会话逻辑文件就能开 HTTP 与 socket，守卫从「拦」退化成「提示」。
- 对 `/Network/` 整目录不过 token 扫描：`Thread.Sleep`、`Task.Run` 这类 token 也一起漏；现在的做法只豁免 12 项，且先判全局禁。
- 用条件编译或 `InternalsVisibleTo` 绕开扫描：守卫测的是产物里的真实引用，绕开等于没有守卫。
- 只改断言不改实现（保留 `System.Net.Primitives` 为禁）：发现层编译不过，等于把红转给下游单元。

## Consequences

- 豁免表是精确 token 匹配，不是子串匹配；新增网络 token 必须同批改守卫、`check-U2.ps1` A8（12 项豁免、2 项全局禁）与自检样本，否则脚本与实现漂移。
- 逻辑文件零豁免仍是硬线：发现之外的 Session 代码不能因这次放行获得网络、IO 或时钟能力。
- 守卫从「目录无关」变成「目录相关」，评审要同时看引用集与路径分面；`src/AGENTS.md` 的 token 清单与本篇保持一致。
