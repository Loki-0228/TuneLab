# TuneLab DAW Bridge (`TuneLabBridge.vst3`)

将本地运行中的 **TuneLab** 音频与走带同步到任意支持 64 位 VST3 的 DAW（Reaper、Cubase、FL Studio、Studio One、Ableton Live 等）。

## 特性

- **样本级同步 + 零缓冲延迟**：基于 Windows 共享内存与双 Event 同步握手，DAW 播放、暂停、拖拽游标、Loop 循环时瞬间对齐。
- **支持 DAW 离线高速导出（Offline Bounce）**：在 DAW 中直接 Render/Bounce 工程时无需实时挂机，自动按块拉取 TuneLab 音频。
- **跨采样率无缝适配**：DAW（如 48 kHz）与 TuneLab（如 44.1 kHz）采样率不同时自动连续插值重采样，不触发 TuneLab 重新合成。
- **防双声道重影**：DAW 播放时自动静音 TuneLab 本地 SDL 输出，并节流同步播放头到 TuneLab 窗口；DAW 停止后自动恢复 TuneLab 本地试听。
- **断线零阻塞保护**：TuneLab 未启动或退出时插件立即输出静音（0 ms 等待），绝不卡死 DAW。
- **可自动化参数**：
  - `Output Gain`（-24 dB ~ +12 dB，默认 0 dB）
  - `Time Offset`（-1000 ms ~ +1000 ms，默认 0 ms）
  - `Sync Mode`（`Follow DAW` / `Free Run`）
  - `Mute TuneLab Local`（`On` / `Off`，默认 `On`）
  - `Bypass`

## 构建与安装

### 1. 构建 VST3 插件
```powershell
pwsh -File daw-bridge/vst3/build.ps1
```
产物位于：
`daw-bridge/vst3/out/TuneLabBridge.vst3/Contents/x86_64-win/TuneLabBridge.vst3`

### 2. 安装到 DAW 的 VST3 目录
```powershell
# 默认安装到 C:\Program Files\Common Files\VST3\TuneLabBridge.vst3（如提示权限不足请用管理员 PowerShell 运行）
pwsh -File daw-bridge/vst3/install.ps1

# 或安装到自定义 VST3 目录
pwsh -File daw-bridge/vst3/install.ps1 -TargetDir "D:\VST3"
```

### 3. 构建并运行带 DAW Bridge 的 TuneLab
```powershell
dotnet build TuneLab/TuneLab.csproj -c Release
```
在 TuneLab 的 **Settings → Audio** 中确认 **DAW Bridge (send audio to TuneLabBridge VST3)** 已勾选（默认开启）。

## 在 DAW 中使用

1. 启动 TuneLab 并打开工程（等待人声/乐器片段合成完成）。
2. 在 DAW 中新建一条轨道（乐器轨或普通音轨），加载 VST3 插件 **`TuneLab Bridge`**（厂商 `TuneLab`，类别 `Instrument`）。
3. 打开插件界面确认右上角显示绿色 **`Connected`**。
4. 在 DAW 中播放、定位、循环或离线导出，TuneLab 的混音会自动实时送入该轨道。

## 运行端到端自动化测试

```powershell
pwsh -File daw-bridge/tests/run_e2e.ps1
```
测试覆盖：VST3 规范校验（Factory / Processor / Controller / Bus / State）、断线 0 ms 静音、44.1 kHz 样本级精确同步、48 kHz 跨采样率连续重采样、Offline Bounce 离线导出与断开清理。
