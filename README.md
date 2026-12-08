# CabPlay 中文语音导航增强

把 CabPlay 的语音播报换成更详细、更自然的中文，并把中文适配做进 `resources\app.asar`。

> 本仓库只做「语音增强 + 启动器」。CabPlay 本体、ETS2 车内显示、YTHQ 平板支持都由官方提供，不需要额外显示模组。

## 🆕 启动器 2.0（2026-12-08）

这一版重写了启动器的定位逻辑和补丁器，解决了两件长期问题：

**1. 第一次装完 CabPlay 后启动器找不到它**

以前靠写死的路径和注册表 GUID 找，免安装版（解压到任意目录）必然找不到。现在改成运行时发现，其中最关键的一条是：

```
%APPDATA%\CabPlay\instance.json
{"pid":21680,"version":"1.24.1",
 "exe":"D:\\Games\\CabPlay\\CabPlay.exe",
 "dir":"D:\\Games\\CabPlay\\resources\\app.asar"}
```

CabPlay **每次启动都会把自己的绝对路径写在这里**，所以只要它成功跑过一次，就一定能找到——不用管装在哪个盘、哪个目录。

**2. 补丁器把「已打补丁」的文件当成原版备份**

旧版的 `.bak` 实际是中文版副本，想还原官方原版时没有原版可用（`app.asar`、`app.asar.bak`、`app.asar.<版本>.bak` 三个文件哈希完全相同）。现在只备份真正的官方原版；当前已是中文版时不覆盖备份，并明确提示旧备份无效。

顺带修掉：**已经适配时不再每次重写 14MB 的 app.asar**（旧版每次启动都会重打一遍包）。

## 🚀 用法（三步）

```
1) 第一次         双击 CabPlayVoice.exe     → 自动找到 CabPlay，记住位置，打中文语音
2) 以后           直接开官方 CabPlay         → 桌面快捷方式 / 开始菜单都行，已经是中文的
3) 官方更新之后   再双击一次 CabPlayVoice.exe → 然后继续用官方 CabPlay
```

也就是说：**这个启动器只需要在「安装后」和「官方更新后」各点一次**，平时根本不用它。

想让「点一次」只打补丁、不顺便启动 CabPlay：

```
CabPlayVoice.exe --patch-only
```

已经是最新时，双击它不会改动任何文件。

## 🔍 它怎么找到 CabPlay（不写死任何盘符）

按顺序尝试，命中即停：

| # | 位置 | 说明 |
|---|---|---|
| 1 | `--dir=` / 拖到图标上的文件 | 手动指定优先 |
| 2 | 环境变量 `CABPLAY_DIR` | |
| 3 | `launcher.ini` | 上次记住的位置 |
| 4 | `%APPDATA%\CabPlay\instance.json` | **CabPlay 自己写的，最可靠** |
| 5 | 注册表卸载项 | HKCU/HKLM × 32/64 位视图，按 `DisplayName` 匹配，不再认死 GUID |
| 6 | 快捷方式 `.lnk` | 开始菜单 / 公共桌面 / 用户桌面 |
| 7 | `%APPDATA%\CabPlay\app.log` | 栈回溯里带出的 asar 路径 |
| 8 | `AppCompatFlags` | Windows 记录的「运行过的程序」 |
| 9 | 正在运行的进程 | |
| 10 | 启动器附近 | 自身、上一级、上两级，各向下 3 层 |
| 11 | 常见位置 | `%LOCALAPPDATA%\Programs`、`Program Files` 等 |
| 12 | **全盘搜索** | 所有固定磁盘，带进度条、可随时中止 |
| 13 | 人工指路 | 把 `CabPlay.exe` 拖进窗口，或手动选文件夹 |

## 💾 备份与还原

打补丁前会把**真正的官方原版**备份成：

```
resources\app.asar.bak
resources\app.asar.<版本>.bak
```

还原：先完全退出 CabPlay，把 `app.asar.bak` 改名成 `app.asar`。

- 当前 asar 已是中文版时，绝不拿它冒充原版去备份
- 已适配后重复运行不会重写文件、不会重复生成备份
- 打补丁前会自检新 asar 能被解析、版本一致、中文标记在，才写入

## ⚙️ 命令行参数

```
CabPlayVoice.exe                        找到 → 打补丁 → 启动 CabPlay（默认）
CabPlayVoice.exe --patch-only           只打补丁，不启动
CabPlayVoice.exe --dir="D:\X\CabPlay"   手动指定目录
CabPlayVoice.exe "…\CabPlay.exe"        拖拽文件到图标上
CabPlayVoice.exe --dry-run --trace      只做定位检测，结果写 launcher-resolve.log
CabPlayVoice.exe --scan                 只做全盘搜索（排查用）
CabPlayVoice.exe --quiet                不弹窗，结果看退出码
```

退出码：`0` 成功/已最新 · `2` 找不到 · `3` asar 结构异常 · `4` 官方大改需重新适配 · `5` 需要管理员 · `6` 文件被占用 · `9` 其他异常。

## 🧭 辅助驾驶 → 高德风格车道级导航（实验）

补丁会把「辅助驾驶 / Assistenz」右侧的场景换成 `ui/amap-lane.html`（一行 iframe 地址之差，382 KB 的 `cluster.js` 一行未动），用 CabPlay 自己的 `road / lanes / advice / nav` 数据绘制：

- 蓝色路线带 + 车道分隔线 —— 与车道引导共用同一份路线几何，天然对齐
- 车道面板：能走的车道染绿、当前车道描蓝边、箭头跟随下一次转向（左 ← / 右 → / 直 ↑）
- 转向条：距离 + 道路名 + CabPlay 自带图标；右下角实时车速；周边路网作底衬

不联网、不需要地图 Key：车道和路线本来就是 CabPlay 自己算的，地图只是「画得像导航」。

想打开就满屏：点页面右下角的放大按钮（会记住）。已有设置里若存的是「左地图 + 右场景」，新默认值不会覆盖旧设置。

回退：退出 CabPlay，把 `resources\app.asar.zh-before-amap.bak` 改名回 `app.asar`。

## 🔧 自行编译

```powershell
cd launcher
.\build.ps1        # 用系统自带的 csc，不需要装 SDK
```

## ✨ 语音增强内容

- **三层播报**：预告 → 准备 → 现在（时间触发 + 语音时长补偿，速度自适应）
- **组合弯道**：两个弯道相距 <200m 时合并「右转，然后 150 米后左转」
- **转弯锁定**：当前弯道「现在」播完前，绝不提前播下一个弯道
- **车道引导**：主动播报「请走左侧两车道」「请走右侧第二车道」，并做了降频
- **车道锁定**：当前转弯的车道提示没走完，不播下一个车道提示
- **岔路车道**：驶出岔路后带车道提示
- **弯道过滤**：大角度弯道不再误报成转弯
- **偏航 / 到达**：「您已偏航，正在重新规划路线」「前方即将到达目的地」
- **优先级队列**：P0/P1 可打断，P2/P3 排队

## 📥 下载

| 文件 | 用途 |
|---|---|
| `CabPlay-Voice-Launcher.zip` | 启动器（自动打补丁） |
| `app.asar` | 仅语音引擎（覆盖 `resources\app.asar`，适合已装好 CabPlay 的人） |
| `CabPlay-zh-voice-v1.24.1.zip` | 完整包（启动器 + 教程） |

## ⚠️ 注意

- 官方更新会整个替换 `resources\app.asar`，中文会掉——这是正常的，点一次启动器即可。
- 官方「现在更新」有时会装到 `%LOCALAPPDATA%\Programs\CabPlay`，可能出现两份 CabPlay；启动器优先用 `instance.json` 记着的那一份（也就是你实际在用的那一份）。
- CabPlay 装在 `Program Files` 等受保护位置时，需要右键「以管理员身份运行」。
- 打补丁前请完全退出 CabPlay（托盘也要退）。

## ❓ 常见问题

**平板和卡车导航屏一起黑**

1. 先确认 CabPlay 是 1.24.1（插件日志第一行应为 `v1.12.29`）；
2. 关掉 WestPlay / 百步地图车机版 等同样接管导航屏的插件（把 `bin\win_x64\plugins\westplay.dll` 改名即可）；
3. 平板要切到自身的**导航/地图模式**，YTHQ 的 **GPS info** 模式是模组自己的显示；
4. 还不行就看 `bin\win_x64\plugins\cabplay.log`，正常时应有 `Accessory display shows the navigation` 和 `Navigation tablet: … tablet format` 两行。

**平板和卡车屏画面只有一个能完全贴合**

平板和卡车屏共用一张画面，在 `设置 › 显示与亮度 › 车内显示 › 平板画面` 里选让哪一个贴合；拆掉平板后几秒钟会自动切回卡车屏的格式。

**启动器说「没有找到 CabPlay」**

点「自动全盘搜索」，或直接把 `CabPlay.exe` / 桌面快捷方式拖进窗口。指一次就记住。

**启动器说「需要重新适配」**

官方代码大改，补丁锚点对不上了。把 `patch-log.txt` 发出来即可。

## 📝 更新历史

- **辅助驾驶 → 高德车道级导航**（2026-12-08，实验）：新增 `ui/amap-lane.js|html`，补丁器支持新增/更新 asar 内的页面文件；车道箭头跟随转向，含路网底衬与车速
- **启动器 2.0**（2026-12-08）：定位逻辑重写（instance.json / 全视图注册表 / 快捷方式 / 日志 / 全盘兜底 / 拖拽）；修备份错乱；已适配时零写入；新增 `--patch-only`、`--quiet`、`--scan`；提权与「被占用」提示
- **1.24.1**（2026-12-08）：适配 1.24.1；移除本地显示模组；补丁锚点同步
- **1.23.0**（2026-11-27）：适配 1.23.0；启动器增加 pickAsset 修复

## 📄 许可

本仓库只包含中文适配与启动器代码，不包含 CabPlay 本体。CabPlay 版权归原作者所有。
