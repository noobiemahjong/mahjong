# Agent Note: 加入端点按 IP + GamePort 换算，不进发现层

Status: implemented — `RoomJoinClient.ResolveJoinEndPoints` 用来源端点 IP + `candidate.GamePort`（0 回退端点端口）产出 TCP 目标，换算后按 `IPEndPoint` 去重保序；发现层端点语义未改。

## Problem

房间列表的候选来自发现应答：`RoomCandidate.EndPoints` 是「应答从哪些本机端点收到」，端口是**发现端口**（47777 一类），不是对局端口。`RoomJoinClient` 曾直接拿 `EndPoints` 建 TCP，列表行点「加入」/「观战」就把 SYN 打到发现端口，必然连不上；同一条加入路径在手动 IP 与房主自加入下正常（那两类候选的端点端口本就是对局端口），缺陷只在列表加入这一条被 UI 路径暴露。

## Decision

`JoinAsync` 的唯一端点来源是 `ResolveJoinEndPoints(candidate)`：每个来源端点取 `source.Address` + `candidate.GamePort`（`GamePort == 0` 回退端点自身端口），空 `EndPoints` 回退 `candidate.EndPoint` 同法换算；换算结果按 `IPEndPoint` 去重并保序，`AttemptAsync` 的 `ConnectAsync` 只用这份清单。`EndPoints` 保持「发现来源」语义，`RoomCandidate`/`DiscoveryMessage`/`LanDiscoveryClient` 不改。

## Alternatives considered

- **发现层把应答端口改成 GamePort**：看似最省事，但发现应答是单播复探的锚点——客户端按「应答来源地址」判定同机/多网卡候选并据此复探，端口一改连自己的应答都收不到，且「来源端点」语义要重定义。
- **给 `RoomCandidate` 加 `JoinEndPoint` 字段**：多一个必须由发现/手动/本地三处同时填的字段，任一处漏填即静默回到错端口；集中在纯函数里才判得死。
- **按纯 IP 去重（不管端口）**：`GamePort=0` 分支会把同 IP 不同端点并成一次尝试，既有「2s/端点、5s 总预算」用例语义随之改变；取完整 `IPEndPoint`，`Attempts` 只在同址时才变小。
- **只改调用方 `NetworkLobby.JoinCandidateAsync` 传换算后端点**：`RoomJoinClient` 仍可被打到错端口，第二调用方出现即复发。

## Consequences

- `Attempts` 可小于 `EndPoints.Count`（同地址合并），按「端点数 = 尝试数」写的断言会踩坑；[T-2 §3](../../../../docs/milestones/M2/T-2-传输与会话宿主.md) 加入路径已写明。
- 端口口径一处：`GamePort != 0` 时目标恒为该端口，与手动 IP/房主自加入（`GamePort` 等于端点端口、换算为恒等）一致；T-3 重连与 T-4 观战走同一加入路径，同批受益。
- 守卫：`check-U-T2r1.ps1` 断言换算公式、回退唯一一处、去重与建连目标，`NetworkLobby.cs` 只作「未改」断言；真实多网卡与 `GamePort=0` 的网络面只有注入传输的结构级覆盖。
