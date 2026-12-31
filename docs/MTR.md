# NavexBridge（MTR）

这是面向 Navex 的独立兼容插件。DLL 文件名、显示名和内部名都使用 `MappingTheRealm`，作者为 FirstMelody。只依赖 MTR 接口的插件不需要加载旧桥。只依赖 vnavmesh 的插件继续使用旧桥。

## 插件怎样判断 MTR 存在

以下记录对应 2026 年 12 月 31 日检查的版本。启用插件、IPC 可调用、玩家可操作和网格就绪是四种不同状态。

| 调用方 | 检查方式 |
| --- | --- |
| [vnavmesh 的停用提示](https://github.com/awgil/ffxiv_navmesh/blob/3db649f435de33443e37c7c06fd0c7cd0d8d42af/vnavmesh/DeprecationWindow.cs#L19-L32) | 枚举已安装插件，匹配 `InternalName == "MappingTheRealm"`，启动检查不要求已加载。 |
| [Questionable v16.1.0.11 设置页](https://github.com/PunishXIV/Questionable/blob/v16.1.0.11/Questionable/Windows/ConfigComponents/PluginConfigComponent.cs#L609-L627) | 在必需插件列表中登记 MTR，按内部名忽略大小写查找，默认要求已加载。 |
| [Questionable 的通用加载检查](https://github.com/PunishXIV/Questionable/blob/v16.1.0.11/Questionable/External/Ipc.cs#L9-L15) 和 [MTR 运行时检查](https://github.com/PunishXIV/Questionable/blob/v16.1.0.11/Questionable/External/MappingTheRealmIpc.cs#L57-L65) | 通用检查精确匹配内部名和 `IsLoaded`。MTR 检查要求 `IsReady` 能返回布尔值，过图时返回 `false` 仍表示接口存在。若 `ApiVersion` 有响应而 `IsReady` 不可调用，会被判为旧版。 |
| [ECommons.IPC](https://github.com/NightmareXIV/ECommons.IPC/blob/3bb5555cfef8b84167f2a657693c6e03160bcd03/ECommons.IPC/Subscribers/IPCBase.cs#L14-L22) | 精确比对内部名并检查 `IsLoaded`。 |
| [Saucy](https://github.com/PunishXIV/Saucy/blob/4f5cc6ab5212f61755fd6e406f27723a5fc267d4/Saucy/IPC/MappingTheRealm.cs#L61-L67) | 要求订阅已初始化，并排除已加载且版本低于 `2.0.0.0` 的同名插件。 |
| [MTR 客户端](https://github.com/PunishXIV/MappingTheRealm/blob/2.0.0.7/IPC/MappingTheRealmIpc.cs) 和 [Artisan](https://github.com/PunishXIV/Artisan/blob/16f788838e23cd4104c67d4f04f5d68a910dfcd6/Artisan/IPC/Navigation.cs#L27-L42) | 客户端通过 `MappingTheRealm.ApiVersion` 的 `HasFunction` 判断可用。Artisan 还检查集成开关和 API 版本至少为 1。 |
| [Pandora’s Box 的收藏品指令](https://github.com/PunishXIV/PandorasBox/blob/58a49ad5bf19102fecf745b584dad078d84145c1/PandorasBox/Features/Commands/TradeCollectablesCommand.cs#L95) | 同时要求 `IsAvailable` 和 `IsReady` 返回真。 |
| [ChilledLeves](https://github.com/LeontopodiumNivale14/ChilledLeves/blob/5719ff9fab2630ab85189fb6af015b1dff74928a/ChilledLeves/Scheduler/Tasks/Task_MappingTheRealm.cs#L18) | 用 [DalamudReflector](https://github.com/LeontopodiumNivale14/ChilledLeves/blob/5719ff9fab2630ab85189fb6af015b1dff74928a/ChilledLeves/Utilities/Utility/Utils_Game.cs#L114) 找到实例，再检查 [API 版本](https://github.com/LeontopodiumNivale14/ChilledLeves/blob/5719ff9fab2630ab85189fb6af015b1dff74928a/ChilledLeves/IPC/MappingTheRealmIPC.cs#L123-L130)。 |
| [AutoDuty](https://github.com/erdelf/AutoDuty/blob/4133c7a9b6bc7727bda1d5b1657f1026da9af561/AutoDuty/IPC/IPCSubscriber.cs#L242-L246) | 仍查 `vnavmesh.Nav.IsReady` 的 `HasFunction`，需要旧桥。 |
| [国服 Questionable v15.756.3.6412](https://github.com/QianChangUwU/Questionable/blob/v15.756.3.6412/Questionable/External/NavmeshIpc.cs#L17-L20) | 按配置选择 Navex 或 vnavmesh，直接使用 Navex 时可以不装桥。 |

MTR 桥使用独立的插件版本序列，起始为 `2.0.0.0`。IPC 的 `ApiVersion` 跟随 [MTR 2.0.0.7 的注册值](https://github.com/PunishXIV/MappingTheRealm/blob/2.0.0.7/MappingTheRealm/Travel/TravelHost.Endpoints.cs#L55-L59)，返回 `1`。原版 MTR 有自己的[旧接口兼容层](https://github.com/PunishXIV/MappingTheRealm/blob/2.0.0.7/MappingTheRealm/Compatibility/LegacyNavigationIpc.cs#L56-L76)。本桥把旧接口留给独立的 vnavmesh 桥，不抢占已有注册。

## 已支持的 IPC

下表省略 `MappingTheRealm.` 前缀。每一项都在离线测试中调用过。接口签名匹配不能保证每条游戏路线都能完成。

| 用途 | 接口 |
| --- | --- |
| 版本与状态 | `ApiVersion`、`IsReady`、`GetMeshStatus`、`IsMoving`、`IsPathfinding`、`IsPathing`、`IsPathingForCaller`、`GetNavigationStatus`、`GetLastRouteFailure` |
| 网格与空间查询 | `CanFly`、`IsLandable`、`GetJumpsEnabled`、`BuildZone`、`BuildJumps`、`GetMapFlagPosition`、`GetNearestPointOnMesh`、`GetFloor` |
| 路线查询 | `CalculatePath`、`CalculateWalkingPath`、`GetPathDistance`、`CanReach`、`FindClosestDestination` |
| 移动和跟随 | `MoveTo`、`MoveToWithOptions`、`MoveAlongPath`、`FollowObject`、`FollowNpc`、`Stop`、`StopAsync` |
| 旅行 | `PathTo`、`PathToArea`、`PathToTerritory`、`PathToAllowPartial`、`PathToMapFlag`、`TravelToVesperBay` |
| 交互目标 | `PathToInteractable`、`PathToInteractableById`、`PathToAnyInteractable`、`PathToNearestInteractable`、`PathToNearestEnpc`、`PathToEnpc`、`PathToNearestEobj`、`PathToNearestMender` |
| 数据与选项 | `GetUnlocks`、`GetObjectLocations`、`GetMenders`、`GetMovementPolicy`、`GetTravelSettings`、`GetProfiles` |

## 行为边界

- 主线程处理移动、交互判定、传送和取消。每条请求归属于 Dalamud IPC 的来源插件。支持 `QueueIfBusy`、`ReplaceOwnRoute`，插件调用 `Stop` 或 `StopAsync` 只取消自己的路线。手动执行 `/navexmtr stop` 取消本桥的全部请求。已经交给游戏或 Lifestream 的传送可能继续完成。
- 网格来自当前 Navex 场景。远端 `BuildZone` 返回 `false`，过图后等当地网格加载。跳跃链接使用 Navex 地面数据，`BuildJumps` 等待该数据，不会单独烘焙跳跃。禁用跳跃时会拒绝含跳跃动作的路径。落点按 Navex 的地面探测估算，网格未知返回 `null`。
- 本地客户端的 SqPack 文件提供对象位置、修理工、解锁点、水晶和地图出口。静态位置只用于选路，交互任务需要可选中的实际目标。未指定范围时还会检查游戏的交互距离。错误码通过 `Exception.Data["MappingTheRealm.Code"]` 传回，供 QST 决定等待或重试。
- 同图优先直接导航。跨图使用已知的步行出口、Lifestream 大水晶传送和跨区以太网。选择路线时考虑禁用项、排除的水晶、保留金币和转移成本，每次行程最多安排一次付费传送。没有 Lifestream 时仍可走已知的地图出口。黄昏湾传送券只在收到该专用请求后使用。
- 跨图可达性和最近目的地按已知连接估算，同图候选优先。进入目的地后再用实际网格验证最后一段。剧情阶段、限时道路或缺少任务解锁可能阻止通行。未覆盖住宅和跨服、特殊传送、渡船、陆行鸟运输、钓场、探索、地标、自定义避让区域及网格采样等原版功能。没有命名配置档，指定配置档或请求入室会明确失败。
- 使用原样返回的路点可在短时间内复用原生动作。编辑路线或跨场景后不能保证保留跳跃、潜水和降落等元数据。

## 实机检查

1. 启用 Navex 和所需的桥。执行 `/navexmtr`，确认显示 Navex 版本、当前地图和 `Ground=True`。新加载时本地对象索引可能还在后台生成。
2. 在新版 QST 检查必需插件状态，先选同图、无需传送的短距离目标。检查寻路、到达、交互及手动停止。
3. 若同时启用旧桥，用 `/navexbridge` 检查绑定。分别启动两边的任务，确认停止一方不会中断另一方拥有的路径。
4. 若需要跨图，确认 Lifestream 已启用并检查传送费用。观察过图后是否等待新地图网格，以及路线最终是否到达目标。

离线回归使用真实 Navex 规划器、合成网格和模拟执行器。它不会控制角色或消耗物品。
