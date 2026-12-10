# PEAK Replay Studio

PEAK Replay Studio 把攀爬过程保存为本地三维回放，支持拖动时间轴、自由镜头、关键帧运镜及无声 MP4 导出。当前面向 Steam Windows 版 **PEAK 3.1.0**。

## 安装与使用

下载 [1.0.4 Thunderstore ZIP](packages/PeakReplayStudio-1.0.4-Thunderstore.zip)，即可交给 Thunderstore Mod Manager 或 r2modman 导入。手动安装时，先安装 PEAK 专用 BepInEx，再把 ZIP 内 `plugins/PeakReplayStudio.dll` 放进游戏目录的 `BepInEx/plugins/PeakReplayStudio/`。运行带模组的游戏。

- 默认手动录制。按 **End** 开录，再按一次停止并保存。
- 在主菜单按 **Home** 打开回放库。用 **空格** 播放或暂停，拖动时间轴跳转。
- 按 **C** 切换自由镜头。**WASD** 飞行，**Q / E** 升降，按住右键转向，期间可用滚轮调速。
- 按 **K** 保存机位，添加至少两个关键帧后按 **P** 预览运镜。导出无声 MP4 需要 FFmpeg。

完整操作、配置和录像范围见 [发布说明](thunderstore/README.md)，版本变更见 [更新日志](thunderstore/CHANGELOG.md)。

## 从源码构建

准备 .NET SDK，以及本机 PEAK 3.1.0 和 PEAK 专用 BepInEx。将 `PeakRoot` 改成游戏安装目录，保留路径末尾的 `/`。

```powershell
dotnet build src/PeakReplayStudio/PeakReplayStudio.csproj -c Release "-p:PeakRoot=D:/SteamLibrary/steamapps/common/PEAK/"
```

编译后的 `PeakReplayStudio.dll` 位于 `src/PeakReplayStudio/bin/Release/netstandard2.1/`。Thunderstore 的清单、图标和发布文档位于 `thunderstore/`。
