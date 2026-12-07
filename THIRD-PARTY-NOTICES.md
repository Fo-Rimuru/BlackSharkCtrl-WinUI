# 第三方组件与许可证

本项目的二进制发行版包含以下第三方组件。源码仓库本身不包含这些组件的源码。

## LibreHardwareMonitorLib

- 用途：CPU/GPU 温度、负载、功耗、内存占用采集
- 版本：0.9.4（NuGet）
- 许可：**Mozilla Public License 2.0 (MPL-2.0)**
- 项目地址：https://github.com/LibreHardwareMonitor/LibreHardwareMonitor
- 说明：本项目以 NuGet 包形式引用，未修改其源码；MPL-2.0 全文见
  https://www.mozilla.org/media/MPL/2.0/index.txt

## HidSharp

- 用途：USB HID 设备枚举（LibreHardwareMonitorLib 的传递依赖）
- 版本：2.1.0（NuGet）
- 许可：**Apache License 2.0**
- 项目地址：https://github.com/IntergatedCircuits/HidSharp
- 许可证全文：https://www.apache.org/licenses/LICENSE-2.0

## Mono.Posix.NETStandard

- 用途：跨平台路径处理（LibreHardwareMonitorLib 的传递依赖）
- 版本：1.0.0
- 许可：**MIT**
- 项目地址：https://github.com/mono/mono

## Microsoft.WindowsAppSDK (Windows App SDK)

- 用途：WinUI 3 窗口、控件与运行时
- 版本：1.5.240802000
- 许可：Microsoft 可再分发许可（随 NuGet 包附带 `license.txt` / `NOTICE.txt`）
- 项目地址：https://github.com/microsoft/WindowsAppSDK

## Microsoft.Windows.SDK.BuildTools

- 用途：仅构建期使用，不随程序分发
- 许可：Microsoft 许可

## .NET 7 运行时

- 用途：self-contained 发布时随程序分发
- 许可：**MIT**
- 项目地址：https://github.com/dotnet/runtime
