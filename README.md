# 黑鲨 BRB02 散热控制台 · WinUI 3

> ⚠️ **非官方项目**：本项目是社区开发的第三方控制工具，与黑鲨科技（Black Shark）无任何关联，未获得其授权或认可。设备协议通过 HID 抓包与实测标定得到，"黑鲨"、设备名称等商标归其所有者。

用 **WinUI 3 / Windows App SDK** 编写的桌面控制台，用于监控并控制黑鲨 BRB02 笔记本散热底座（USB HID，VID `0xE2B7` / PID `0x7001`，固件 3.0.3 验证）。

![散热页](docs/screenshot.png)

## 功能

| 模块 | 功能 |
| --- | --- |
| **散热页** | 实时 CPU/GPU 温度（1 秒）、当前转速、温度-转速曲线（可拖拽编辑）、智能变频 / 固定转速、温控参照（CPU / GPU / 两者取高）、超速回退、温度平滑、死区与保活写入 |
| **灯效页** | 8 个模式（彩色流动/循环、呼吸、常亮、闪烁、响应、音频同步、刷新）、速度、16 级亮度（含满档）、颜色预设与自定义色、模式/开关实时下发 |
| **屏幕页** | 三格显示项配置（温度/负载/转速等）、位置微调、自定义图片上传（RGB565，流式分包）、恢复纯黑 |
| **设置页** | 开机自启（计划任务，含多级延迟与兜底）、调速参数（死区/写间隔/平滑/保活）、光斑半径、固件检查（官方装备箱）、提权重启 |
| **系统托盘** | 双击显示窗口、右键菜单、关闭收托盘、Explorer 重启自动恢复、开机自启自动收托盘 |
| **本地 HTTP API** | `127.0.0.1:18775`，供脚本/AI 读取状态与下发命令（仅本机） |
| **稳定性** | 单实例、HID 热插拔监听、指数退避重连、握手校验、崩溃转储、分阶段日志 |

## 环境要求

- Windows 10 1809（17763）或更高，**x64**
- 读取 CPU/GPU 温度需要**管理员权限**（内核驱动）；程序清单为 `requireAdministrator`，双击会弹一次 UAC
- 运行不需要预装 .NET / Windows App Runtime（self-contained 发布）
- 从源码构建需要 **.NET SDK 7.0+**

## 安装

从 [Releases](../../releases) 下载 `BlackSharkCtrl-Setup-x.y.z.exe`，运行后选择安装目录即可（默认优先非系统盘，无其他盘时安装到 `%LOCALAPPDATA%`）。

- 安装包未签名：SmartScreen 可能提示"未知发布者"，选择"仍要运行"。
- 卸载：Windows「设置 → 应用 → 已安装的应用」中找到“黑鲨 BRB02 散热控制台”卸载（会清理快捷方式、注册表项、开机自启任务）。

## 构建

```powershell
cd BlackSharkCtrl-WinUI
dotnet build BlackSharkCtrl.WinUI.csproj -c Debug
```

产物：`bin\x64\Debug\net7.0-windows10.0.19041.0\win-x64\BlackSharkCtrl.WinUI.exe`

> 输出路径带 `x64` 与 `win-x64` 两层：Windows App SDK 的 self-contained 模式不接受 AnyCPU，csproj 固定了 `Platform=x64` + `RuntimeIdentifier=win-x64`。

构建安装包（主程序 publish → 打包 payload → 单文件安装器）：

```powershell
cd BlackSharkCtrl-Installer
pwsh -File build-installer.ps1 -Version 1.0.0 -SkipSign
```

产物：`_dist\BlackSharkCtrl-Setup-1.0.0.exe`

## 目录结构

```
BlackSharkCtrl-WinUI/
├─ App.xaml(.cs)               # 应用入口、单实例、崩溃日志、LocalDumps
├─ MainWindow.xaml(.cs)        # 主界面 + 控温调度 + 本地 API 处理
├─ LightingPanel / ScreenPanel / SettingsPanel   # 三个功能页（UserControl）
├─ CurveView.xaml(.cs)         # 温度-转速曲线（Canvas 手绘，可拖拽）
├─ TrayIcon.cs                 # Win32 Shell_NotifyIcon 托盘（含 UIPI 放行、TaskbarCreated 重挂）
├─ ApiServer.cs                # 本地 HTTP API
├─ OptionDropdown.cs           # Button + MenuFlyout 下拉（替代弹出定位异常的 ComboBox）
└─ Device/
   ├─ HidNative.cs             # HID / SetupAPI P/Invoke（overlapped IO）
   ├─ BlackSharkDevice.cs      # 帧协议、命令封装、握手、标定
   ├─ TemperatureSource.cs     # LibreHardwareMonitor 封装
   ├─ FanCurve.cs              # 曲线数据 + INI 配置（原子写）
   └─ FirmwareUpdater.cs       # 官方固件清单检查
```

## 本地 API

服务只监听 `127.0.0.1:18775`，无鉴权（同一台机器上的任何进程都可访问，请勿在本机运行不受信任的网页脚本）。

| 端点 | 说明 |
| --- | --- |
| `GET /state` | 当前状态（温度/转速/模式/参数，JSON） |
| `POST /rpm?value=N` | 固定转速 N（1410–4500） |
| `POST /auto?on=1` | 智能变频开关 |
| `POST /curve?temps=..&rpms=..` | 更新曲线 |
| `POST /source?value=0|1|2` | 温控参照（CPU/GPU/取高） |
| `POST /tuning?deadband=..&interval=..&smooth=..` | 调速参数 |
| `POST /rgb?slot=..&speed=..&bright=..&r=..&g=..&b=..` | 灯效（bright 为设备值 0–100） |
| `POST /screen/black` | 屏幕恢复纯黑 |
| `POST /show` | 把主窗口带到前台 |

## 排障

- **托盘图标不显示 / 点了没反应**：确认程序所在目录没有继承“低完整性级别”标签（`icacls <目录>` 若显示 `Low Mandatory Level` 会导致托盘与本地 API 被 UIPI 拦截）；程序已对托盘消息做 `ChangeWindowMessageFilterEx` 放行。
- **CPU 温度显示 `--`**：确认以管理员运行，且系统的“易受攻击驱动阻止列表 / 内存完整性（HVCI）”没有拦截 LibreHardwareMonitor 的内核驱动；日志见程序目录 `lhm_diag.log`。
- **开机自启没起来**：程序内会创建计划任务 `BlackSharkCtrl-WinUI`（登录后 30 秒主触发 + 2 分钟/10 分钟兜底）。可在 `compmgmt.msc` 的任务计划程序库中查看；诊断日志在程序目录 `app.log`、`crash_winui.log`。
- **日志位置**：程序目录与 `%LOCALAPPDATA%\BlackSharkCtrl-WinUI\` 各一份；崩溃转储在程序目录 `crashdumps\`。

## 踩坑记录（贡献者参考）

- **unpackaged WinUI 3 缺 DDLM 会静默退出**：进程无异常、无事件日志、无 WER dump。解决：`WindowsAppSDKSelfContained=true`。
- **XamlCompiler 静默崩溃（MSB3073 / exit code 1）**：常见于 `Window.Resources` 里 `Style` Setter 用 `{StaticResource}` 引用 App 资源，或 XAML 里使用 WPF 专属属性（如 `Canvas.ClipToBounds`）。
- **托盘二次 `SetWindowLongPtr` 会栈溢出**：子类化必须幂等，注册失败重试时只重试 `Shell_NotifyIcon`，不能重复接管窗口过程。
- **低完整性级别目录**会让 `Shell_NotifyIcon` 返回 `ERROR_ACCESS_DENIED`、`HttpListener` 报“句柄无效”。
- **HID `Open` 成功 ≠ 设备在线**：必须以固件查询等握手确认；`CancelIo` 后需 `GetOverlappedResult(bWait:true)` 等内核确认再关句柄。

## 第三方组件

| 组件 | 许可 |
| --- | --- |
| [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) | MPL-2.0 |
| [HidSharp](https://github.com/IntergatedCircuits/HidSharp)（传递依赖） | Apache-2.0 |
| [Mono.Posix.NETStandard](https://github.com/mono/mono)（传递依赖） | MIT |
| Microsoft.WindowsAppSDK | Microsoft 可再分发许可 |
| .NET 7 运行时（self-contained 发布） | MIT |

详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 许可

MIT，见 [LICENSE](LICENSE)。
