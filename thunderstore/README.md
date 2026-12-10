# PEAK Replay Studio

Record a climb as a local 3D replay and revisit it from a new camera angle. Made for **PEAK 3.1.0 on Windows (Steam)**. The in-game interface is in Chinese.

把攀爬过程保存为本地三维回放，在原地图拖进度、切换视角和制作镜头动画。适配 **Windows Steam 版 PEAK 3.1.0**，游戏内界面为中文。

## Install / 安装

- In Thunderstore Mod Manager or r2modman, install the mod and launch the PEAK profile in modded mode. The manager installs the required [BepInExPack PEAK](https://thunderstore.io/c/peak/p/BepInEx/BepInExPack_PEAK/v/5.4.75301/) dependency.
- 在模组管理器中安装后选择带模组启动。手动安装时，先安装 PEAK 专用 BepInEx，再将压缩包中 `plugins/PeakReplayStudio.dll` 放到游戏目录的 `BepInEx/plugins/PeakReplayStudio/`。

## Controls / 操作

| Control | Action / 用途 |
| --- | --- |
| **End** | Start a recording manually. Press again to stop and save. / 手动开录，再按一次停止并保存。 |
| **Home** | Open the replay library at the title screen. / 在主菜单打开回放库。 |
| **Space**, **← / →** | Play or pause, or seek by one second. Drag the timeline to jump farther. / 播放、暂停或跳转一秒，也可拖动时间轴。 |
| **C** | Switch between the recorded view and free camera. / 切换原始视角和自由镜头。 |
| **WASD**, **Q / E** | Fly and change altitude in free-camera mode. / 自由镜头下飞行和升降。 |
| **Hold RMB** | Aim the free camera and use the wheel to adjust flight speed. / 按住右键转向，期间可用滚轮调速。 |
| **K**, **P** | Save a camera keyframe and preview a path of at least two keyframes. / 保存机位，有至少两个关键帧时可预览运镜。 |
| **H**, **Esc** | Toggle the replay interface or return to the title screen. / 隐藏回放界面或返回主菜单。 |

## Recordings and export / 录像与导出

- Recording is manual by default. To opt in to automatic recording on stock islands, set `AutoRecord = true` in the `[Recording]` section of `BepInEx/config/local.peak.replaystudio.cfg`. For an existing profile, set `AutoRecord = false` to switch to manual recording. / 默认手动录制。如需原版岛屿自动开录，可将上述配置中的 `AutoRecord` 设为 `true`。从旧版升级时，想使用手动录制的玩家可将该项设为 `false`。
- Recordings and camera plans are saved under `BepInEx/PeakReplayStudio/Recordings/` within the active profile. Replays load offline and use the same PEAK build and original map assets. / 录像和镜头方案保存在当前模组配置的上述目录，离线观看时需要相同游戏版本和本机原版地图资源。
- Optional MP4 export uses FFmpeg for silent 30 FPS video at the game window resolution. Set the `FFmpeg` value in the `[Export]` section of `BepInEx/config/local.peak.replaystudio.cfg` if the executable is outside PATH. Videos go to `BepInEx/PeakReplayStudio/Exports/`. / 导出为无声 30 FPS MP4。若 FFmpeg 未加入 PATH，请在模组配置中填写可执行文件路径。
- Replay data covers observed character poses, nearby items, camera motion, daylight, and map sections. Voice, game audio, and full weather, effects, or physics reconstruction are outside the current capture scope. / 当前记录角色姿态、附近物品、镜头、昼夜和地图区段，未采集语音和原始音效，部分动态环境与物理效果可能与原局不同。

## Support / 排查

Use `BepInEx/LogOutput.log` in the active profile to check for load or replay errors. Disable the mod in your mod manager to uninstall it, or remove its DLL for a manual installation. Recordings are stored separately. / 加载或回放出错时，请查看当前配置中的 BepInEx 日志。卸载时可在管理器停用模组，或删除手动安装的 DLL。录像单独保存。

## Credits / 致谢

Developed with OpenAI Codex (GPT-6), with camera and timeline workflows inspired by [Minecraft Replay Mod](https://www.replaymod.com/docs/). Uses [BepInEx](https://github.com/BepInEx/BepInEx) and HarmonyX. / 本模组使用 OpenAI Codex（GPT-6）辅助开发，镜头和时间轴操作参考 Minecraft Replay Mod。
