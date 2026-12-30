<img src="Resources/AppIcon-preview.png" width="96" height="96" align="right" />

# RemoteTalk for Windows

用**谷歌遥控器 / Google TV 遥控器（Chromecast Voice Remote `G9N9N`）**控制 **Windows 10 / 11** 电脑的轻量开源工具：支持**全按键自定义映射**、**遥控器内置麦克风语音输入（BLE ATVV → 虚拟声卡 VB-Cable）**、**微信输入法快捷键自动识别**以及**语音输入时保持音乐不被静音**。

本分支为独立的 Windows x64 版本（`v1.4.1-win`）；macOS 版本请查看 [`main`](https://github.com/pandlastite/RemoteTalk/tree/main) 分支。

- **开箱即用**：直接下载 [`dist/RemoteTalk.exe`](dist/RemoteTalk.exe) 双击运行，单文件绿色版，零外部运行库依赖（基于 Windows 自带 .NET Framework 4.x + WinRT BLE API）。
- **无本机硬编码配置**：首次运行自动生成独立配置于 `%APPDATA%\RemoteTalk\config.json`，换到任意 Windows 电脑即可使用。

## 功能特性

- **遥控器内置麦克风（方案 B：BLE ATVV → 虚拟麦克风）**
  - 原生实现 Google **ATVV** 蓝牙低功耗语音协议（`AB5E0001` / `TX 0002` / `RX 0003` / `CTL 0004`），无需抓包工具或第三方桥接程序。
  - 实时 16 kHz 单声道高 nibble 优先 IMA-ADPCM 解码 + 80 Hz 高通滤波 + 可调增益（1x–8x）与软限幅。
  - 自动优先选择 **`CABLE Input (VB-Audio Virtual Cable)`** 输出（自动避开 `CABLE In 16ch`），松开按键自动补 160 ms 静音尾帧。
  - 支持 `MIC_EXTEND` 5 秒长按保活与断流超时保护，实时显示音频电平条。
  - 不想用遥控器麦时，也可直接关闭该开关，仅用遥控器触发快捷键 + 电脑/耳机麦克风说话（方案 A）。
- **可视化全按键映射**
  - 内置 G9N9N 遥控器示意图，实时绿色高亮当前按下的实体按键（含侧边音量 `+ / −`）。
  - 支持动作：保留系统默认、不执行动作、按住快捷键、单击快捷键、音量增减、静音、播放/暂停、上一首/下一首。
  - 通过 Win32 Raw Input + `WH_KEYBOARD_LL` 低级键盘钩子屏蔽已自定义按键的原生默认行为，不影响物理键盘正常使用。
- **微信输入法与多修饰键组合识别**
  - 自动读取 Windows 版微信输入法 3.x（`%USERPROFILE%\AppData\LocalLow\Tencent\WeType\WeTypeSharedData.pb`）中的按住说话 / 免按住快捷键（如 `Ctrl + Win` / `Ctrl + Win + Shift`），兼容旧版 MMKV 格式。
  - 点击 **“使用微信快捷键”** 自动匹配对应的 **按住快捷键 / 单击快捷键** 模式。
  - 手动“录入”支持多修饰键组合（如 `Ctrl + Win`、`Ctrl + Win + Shift`）与左右修饰键区分，也内置 **Win + H（Windows 系统语音听写）** 一键绑定。
- **语音输入时保持音乐不被静音**
  - 内置 WASAPI 防静音守卫：针对部分输入法（如微信输入法在非耳机外放/SPDIF 输出模式下）按住语音会自动静音网易云音乐等播放器的问题，自动保持原本未静音的媒体会话不被静音（设置界面可随时开关）。
- **系统托盘常驻与开机自启**
  - 关闭窗口自动最小化到右下角托盘，支持开机自启动和一键“以管理员身份重启”（用于控制管理员权限窗口）。

## 快速上手

### 1. 准备虚拟声卡（使用遥控器麦克风时需要）
- 下载并安装免费的 **[VB-Audio Virtual Cable](https://vb-audio.com/Cable/)**，安装后会多出播放设备 `CABLE Input` 和录音设备 `CABLE Output`。
- （如果只打算用电脑/耳机麦克风收音，可跳过此步，在 RemoteTalk 中取消勾选“启用遥控器麦克风”即可。）

### 2. 蓝牙配对 G9N9N 遥控器
1. 同时按住遥控器的 **返回键 + Home 键**，直到指示灯闪烁进入配对模式。
2. 打开 Windows **设置 → 蓝牙和其他设备 → 添加设备 → 蓝牙**。
3. 选择 **Chromecast Remote** 完成配对。

### 3. 运行与设置
1. 下载 [`dist/RemoteTalk.exe`](dist/RemoteTalk.exe) 并双击运行。
2. 在 **“遥控器内置麦克风与虚拟声卡”** 卡片中确认：
   - 勾选 **启用遥控器麦克风（BLE ATVV → 虚拟声卡）**；
   - 输出设备为 **`CABLE Input (VB-Audio Virtual Cable)`**；
   - 顶部或状态文字显示 **`ATVV 已握手`**。
3. 打开 Windows **设置 → 系统 → 声音**（或微信输入法 / 豆包输入法的语音设置），将麦克风输入设备设为 **`CABLE Output (VB-Audio Virtual Cable)`**。
4. 在左侧遥控器示意图中点击 **语音 / 助手** 圆圈（默认已选中）：
   - 用微信输入法：点击 **“使用微信快捷键”**（自动填入 `按住快捷键 · 左 Ctrl + 左 Win`）；
   - 用系统听写：点击 **“使用 Win + H”**；
   - 用其他输入法：选择 **按住快捷键** 或 **单击快捷键**，点击 **“录入”** 按下对应组合键。
5. 如需让快捷键作用于以管理员权限运行的窗口，请点击界面右下角或托盘菜单中的 **“以管理员身份重启”**。

## 配置文件与日志

所有用户数据均保存在本机 `%APPDATA%\RemoteTalk\` 下，与程序目录完全解耦：
- `config.json`：按键映射、输出设备、增益与开关设置
- `atvv.log`：BLE ATVV 握手与收音统计日志（自动保留最近 200 行）

## 命令行选项

- `RemoteTalk.exe --minimized`：启动后直接最小化到系统托盘（开机自启使用）
- `RemoteTalk.exe --self-test`：运行结构体尺寸、HID 解析、ATVV/ADPCM 解码与配置读写自检

## 从源码构建

仅需 Windows 10/11 自带的 .NET Framework 4.x 编译器与 WinMetadata，无需安装 Visual Studio：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

输出产物：`dist\RemoteTalk.exe`

## 致谢

- 协议与架构参考：[`pandlastite/RemoteTalk`](https://github.com/pandlastite/RemoteTalk)（macOS 版）、[`zolo1978/google-remote-voice-mac`](https://github.com/zolo1978/google-remote-voice-mac)（G9N9N ATVV 协议分析）。
