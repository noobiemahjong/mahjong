# Agent Note: 局域网发现层与房间列表占位

Status: implemented — 发现报文、客户端轮次、应答服务与房间列表占位场景按 T-1 落地，接缝与未跑项写在本篇。

## Problem

局域网开局的第一个动作是「看见房间」：几台机器在同一个网段，没有中心服务器，也不能要求玩家先知道 IP。发现层要在一个 1 秒窗口内找遍本网段，把房间名、人数与版本三元组带回 UI，同时不把 TCP、座位与会话状态提前拉进来。约束有三条：`Mahjong.Session` 不引用 Godot，发现逻辑要能在纯 C# 测试里跑；报文与握手解耦，发现失败不影响直连；发现层不读会话状态，除应答抖动外不产生随机数。

## Decision

- 报文：请求固定 `MJDP` + 版本 1 + nonce u32，共 9 字节；应答 14 字段最长 569B。解析按长度全等、魔数与版本、名字长度与 UTF-8、房间码 6 字节可见 ASCII 或全 0、flags 高位为 0 逐项整帧丢弃，不做「尽量解析」；写侧同一套校验在 `Start` 入口复用（S5，CR-M2T1-02：`specs/discovery` 的「≤32B」只是包络上界）。
- 客户端一轮：`RefreshAsync` 单飞，两轮起点间隔 ≥500ms（`TimeProvider.GetElapsedTime`），内部 1 秒窗口、最多 64 帧；内部超时吞掉并返回已收结果，外部取消原样抛。每轮 `RandomNumberGenerator.GetBytes(4)` 生成 nonce，只接受本轮 nonce；去重键 `(From, nonce)`，同端点新 nonce 覆盖旧行，结果按 `EndPoint` 升序。
- 应答：`LanDiscoveryResponder` 绑 `IPAddress.Any`，一实例一房；抖动经 `Func<int> jitterMs` 注入，默认 `RandomNumberGenerator.GetInt32(0, 51)`，不引 `Random`/`IRandomSource`，不参与规则确定性。同机发现只靠 `ProbeLoopback` 并入的 `127.0.0.1` 单播，不假设 255.255.255.255 会回环（S4、S9）。
- UI：`RoomList`/`RoomRow` 场景手写在仓库内，9 / 7 节点；脚本只读 `RoomRowModel`（纯 C#，落 Session 发现目录），`CanJoin` 与 `StatusText` 的优先级都在模型里。连接按钮不实现 TCP，点击后置灰写「连接中…」并抛 `event JoinRequested(RoomCandidate, string)`，恢复交 T-2 的 `OnConnectResult(bool, string?)`（S2，CR-M2T1-01）。
- 本地内容哈希：`LanDiscoveryClient` 第三可选构造参数注入 32B；不传时首次刷新懒加载 `ContentCatalog`，加载失败抛给调用方写 `ErrorLine`，不静默放行（S20，CR-M2T1-07）。
- 测试：真实 socket 用例只在 `discovery-network` 禁并行集合；端口用「`UdpClient` 绑 0 取端口再释放」的助手，绑定重试 ≤5，不写死 47777；限速与跨轮用 `ManualTimeProvider`，等待只用 `Task.Delay(Timeout.Infinite, ct)`（S13）。
- 范围：不写 TCP/帧/握手/大厅/座位/重连/观战/`--host`/`--join`，不切 `Startup` 场景，不改 `project.godot`（S14）。

## Alternatives considered

- 把发现层放独立工程：多一个 csproj 与 AOT root，收益只是物理隔离，而 `Network/` 子树与守卫分面已经能表达边界。
- 复用 `ProtocolVersion.Value` 当报文版本：握手版本与发现报文会一起漂移，旧客户端连发现帧都解析不了；固定 1 让发现层独立演进。
- 宽松解析（按「≤32B」收、多余字节忽略）：坏帧会被当成房间，UI 出现幽灵行，还掩盖抓包与拼接错误。
- 发现轮次用 `Random` 或缓存 nonce：`Random` 会沾上规则随机源的语义，nonce 复用会让陈旧应答被当成本轮结果。
- T-1 直接接上 `NetworkLobby` 的 Welcome/Reject：会把 TCP 与握手拖进本批，超出任务表边界。
- 把 `RoomRowModel` 放 Client 并用 Godot 类型：行模型就不能在测试工程里断言 `CanJoin` 的优先级。

## Consequences

- T-2 只消费 `RoomCandidate` 全字段与 `JoinRequested`/`OnConnectResult`，不改发现内部类型；`--host`/`--join` 与两机手工链归 T-2 与 T-5。
- 不传内容哈希就懒加载，意味着 UI 必须处理 `ContentLoadException`；测试一律显式注入 32B，不读 `content/`。
- 房间码为空串表示单房；房间码的多房语义要等 T-2 的握手与 T-3 的隔离。
- 真实广播、防火墙与跨 VLAN 行为没有自动化证据，两机手工链归 T-5 §3；AOT 冒烟归 T-5 的 L3。
