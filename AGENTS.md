# 嵌入式调试台协作约定

## 项目概述
Windows WPF 上位机，用于串口、网络、蓝牙通信调试与数据分析。

## 目录结构
- `src/DeviceDebugStudio.App` 为核心界面及视图模型。
- `src/DeviceDebugStudio.Core` 维护协议、设备配置与传输抽象。
- `src/DeviceDebugStudio.Infrastructure` 实现通信及持久化。
- `tests/DeviceDebugStudio.Tests` 为自动化测试。

## 构建与验证
- 在仓库根目录使用 .NET 10 SDK 执行 `dotnet build .\DeviceDebugStudio.sln -c Release`。
- 完成界面改动后执行 `dotnet test .\DeviceDebugStudio.sln -c Release --no-restore`。
- 修改布局时检查窄窗口及展开/收起状态，确保边框、滚动条和相邻控件不重叠或被裁切。
- 使用 `.\Publish-OfflinePackage.ps1` 发布。发布前如有运行中的 DeviceDebugStudio.exe，先关闭再替换稳定包。
- 用户交付只使用 `ReleasePackages\嵌入式调试台-win-x64\DeviceDebugStudio.exe`。

## 编码约定
- 界面通过 XAML 绑定视图模型，延续 MainWindow 与 MainWindowViewModel 按功能拆分的 partial 类结构。
- 通信接口放在 Core，具体实现放在 Infrastructure。

## 文档同步
- 构建或主要功能变化 → `README.md`
- 使用流程变化 → `使用说明.md`
- 发布版本变化 → `docs/CHANGELOG.md`

## 红线
1. 禁止猜测引脚、寄存器地址、时序等硬件参数。未经核实的参数必须标注“待确认”。
2. 禁止把编译通过写成实机通过。实机结论必须写明硬件版本。
3. 烧录、擦除 Flash、量产等不可逆操作必须先取得用户的明确同意。
4. 禁止修改项目声明为原厂 SDK 或第三方的目录。

## Git 约定
- 版本标识：`src/DeviceDebugStudio.App/DeviceDebugStudio.App.csproj` 中的 `Version`
