<img src="assets/icon.png" alt="NavexBridge 图标" width="88" />

# NavexBridge

让 Questionable 等调用 vnavmesh 的插件通过 [Navex](https://github.com/AtmoOmen/Navex) 寻路。支持 vnavmesh 1.2.3.15 的 40 个 IPC 和旧国服版的体素查询。

## 安装

1. 安装并启用 Navex。当前适配 Navex 0.9.2.0 和 Dalamud API 15。
2. 停止自动任务，备份配置并卸载原版 vnavmesh。若已加载开发版桥接，也请先停用。
3. 在 `/xlsettings` 的「实验性功能 → 自定义插件仓库」添加以下[共享仓库](https://github.com/FirstMelody/DalamudPlugins)地址：

   ```text
   https://raw.githubusercontent.com/FirstMelody/DalamudPlugins/main/pluginmaster.json
   ```

4. 打开 `/xlplugins`，搜索 `vnavmesh`，选择作者为 **FirstMelody**、简介含 **NavexBridge** 的版本。输入 `/navexbridge` 查看状态。

Questionable 同时检查显示名和内部名，因此两者都保留为 `vnavmesh`。切回原版前，请先卸载桥接。

## 兼容性

- 已用 Questionable 15.756.3.64 验证地面寻路。网格和路线由 Navex 提供，升级 Navex 后可能需要更新桥接。
- 普通地面寻路若只到达目标附近，桥接要求可达段有实际前进，终点水平距离不超过 5 米、高差不超过 2 米。若目标与当前区域的大水晶中心吻合，也接受直线距离小于 10 米且高差不超过 1.95 米的可达段。只返回 Navex 算出的路点，交互由调用方判断。
- 修改或拼接路点可能丢失跳跃、潜水切换等动作。避免同时运行多个自动移动插件。

## 构建

在 Windows x64 安装 .NET 10 SDK，解压 [Navex 0.9.2.0](https://github.com/AtmoOmen/Navex/releases/tag/0.9.2.0)，运行 `./build.ps1 -NavexDir <Navex目录> -DalamudDir <Dalamud目录>`。

[GitHub Actions](https://github.com/FirstMelody/NavexBridge/actions/workflows/build-release.yml) 在 PR 和 main 上构建并测试。main 上的新版本自动发布安装包和订阅清单。
