# 更新日志

## v1.4.3

- **远程桌面语音中转浮窗**：新增 `RemotePasteRelay`，修复在 Microsoft Remote Desktop Beta、向日葵、ToDesk、Parsec、RustDesk、屏幕共享等远程桌面窗口前台时，本机微信输入法无对话框无法将语音转为可粘贴文本的问题。按住语音键会自动弹出极简原生输入框接住落字，松开后自动写入系统剪贴板（配合 RDP 剪贴板共享直接可用），并支持可选自动发送 `Cmd+V` 粘贴。
- **隐藏后台设置窗口**：触发中转浮窗时先隐藏后台打开的设置面板，避免 `NSApp.activate` 将整个设置窗口带到前台。

## v1.4.2

- 接入 `RemotePasteRelay` 至 `KeyBridge` 与设置面板，支持对物理“语音 / 助手”键和绑定了微信快捷键的任意按键自动启用远程桌面语音中转。
- 新增“远程桌面语音中转浮窗”和“复制到剪贴板后自动发送 Cmd+V 粘贴到远程桌面”两个开关。

## v1.4.1

- 修复 `RemoteTalkMic.driver` 在 macOS 14 `coreaudiod` 下未被加载的 3 个问题：移除空的 `AudioServerPlugIn_LoadingConditions` 并补全 `CFBundleSupportedPlatforms`；新增必需的 Box 对象（`kAudioPlugInPropertyBoxList`、`kAudioBoxPropertyAcquired`、`kAudioBoxPropertyDeviceList`）；在 `kAudioObjectPropertyOwnedObjects` 中按 `AudioClassID` qualifier 精确过滤控制项与流对象。
- 移除对向日葵（`OrayVirtualAudioDevice`）等第三方虚拟声卡的自动回退，严格要求使用内置 `RemoteTalk Mic` 驱动。
- 设置界面新增“重新安装驱动”按钮与更明确的驱动加载状态提示。

## v1.4.0

- **支持遥控器内置麦克风（ATVV over BLE）**：新增 `ATVVRemoteClient.swift`，连接已配对 Chromecast G9N9N 的 `AB5E0001` 语音服务，支持 16 kHz / 8 kHz IMA-ADPCM 实时解码（含 `AUDIO_SYNC` 同步、DC 隔直、可调增益 `1.0×–4.0×`、软限幅和实时电平表）。
- **内置纯 C CoreAudio 虚拟麦克风驱动**：新增 `Driver/RemoteTalkMic.driver`（无 GPL 依赖，约 70 KB，伪装 `kAudioDeviceTransportTypeUSB` 以兼容微信/豆包等输入法，Output 禁用系统默认扬声器资格）。
- **新增 CoreAudio 路由层**：`VirtualAudioRouter.swift` 采用无锁 SPSC 环形缓冲区与线性重采样，支持收音时自动切换系统默认输入为 `RemoteTalk Mic` 并在松开后自动恢复。
- **语音 / 助手键接入**：通过 ATVV 协议接收物理“语音 / 助手”键（`0x08` / `0x00`），并优化“先切麦克风、再发快捷键；松开先释放快捷键、后切回默认输入”的时序。
- 补充 `NSBluetoothAlwaysUsageDescription` 蓝牙权限声明，并更新 `build.sh` 自动编译打包内置驱动与安装/卸载脚本。

## v1.3.2

- 校准设置界面遥控器示意图上所有按钮圆圈的坐标与尺寸，使方向键、OK、返回、语音助手、Home、静音、YouTube、NETFLIX、电源、减号、输入源与侧边音量键完全对齐底图。
- 微调底部小按键和侧边音量键的点击热区大小，避免相邻按钮热区重叠。

## v1.3.1

- 修复发送修饰键（Control / Option / Command / Shift）时未写入底层设备修饰位（`NX_DEVICE*KEYMASK`）的问题，解决微信输入法将模拟按下误判为松开、导致遥控映射无法触发语音输入的问题。
- 修复 `Option` 修饰键默认使用右 `Option`（`61`）而非左 `Option`（`58`）的问题，并在录入和发送组合键时保留左/右修饰键区分。
- 更新微信输入法语音配置识别器（`WeTypeVoiceDetector`），读取 `keyCodes` 时同步保留左/右修饰键对应的设备掩码位。

## v1.3.0

- 新增 RemoteTalk App 图标，并同步显示在设置窗口和软件包中。
- 默认选中“返回”按钮，方便快速配置微信按住说话。
- 增加“方案 A”说明：直接使用系统麦克风，不使用虚拟麦克风，遥控器只触发快捷键。
- 明确自动识别只针对微信输入法，其他输入法可手动录入快捷键。
- 修复微信输入法 MMKV 文件更新后无法刷新识别的问题。
- 改进构建脚本：干净输出 App 包、自动复检签名并生成 ZIP 发布包。
- 清理 Finder 元数据，发布包只包含运行所需文件。
