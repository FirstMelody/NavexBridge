<img src="assets/icon.png" alt="NavexBridge 图标" width="88" />

# NavexBridge

让依赖 vnavmesh 或 MappingTheRealm 的插件通过 [Navex](https://github.com/AtmoOmen/Navex) 寻路。两个插件共用 Navex 适配代码，分别安装、升级和卸载，可同时启用。

| 兼容桥 | 在插件列表中搜索 | 适用场景 | 状态命令 |
| --- | --- | --- | --- |
| NavexBridge | `vnavmesh` | AutoDuty、旧版 Questionable 等调用 vnavmesh 的插件 | `/navexbridge` |
| NavexBridge（MTR） | `MappingTheRealm` | 上游 Questionable 16.1 等调用 MTR 的插件 | `/navexmtr` |

[vnavmesh 上游已经宣布停用](https://github.com/awgil/ffxiv_navmesh/blob/3db649f435de33443e37c7c06fd0c7cd0d8d42af/README.md)，推荐迁移到 MappingTheRealm。旧接口仍有使用者，两个桥各自只注册对应的 IPC。支持直接选择 Navex 的插件可以继续使用原设置。

## 安装

1. 安装并启用 Navex。两个桥都使用 Dalamud API 15。MTR 桥用 Lifestream 进行大水晶传送和跨区以太网移动。
2. 停止自动任务，备份配置，卸载与所选桥同名的原版插件。切回原版前也要先卸载对应的桥。若已加载同名开发版，请先停用。
3. 在 `/xlsettings` 的「实验性功能 → 自定义插件仓库」中添加[共享仓库](https://github.com/FirstMelody/DalamudPlugins)地址。

   ```text
   https://raw.githubusercontent.com/FirstMelody/DalamudPlugins/main/pluginmaster.json
   ```

4. 打开 `/xlplugins`，按上表搜索，选择作者为 **FirstMelody**、简介含 **NavexBridge** 的版本。发布前可将对应的 ZIP 单独解压，在开发插件设置中添加其中的 DLL。

一个角色同时只能执行一条 Navex 路线。两个桥可同时加载，运行自动任务时请避免多个插件同时控制移动。若还订阅了原版插件源，注意确认安装和更新时的来源。

## Navex 版本与绑定状态

Navex [1.0.9.0 正式版](https://github.com/AtmoOmen/Navex/releases/tag/1.0.9.0) 和[寻路重构后的开发构建](https://github.com/AtmoOmen/Navex/commit/9493ef2a56ea4a7ca5752251888c205affad28bf) 都可能显示为 `1.0.9.0`。重构后旧桥会报 `GroundNavData.Mesh` 不存在。vnavmesh 桥从 `0.2.11.0` 起、MTR 桥从 `2.0.1.0` 起按实际接口选择后端。

输入 `/navexbridge` 或 `/navexmtr`，绑定成功后会看到 `Mesh`（旧版 Detour 网格）或 `Surface`（新版地面网格）。地图加载完成后，分别检查 `Ready=True` 或 `Ground=True`。新版没有旧的 `Unreachable` 标记，查询可达地面时会排除未加入连通图的格子。要确认角色能否到达某处，仍需实际算路。可步行的地面也可能禁止降落。

## MappingTheRealm 兼容性

MTR 桥保留 `MappingTheRealm` 的大小写，提供 49 个 IPC，覆盖 Questionable v16.1.0.11 声明的 29 个调用。支持同图导航、跟随、交互目标、部分跨图路线和按调用方取消。`/navexmtr stop` 取消 MTR 桥的活动路线及排队请求。

Navex 只能为当前场景提供网格。跨图取决于已解锁的水晶、Lifestream 和本地地图出口，传送可能消耗金币，前往黄昏湾的专用请求可能消耗传送券。住宅、跨服、特殊交通和远端地图预构建等功能仍有限制。详见 [MTR 识别方式、接口范围和验证步骤](docs/MTR.md)。

## vnavmesh 兼容性

保留 `vnavmesh` 的显示名和内部名，支持 vnavmesh 1.2.3.15 的 40 个 IPC 和旧国服版的体素查询。

- Navex 1.0.0.0 更改了飞行、潜水状态和算路接口。旧版桥接可能导致 Questionable 一直显示「导航构建进度 0%」。更新桥接后，输入 `/navexbridge`，地图加载完成后应显示 `bound` 和 `Ready=True`。
- Navex 1.0.3.0 更改了飞行算路接口。旧版桥接会报 `FlightQueryRequest not found`，部分飞行任务无法导航，更新桥接即可。
- Navex 在 1.0.6.0 之后移除了路径步骤的容差。桥接会在最后一段按 `Path.SetTolerance` 的数值判定到达，避免角色一直走向 NPC 或物体内部的终点。途中路点使用 Navex 自身的精度，调大容差不会提前转弯。
- 桥接按名称和类型匹配 Navex 接口，无关的增删和参数顺序变化不需要更新桥接。遇到不兼容的版本时，`/navexbridge` 会显示缺少的接口。
- 此前用 Questionable 15.756.3.64 验证过旧桥的地面寻路。网格和路线由 Navex 提供，升级 Navex 后可能需要更新桥接。
- 飞往近地目标时，桥接使用 Navex 的混合寻路处理降落。若切换到步行时仍在空中，桥接会先在角色下方可达的地面降落。找不到落点时，地面算路会返回空路线，供调用方重试。空中目标、潜水和指定正数到达范围的飞行请求不会被强制降落。
- 普通地面寻路若只得到部分路线，桥接会沿连通地面寻找更靠近目标的落点，再请 Navex 重算一次。没有更近的完整路线时，保留原路线中能让角色靠近目标的可达段。桥接不设固定距离或高差门槛，是否到达交互范围由调用方判断。
- AutoDuty 使用的 `SimpleMove` 精确地面移动也会处理部分路线。走完可达段后，桥接会从当前位置向原目标重算。每次请求最多重试三次，空路线按 0.5、1、2 秒退避。停止移动、切换地图或其他插件接管会取消续算。
- 普通地面移动途中更换目的地时，桥接会沿旧路线继续走，新路线算好后再切换。
- `/navexbridge` 可查看最近的 SimpleMove 失败原因。vnavmesh 的“算路结束、剩余路点为零”也可能代表失败。AutoDuty 0.0.0.408 在重试耗尽后仍可能跳步，建议开启「阻止在副本完成前离开」。
- 动态跟随容差只修改桥接创建的执行副本，保留明确指定的到达范围和降落动作。Navex 自行重算并替换路径后，新的路径沿用 Navex 自身的容差。
- 修改或拼接路点可能丢失跳跃、潜水切换等动作。避免同时运行多个自动移动插件。

## 构建

在 Windows x64 安装 .NET 10 SDK，解压 [Navex 1.0.9.0](https://github.com/AtmoOmen/Navex/releases/tag/1.0.9.0)，运行 `./build.ps1 -NavexDir <Navex目录> -DalamudDir <Dalamud目录>`。可追加 `-SqPackDir <游戏的game/sqpack目录>` 验证本地地图索引。

[GitHub Actions](https://github.com/FirstMelody/NavexBridge/actions/workflows/build-release.yml) 在 PR 和 main 上离线测试 Navex 0.9.2.0 至 0.9.5.0 以及 1.0.0.0 至 1.0.9.0。测试不启动游戏。

测试开发构建时，把 `-NavexDir` 指向单独解压的开发包目录。测试会用该包的原生地形类型运行两个桥的 IPC 和寻路回归，并在 `Surface` 后端调用 Navex 建图，验证多层地面、禁降平台、细网格和跨区块连接。

构建在 `artifacts` 生成两个独立 ZIP 和一份 `pluginmaster.json`。维护时分别修改对应项目和清单的版本号。main 只发布版本升高的包，旧桥标签为 `v{版本}`，MTR 桥为 `mtr-v{版本}`。每次发布都保留另一项的已发布版本、下载地址和更新时间。
