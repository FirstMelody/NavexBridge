<img src="assets/icon.png" alt="NavexBridge 图标" width="88" />

# NavexBridge

让 Questionable 等调用 vnavmesh 的插件通过 [Navex](https://github.com/AtmoOmen/Navex) 寻路。支持 vnavmesh 1.2.3.15 的 40 个 IPC 和旧国服版的体素查询。

## 安装

1. 安装并启用 Navex。NavexBridge 0.2.10.0 支持 Navex 1.0.0.0 至 1.0.6.0 和 0.9.2.0 至 0.9.5.0，也兼容 2026-12-28 移除终点容差后的 Navex 开发版，使用 Dalamud API 15。
2. 停止自动任务，备份配置并卸载原版 vnavmesh。若已加载开发版桥接，也请先停用。
3. 在 `/xlsettings` 的「实验性功能 → 自定义插件仓库」添加以下[共享仓库](https://github.com/FirstMelody/DalamudPlugins)地址：

   ```text
   https://raw.githubusercontent.com/FirstMelody/DalamudPlugins/main/pluginmaster.json
   ```

4. 打开 `/xlplugins`，搜索 `vnavmesh`，选择作者为 **FirstMelody**、简介含 **NavexBridge** 的版本。输入 `/navexbridge` 查看状态。

Questionable 同时检查显示名和内部名，因此两者都保留为 `vnavmesh`。切回原版前，请先卸载桥接。

## 兼容性

- Navex 1.0.0.0 更改了飞行、潜水状态和算路接口。旧版桥接可能导致 Questionable 一直显示「导航构建进度 0%」。更新桥接后，输入 `/navexbridge`，地图加载完成后应显示 `bound` 和 `Ready=True`。
- Navex 1.0.3.0 更改了飞行算路接口。旧版桥接会报 `FlightQueryRequest not found`，部分飞行任务无法导航，更新桥接即可。
- Navex 在 1.0.6.0 之后移除了路径步骤的容差。桥接会在最后一段按 `Path.SetTolerance` 的数值判定到达，避免角色一直走向 NPC 或物体内部的终点。途中路点使用 Navex 自身的精度，调大容差不会提前转弯。
- 桥接按名称和类型匹配 Navex 接口，无关的增删和参数顺序变化不需要更新桥接。遇到不兼容的版本时，`/navexbridge` 会显示缺少的接口。
- 上述 Navex 版本已通过离线回归测试。此前用 Questionable 15.756.3.64 验证过地面寻路。网格和路线由 Navex 提供，升级 Navex 后可能需要更新桥接。
- 飞往近地目标时，桥接使用 Navex 的混合寻路处理降落。若切换到步行时仍在空中，桥接会先在角色下方可达的地面降落。找不到落点时，地面算路会返回空路线，供调用方重试。空中目标、潜水和指定正数到达范围的飞行请求不会被强制降落。
- 普通地面寻路若只得到部分路线，桥接会沿连通地面寻找更靠近目标的落点，再请 Navex 重算一次。没有更近的完整路线时，保留原路线中能让角色靠近目标的可达段。桥接不设固定距离或高差门槛，是否到达交互范围由调用方判断。
- AutoDuty 使用的 `SimpleMove` 精确地面移动也会处理部分路线。走完可达段后，桥接会从当前位置向原目标重算。每次请求最多重试三次，空路线按 0.5、1、2 秒退避。停止移动、切换地图或其他插件接管会取消续算。
- 普通地面移动途中更换目的地时，桥接会沿旧路线继续走，新路线算好后再切换。
- `/navexbridge` 可查看最近的 SimpleMove 失败原因。vnavmesh 的“算路结束、剩余路点为零”也可能代表失败。AutoDuty 0.0.0.408 在重试耗尽后仍可能跳步，建议开启「阻止在副本完成前离开」。
- 动态跟随容差只修改桥接创建的执行副本，保留明确指定的到达范围和降落动作。Navex 自行重算并替换路径后，新的路径沿用 Navex 自身的容差。
- 修改或拼接路点可能丢失跳跃、潜水切换等动作。避免同时运行多个自动移动插件。

## 构建

在 Windows x64 安装 .NET 10 SDK，解压 [Navex 1.0.6.0](https://github.com/AtmoOmen/Navex/releases/tag/1.0.6.0)，运行 `./build.ps1 -NavexDir <Navex目录> -DalamudDir <Dalamud目录>`。

[GitHub Actions](https://github.com/FirstMelody/NavexBridge/actions/workflows/build-release.yml) 在 PR 和 main 上构建并测试。main 上的新版本自动发布安装包和订阅清单。
