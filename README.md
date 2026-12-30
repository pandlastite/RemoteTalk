<img src="Resources/AppIcon-preview.png" width="96" height="96" align="right" />

# RemoteTalk

> **双平台支持**：本分支（`main`）为 **macOS 版（`v1.4.6`）**，请前往 [Releases 下载 `RemoteTalk-1.4.6.zip`](https://github.com/pandlastite/RemoteTalk/releases/tag/v1.4.6)；**Windows 10 / 11 版（`v1.4.2-win`）**请查看 [`windows` 分支](https://github.com/pandlastite/RemoteTalk/tree/windows)（单文件绿色版直达：[`dist/RemoteTalk.exe`](https://github.com/pandlastite/RemoteTalk/blob/windows/dist/RemoteTalk.exe)）。

RemoteTalk 是一个 macOS 菜单栏小工具，用于把 **Chromecast Voice Remote（G9N9N）** 的固定按键映射为键盘快捷键、媒体按键或禁用动作。

当前版本新增 **ATVV over BLE（Android TV Voice）遥控器内置麦克风桥接** 与纯 C CoreAudio 虚拟麦克风驱动 **`RemoteTalk Mic`**，可以直接使用遥控器内置麦克风语音输入，不再强依赖 Mac 自带麦克风或第三方 BlackHole。

## 功能

- **遥控器内置麦克风（ATVV over BLE）**：自动连接已配对的 Chromecast G9N9N 遥控器 `AB5E0001` 语音服务，实时解码 16 kHz / 8 kHz IMA-ADPCM 音频（含 DC 隔直、增益调节、软限幅和实时电平表）。
- **内置纯 C CoreAudio 虚拟麦克风驱动（`Driver/RemoteTalkMic.driver`）**：零 GPL 依赖（约 70 KB），声明 `kAudioDeviceTransportTypeUSB` 以兼容微信输入法、豆包输入法等工具；Output 不可成为系统默认扬声器。
- **远程桌面语音中转浮窗（`RemotePasteRelay`）**：在 Microsoft Remote Desktop Beta / 向日葵 / ToDesk 等远程桌面窗口前台说话时，自动弹出极简原生输入框接住微信输入法文字（不带起后台设置大窗口），松开后自动复制到 Mac 剪贴板（通过剪贴板共享直接粘贴到远程电脑），并可选自动发送 `Cmd+V`。
- **按键映射**：为方向键、返回、Home、OK、语音/助手、侧边音量等固定按钮设置动作，支持“按住快捷键”和“单击快捷键”，以及 Fn、Control、Option、Command、Shift 组合键录入。
- **自动切换默认输入**：收音时自动切换系统默认输入为 `RemoteTalk Mic`，松开后自动恢复原麦克风（不影响日常会议或通话）。
- 自动识别本机**微信输入法**的语音快捷键和语音输入方式。
- 显示遥控器 HID 连接状态、ATVV 音频连接状态、独占/共享监听状态和权限状态。
- 支持音量、静音、播放/暂停、上一首和下一首。

## 安装

1. 下载 `RemoteTalk-1.4.6.zip` 并解压。
2. 把 `RemoteTalk.app` 移动到“应用程序”。
3. 首次打开时，如果 macOS 提示开发者无法验证，请右键点击 App，选择“打开”。
4. 在 RemoteTalk 中分别允许：
   - 蓝牙（用于接收遥控器麦克风音频和语音键事件）
   - 辅助功能
   - 输入监控
5. 在“遥控器麦克风（ATVV 蓝牙语音）”卡片中点击 **“安装 RemoteTalk Mic 驱动”**（输入一次管理员密码即可完成安装）。

> 当前发布包使用 ad-hoc 签名，未经过 Apple 公证。更新或替换 App 后，建议在“系统设置 → 隐私与安全性”中把 RemoteTalk 的两项权限关闭再打开一次。

## 远程桌面语音输入（推荐）

在 `Microsoft Remote Desktop Beta`、向日葵、ToDesk 等远程桌面内无需开启远程麦克风重定向（保持 Mac 剪贴板共享开启即可）：

1. 确认 RemoteTalk 中 **“远程桌面语音中转浮窗（推荐）”** 已开启。
2. 若平时系统默认输入是 Mac 自带麦克风，请保持 **“收音时自动切换系统默认输入为 RemoteTalk Mic（松开恢复）”** 勾选。
3. 在远程桌面里直接按住遥控器语音键说话，底部会弹出极简原生暂存框接住微信输入法文字；松开后自动复制到剪贴板并交回焦点。
4. 如希望连粘贴都自动完成，可勾选 **“复制到剪贴板后自动发送 Cmd+V 粘贴到远程桌面”**。

## 微信按住说话快速配置

1. 确认遥控器已通过蓝牙连接到 Mac。
2. 打开 RemoteTalk，在左侧遥控器示意图中选择“语音 / 助手”（或“返回”）。
3. 将按钮动作设为“按住快捷键”。
4. 点击“使用微信快捷键”，或录入微信输入法中实际使用的语音快捷键。
5. 打开一个微信聊天输入框（或在远程桌面内直接使用语音中转浮窗）。
6. 按住对应按键开始说话，松开后结束。

RemoteTalk 会自动读取**微信输入法**的语音设置；如果读取失败，请点击“刷新识别”。

## 其他输入法

当前版本的自动识别**只针对微信输入法**。如果使用其他输入法，请自行查询该输入法的语音输入快捷键，然后在 RemoteTalk 中选择“录入”并按下对应组合键。RemoteTalk 不限定语音识别引擎，最终由你选择的输入法完成识别。

## 自定义按键

- 点击遥控器示意图中的圆圈选择按钮。
- 在右侧选择动作。
- 快捷键动作可以点击“录入”，然后按下目标组合键，例如 `Fn + N`。
- “测试所选动作”可以模拟一次 0.8 秒的按住动作。
- “恢复系统默认”会移除该按钮的自定义映射。

## 常见问题

### 音量键正常，但返回键没有反应

请检查：

1. RemoteTalk 是否显示“遥控器已连接”。
2. “辅助功能”和“输入监控”是否都已授权。
3. 是否还有其他应用正在独占遥控器 HID。
4. 更新 App 后，是否重新切换过两项权限。

### 为什么语音键不能直接使用

“语音 / 助手”键已通过 **BLE ATVV 语音协议**接入，不再依赖公开 HID 预设：

1. 请确保在 RemoteTalk 中开启了“启用遥控器内置麦克风（ATVV over BLE）”并允许**蓝牙权限**。
2. 等待 ATVV 连接状态显示为“就绪”，然后点击左侧示意图中的 **“语音 / 助手”** 圆圈绑定动作（如“按住快捷键 → 使用微信快捷键”）。
3. 如果某批次固件不响应，也可以改用返回、Home 或 OK 等 HID 按键作为触发键。

### 能否使用遥控器自己的麦克风

可以。RemoteTalk 已内置 **ATVV over BLE** 协议栈与纯 C **`RemoteTalkMic.driver`** 虚拟麦克风驱动：

1. 在 RemoteTalk 设置中打开“启用遥控器内置麦克风（ATVV over BLE）”，并允许蓝牙权限。
2. 点击 **“安装 RemoteTalk Mic 驱动”**（需要一次管理员密码；驱动会安装到 `/Library/Audio/Plug-Ins/HAL/RemoteTalkMic.driver` 并重启 `coreaudiod`）。如需卸载，可在同一区域点击“卸载驱动”，或运行 `Driver/uninstall_driver.sh`。
3. `RemoteTalk Mic` 驱动已就绪后即可直接使用，不依赖第三方虚拟声卡。
4. 注意：部分 macOS 安全策略可能拦截 ad-hoc 签名的 HAL 插件；如果安装并重启 `coreaudiod` 后系统仍未列出 `RemoteTalk Mic`，请使用 Developer ID 或本地受信任代码签名证书重新运行 `Driver/build_driver.sh` 后安装。

### 隐私说明

RemoteTalk 不上传音频，也不访问网络。它只在本地读取微信输入法中与语音快捷键有关的设置项，用于识别快捷键和语音输入方式。

## 从源码构建

需要 macOS 13+、Apple Silicon 和 Swift 工具链。

```sh
./build.sh --package
```

构建结果：

- `RemoteTalk.app`
- `dist/RemoteTalk-1.4.6.zip`

## 已知限制

- 仅支持固定型号 `G9N9N`。
- 当前发布包仅包含 Apple Silicon（arm64）版本。
- 独立“−”键不在当前可确认的 HID 预设中；“语音 / 助手”键已通过 BLE ATVV 协议（`0x08` / `0x00`）接入。
- 内置 `RemoteTalkMic.driver` 默认使用 ad-hoc 签名；若 macOS 版本拦截 ad-hoc HAL 插件，需使用受信任签名证书重新构建驱动。
- 自动识别快捷键只针对微信输入法，其他输入法需要手动录入。
- App 使用 ad-hoc 签名，未经过 Apple 公证。
