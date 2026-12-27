# ArcFlow

ArcFlow 是 SmartZip 4.16（4.16.0, build 174）的纯 C# / .NET Framework 4.8 WPF 迁移项目。

- 保留 SmartZip 的 WPF 设置界面、预览界面、主题与本地化资源；
- 运行时不再依赖 AutoHotkey；
- 保持 SmartZip 的 INI 配置、CLI 命令/参数、任务日志、下载监视记录和预览目录行为兼容；
- 所有任务、帧、扫描、密码会话、配置快照和宿主状态均归各自上下文对象所有，不使用全局可变静态任务状态；
- 对外主名称/路径为 ArcFlow，同时兼容读取旧 SmartZip 路径、占位符、日志分隔符和注册表归属标记。

## 构建

要求 Windows 自带 .NET Framework 4.8 编译器（`C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe`），无需 dotnet SDK。

```powershell
pwsh -NoProfile -File E:\localRepo\ArcFlow\build.ps1
```

只构建不运行测试：

```powershell
pwsh -NoProfile -File E:\localRepo\ArcFlow\build.ps1 -NoRun
```

构建产物位于 `artifacts/`：

- `ArcFlow.Core.dll`
- `ArcFlow.exe`（CLI/任务宿主）
- `ArcFlow.Settings.exe`（WPF 设置与预览独立宿主）
- `ArcFlow.Tests.exe`（行为回归测试）
- `ArcFlow.ini`（默认配置）

## 回归测试

```powershell
# 核心/CLI/INI/任务日志/监视/预览策略等回归
& E:\localRepo\ArcFlow\artifacts\ArcFlow.Tests.exe

# WPF 设置与预览 UI 自动化冒烟
pwsh -NoProfile -File E:\localRepo\ArcFlow\tests\ui-smoke.ps1
```

核心测试以 `ALL PASS` 结束；UI 冒烟以 `UI SMOKE PASS` 结束。

## 已迁移功能

- 配置：`ArcFlow.ini` 主路径与 `SmartZip.ini` 兼容回退、默认值、旧版配置迁移、配置导入/导出/重置、密码库加密与保护。
- 执行：解压、压缩、复制、检查、计划、列目录、格式/编码/预检/深层检测、信息查询；7-Zip 失败后的 WinRAR/UnRAR/bsdtar 回退。
- CLI：`x`、`xhere`、`xc`、`a`、`copy`、`o`、`t`、`plan`、`list`、`detect`、`info`、`watch`、`preview`、`xto`；JSON 结果文件与任务日志。
- 任务日志：解析/格式化/兼容旧分隔符/筛选/密码条目/阶段解析；`x`、`a`、`copy`、`t` 等任务写入。
- 下载监视：状态记录、扫描/稳定等待、重复/失败记录、清理、按卷匹配、文件系统监听 + 轮询回退、互斥/所有权、宿主启动/停止与状态显示。
- 预览：目录树、加密锁定与密码解锁、文件/批量/智能解压、直接打开、嵌套压缩包自动展开、内嵌/隐藏压缩包探测展开、失败回退提示。
- 设置界面：常规/规则/密码库/任务/监视/预览缓存/右键菜单/关于等页面；右键菜单与发送到注册、经典菜单切换、拖入文件、任务重试/打开产物/复制路径等。
- 兼容：旧 `SmartZip.ini` / `SmartZip.log` / `%SmartZipDir%` / 旧数据目录 / 旧互斥与归属注册表均作为回退兼容，界面和主路径统一使用 ArcFlow。

## 文档

- [docs/state-ownership.md](docs/state-ownership.md)
- [docs/migration-plan.md](docs/migration-plan.md)
