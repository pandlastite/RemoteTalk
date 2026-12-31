<img src="Resources/AppIcon-preview.png" width="96" height="96" align="right" />

# RemoteTalk for Windows

用**谷歌遥控器 / Google TV 遥控器（Chromecast Voice Remote `G9N9N`）**控制 **Windows 10 / 11** 电脑的轻量开源工具：单文件 ~508 KB、零系统注入、无内置静默更新，支持**全按键自定义映射**、**遥控器内置麦克风语音输入**、**微信输入法快捷键自动识别**以及**语音输入时保持音乐不被静音**。

本分支为独立的 Windows x64 版本（`v1.4.3-win`）；macOS 版本请查看 [`main`](https://github.com/pandlastite/RemoteTalk/tree/main) 分支。

- **直接下载即用**：[`dist/RemoteTalk.exe`](dist/RemoteTalk.exe)（单文件绿色版，零外部运行库依赖，基于 Windows 自带 .NET Framework 4.x 编译）。
- **无本机硬编码配置**：首次运行自动生成独立配置于 `%APPDATA%\RemoteTalk\config.json`，换到任意 Windows 电脑即可使用。

## 核心特点

- **零注入、无内置更新、极致轻量**
  - 纯原生 C# 实现，仅调用 Windows 官方公开 API（WinRT BLE、Raw Input、`BthPort ETW`、`WH_KEYBOARD_LL`、`SendInput`、WASAPI）。
  - 不注入 `WUDFHost.exe`、不含 Frida 或驱动 Hook、不下载私有调试符号、无后台自动更新、无需安装第三方虚拟 HID 驱动。
- **全按键可用（含 Windows 11 `BthPort ETW` 通道）**
  - 同时支持标准 Raw Input 与官方 `Microsoft-Windows-BTH-BTHPORT` 实时 ETW 捕获，通过随机 UUID 探测精准锁定遥控器 ACL 句柄，解决部分 G9N9N 批次（如 `VER=0110`）在 Windows 11 下被 `HidOverGatt.dll` 丢弃普通按键报文的问题。
  - 可视化 G9N9N 遥控器示意图，实时绿色高亮按下的按键（含侧边音量 `+ / −`）；支持保留默认行为、不执行动作、按住快捷键、单击快捷键与媒体控制键。
  - 未自定义按键（方向键 `↑/↓/←/→`、`OK`→`Enter`、返回→`Esc`、主页→`Home`、音量键、静音键）在 ETW 模式下自动补发标准键盘事件并支持长按连发。
- **遥控器内置麦克风（BLE ATVV → VB-Cable 虚拟声卡）**
  - 原生实现 Google ATVV 蓝牙低功耗语音协议（`AB5E0001`），实时 16 kHz IMA-ADPCM 解码、高通滤波、可调增益（1x–8x）与软限幅。
  - 自动优先选择 `CABLE Input (VB-Audio Virtual Cable)` 输出（避开 `CABLE In 16ch`），支持 5 秒 `MIC_EXTEND` 保活与松手 160 ms 尾帧静音。
  - 不使用遥控器麦时，也可关闭该开关，仅用遥控器触发快捷键 + 电脑/耳机麦克风说话。
- **微信输入法识别 & 语音防静音守卫**
  - 自动读取 Windows 版微信输入法 3.x（`%USERPROFILE%\AppData\LocalLow\Tencent\WeType\WeTypeSharedData.pb`）中的语音快捷键并自动匹配按住/单击模式，兼容多修饰键组合录入（如 `Ctrl + Win`）及一键绑定 `Win + H`。
  - 内置 WASAPI 防静音守卫：在非耳机/外放模式下按住语音输入时，自动保持原本未静音的媒体播放会话不被输入法静音（可随时开关）。
- **自动提权 & 静默托盘自启**
  - 启动自动请求管理员权限（支持 `BthPort ETW` 及控制管理员权限窗口）；管理员下开启“开机自启”自动创建免弹窗计划任务 `RemoteTalk_AutoStart`，开机直接最小化驻留托盘且后台即刻响应按键与语音，双击桌面图标可直接唤醒设置窗口。

## 快速上手

### 1. 安装虚拟声卡（使用遥控器麦克风时需要）
- 下载并安装免费的 **[VB-Audio Virtual Cable](https://vb-audio.com/Cable/)**，安装后会多出播放设备 `CABLE Input` 与录音设备 `CABLE Output`。
- 如只用电脑/耳机麦克风收音，可跳过此步并在设置中取消勾选“启用遥控器麦克风”。

### 2. 配对 G9N9N 遥控器
1. 同时按住遥控器 **返回键 + Home 键** 进入蓝牙配对模式。
2. 在 Windows **设置 → 蓝牙和其他设备 → 添加设备 → 蓝牙** 中选择 **Chromecast Remote** 完成配对。

### 3. 运行与配置
1. 下载 [`dist/RemoteTalk.exe`](dist/RemoteTalk.exe) 双击运行（会自动请求管理员权限以启用 `BthPort ETW` 按键监听）。
2. **首次启用提示（仅 `VER=0110` 等被系统驱动丢弃按键的批次）**：程序会自动向 `HKLM\SYSTEM\CurrentControlSet\Services\BthPort\Parameters` 写入官方蓝牙追踪参数（`EtwLogSensitiveData=1`、`MaxEtwBytes=0x400`、`EtwDropLargeEvents=0`）；**重启一次电脑**使蓝牙驱动加载后，全部普通按键即可永久生效。
3. 如使用遥控器麦克风，在 Windows 声音设置或输入法语音设置中将麦克风选为 **`CABLE Output (VB-Audio Virtual Cable)`**。
4. 在左侧遥控器示意图点击任意按键自定义映射；语音键可直接点 **“使用微信快捷键”** 或 **“使用 Win + H”**。

## 配置文件与日志

所有用户数据均保存在本机 `%APPDATA%\RemoteTalk\` 下，与程序目录解耦：
- `config.json`：按键映射、输出设备、增益与开关设置
- `atvv.log`：BLE ATVV 握手、收音统计与 `BthPort ETW` 锁定状态日志（自动保留最近 200 行）

## 命令行选项

- `RemoteTalk.exe --minimized`：启动后直接最小化到系统托盘
- `RemoteTalk.exe --no-elevate`：跳过自动提权弹窗（仅使用 Raw Input 与 ATVV 语音，不启用 `BthPort ETW`）
- `RemoteTalk.exe --self-test`：运行结构体尺寸、HID/ETW 解析、ATVV/ADPCM 解码与配置读写自检

## 从源码构建

仅需 Windows 10/11 自带的 .NET Framework 4.x 编译器与 WinMetadata，无需安装 Visual Studio：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

输出产物：`dist\RemoteTalk.exe`

## 致谢

- 协议与架构参考：[`pandlastite/RemoteTalk`](https://github.com/pandlastite/RemoteTalk)（macOS 版）、[`zolo1978/google-remote-voice-mac`](https://github.com/zolo1978/google-remote-voice-mac)（G9N9N ATVV 协议分析）。
