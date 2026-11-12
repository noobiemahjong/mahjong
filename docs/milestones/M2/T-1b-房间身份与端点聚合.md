# T-1b 房间身份与端点聚合（实施规格）

状态：见任务表
依赖：[T-1](T-1-发现.md)
对应 master：[M2](../M2-局域网.md)
验收：L1——build 0 警告 0 错误、发现过滤 43 通过、全量 1422 通过；C1–C9 全过。

## 1 依据与范围

依据：[discovery §1](../../specs/discovery.md#1-端口与报文)、[discovery §2](../../specs/discovery.md#2-发现流程)、[T-1 §1](T-1-发现.md#1-类型与接口)/[§2](T-1-发现.md#2-报文与应答布局)/[§3](T-1-发现.md#3-发现流程)/[§4](T-1-发现.md#4-房间名录与版本门控)、[T-2 §3](T-2-传输与会话宿主.md#3-握手与大厅)、CR-M2T1-08（同机多网卡同房多行）。

一个房间 = 一个 `roomId`（16B，房间实例创建时由 RNG 生成、生命周期稳定、不透明不展示）；同一房间可从本机多个网卡或地址被看见，那些地址只是加入时的候选端点，不构成第二个房间。聚合在 Session 侧一轮内完成，UI 一行/房，玩家不再选端点。

范围：报文 v2（`roomId` 字段、585 上界、v1 拒收）、`IRoomAdvertisement.RoomId`、`RoomCandidate.RoomId`/`EndPoints`、客户端按 `roomId` 聚合、行键与最近连接、T-2 消费口径。不改握手/TCP/会话/UI 布局，不引入房间码展示，不做端点并发竞速。

## 2 判据 C1–C9

判据口径见 [T-1 §7](T-1-发现.md#7-判据与实施前置)；本篇给实现锚点，C9 为本批新增。

| 判据 | 实现锚点 |
|---|---|
| C1 | `IRoomAdvertisement.cs` 的 13 个 `get;`，成员集合含 `RoomId`（16B） |
| C2 | `DiscoveryMessage.Version = 2`、`ResponseTailLength = 64`（roomId 尾段 +46、16B）；[discovery §1](../../specs/discovery.md#1-端口与报文) 15 字段 |
| C3 | `DiscoveryLimits.MaxDatagramBytes = 1024`、`MaxResponseBytes = 585`；`MinimalResponseLength` = 75 |
| C4 | `DiscoveryNonceDedupTests.DedupesByNonce`、`DiscoveryTimeoutTests.ReturnsEmptyOnTimeout`、`DiscoveryRateLimitTests.RateLimitsRounds`（注入 `ManualTimeProvider`、无 sleep） |
| C5 | `DiscoveryVersionGateTests` 三原因键各 1 例 + `RejectsContentHashDifferingInLastByte` |
| C6 | `LanDiscoveryResponder` 构造 2 必填 + `Func<int> jitterMs`；`DiscoveryMultiRoomTests` 两 responder 端口不同 |
| C7 | `RoomList.tscn` 9 节点、`RoomRow.tscn` 7 节点；`UiFont.Apply(this)` 1 处；无 `.ttf`/`.tres`/写死颜色 |
| C8 | `Session/Network/Discovery/*Tests.cs` == 8，每文件 ≥1 `[Fact]`；`ManualTimeProvider.cs` 不计 |
| C9 | `DiscoveryNonceDedupTests.AggregatesSameRoomEndPoints`（同 roomId 两端点 → 1 候选、`EndPoints` 升序、主端点 = 首个、首帧字段不被覆盖）、`SeparatesDifferentRoomIds`、`ReplacesSnapshotAcrossRounds`、`DiscoveryMultiRoomTests.AggregatesSameRoomAcrossLocalInterfaces`；实现锚点 `LanDiscoveryClient.RoomIdKey`/`RoomEntry.ToCandidate`、`RoomList.RoomRowKey` |

- C9 另含两项结构断言：候选列表按主端点升序且主端点 = `EndPoints[0]`；行键为 `roomId` 16 字节内容键，主端点跨轮变化不产生重复行（无 16B 回退主端点）。
- 报文侧 C2/C3 的两个常量由 `ResponseTailLength` 单一来源推导（`MinimalResponseLength`、`MaxResponseBytes`），测试不另立长度字面量。

## 3 实施记录

日期：2026-11-12。强度 L1（`dotnet build -warnaserror` + 全量单测 + 发现过滤）+ L2（doc-gate）。

实际改动（文件级）：

- `src/Mahjong.Session/Network/Discovery/IRoomAdvertisement.cs`：加 `ReadOnlyMemory<byte> RoomId { get; }`，属性 12→13；写入应答要求恰 16B。
- `src/Mahjong.Session/Network/Discovery/RoomCandidate.cs`：主构造 16 参数不变，新增 init-only `RoomId`（默认 `default`）与 `EndPoints`（默认空数组）；解析路径必须设置，`EndPoint` = `EndPoints[0]`。
- `src/Mahjong.Session/Network/Discovery/DiscoveryMessage.cs`：`Version` 1→2、`RoomIdLength = 16`、`ResponseTailLength` 48→64；编码 contentHash→roomId→tickRate→flags；解析写候选 `{ RoomId, EndPoints = [来源端点] }`；`ValidateAdvertisement` 在 contentHash 之后校验 `RoomId` 恰 16B（`ArgumentException`）；请求/应答版本不符（含 v1）整帧丢弃。
- `src/Mahjong.Session/Network/Discovery/DiscoveryLimits.cs`：`MaxResponseBytes` 569→585（含 `roomId` 16），`MaxDatagramBytes` 1024 不变。
- `src/Mahjong.Session/Network/Discovery/LanDiscoveryClient.cs`：一轮内 `Dictionary<RoomIdKey, RoomEntry>`（16B 内容键）；同房同端点同 nonce 丢弃、新端点追加、字段取首帧；`ToCandidate` 去重升序、主端点 = `EndPoints[0]`；快照单次 `Array.AsReadOnly` 整体替换。
- `src/Mahjong.Session/Network/Discovery/LanDiscoveryResponder.cs`：零改动（`Start`/编码路径复用写侧校验，异常原样抛）。
- `src/Mahjong.Client/Network/RoomList.cs`：`_rows` 键改 `RoomRowKey`（`BinaryPrimitives` 读 16B 内容键，无 16B 回退主端点），`MergeRows`/过期集合同步；`CreateManualCandidate` 设 16B RNG 与单端点；行布局与节点表不动。
- 测试（`src/Mahjong.Tests/Session/Network/Discovery/`，8 文件 43 例）：`ManualTimeProvider.cs` 的 `TestAdvertisement` 补 `RoomId` 与 `CreateRoomId(byte)`；v2 金标/长度/585/75/roomId 偏移；v1 拒收；同房聚合、异房分离、快照替换、同机多网卡、写侧 roomId 三拒。
- 文档与登记：`docs/specs/discovery.md` v2、[T-1](T-1-发现.md) 页 `§1/§2/§3/§4/§6/§7` 与「T-1b 修订」、本篇、[M2 任务表](../M2-局域网.md#3-任务)、[T-2](T-2-传输与会话宿主.md) §3/§8/§9、两篇 Note、变异台账 ML-197…ML-205、预算 json 与 baseline。

验证（真跑）：

| 命令 | 退出码 | 计数 |
|---|---|---|
| `dotnet build Mahjong.sln -warnaserror -v q --nologo` | 0 | 0 警告 / 0 错误 |
| `dotnet test src/Mahjong.Tests --filter "FullyQualifiedName~Discovery" --nologo` | 0 | 43 通过 / 0 失败 |
| `dotnet test Mahjong.sln --nologo` | 0 | 1422 通过 / 0 失败 |
| `pwsh -File .agent-work/m2t1b/check-U1.ps1` | 0 | 22 PASS |
| `pwsh -File .agent-work/m2t1b/check-U2.ps1` | 0 | 38 PASS |
| `pwsh -File .agent-work/m2t1b/check-U3.ps1` | 0 | 54 PASS |
| `pwsh -File tools/doc-gate/doc-gate.ps1 -Fail` | 0 | 163 files / 0 errors / 24 warnings |

与规格的差异：

- 报文 v1→v2 不兼容，预发布直接替代、不做兼容解析（CR-M2T1B-02）；`ProtocolVersion.Value` 与握手不动。
- `RoomCandidate` 用 init-only 新属性而非主构造参数，构造点零破坏；`EndPoints` 非空由解析路径保证，手动候选由 `CreateManualCandidate` 构造，T-2 对空集合回退 `EndPoint`。
- 聚合键用 16B 内容（`ulong`×2 + `IEquatable`/`HashCode.Combine`），不用 `ReadOnlyMemory` 引用或端点值；行键在 Client 独立实现同口径（Client 不引用 Session 私有类型）。
- 行键改 `roomId` 属 U2 追加轮：`MergeRows` 按主端点命中时，多网卡排序或端点掉线会让同房短暂两行，旧行要等 10s 过期；改后主端点跨轮变化命中同一行。
- `RoomId.Length != 16` 的帧在客户端整帧丢弃；解析侧 16B 由尾段全等唯一保证，测试以尾段截断覆盖。
- T-2 消费按 `EndPoints` 顺序尝试（单端点 2s、总 5s、首个 `Welcome` 即定），只在 T-2 页引用处同步（CR-M2T1B-01）。

遗留与承接：

- T-2 实装端点顺序尝试与首个 `Welcome` 判定；T-3 若需重连端点回退，直接用 `EndPoints`。
- 未跑（保持未跑）：AOT 冒烟（L3 归 T-5）、变异矩阵（ML-197…ML-205 只登记）。
- 未覆盖：全 0 `roomId` 的专项用例（实现允许，仅用默认值与区分值）；真实双网卡多端点路径由内存聚合用例确定性覆盖，真实 socket 只断言「1 候选且端点数按环境」。
