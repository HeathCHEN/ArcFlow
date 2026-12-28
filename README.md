# ArcFlow

ArcFlow 1.0.0 是 SmartZip 4.15~4.16 全部更新（基线 4.16.0, build 174）的纯 C# / .NET Framework 4.8 WPF 迁移项目。

- 保留 SmartZip 的 WPF 设置界面、预览界面、主题与本地化资源；
- 运行时不再依赖 AutoHotkey；
- 保持 SmartZip 的 INI 配置、CLI 命令/参数、任务日志、下载监视记录和预览目录行为兼容；
- 所有任务、帧、扫描、密码会话、配置快照和宿主状态均归各自上下文对象所有，不使用全局可变静态任务状态；
- 对外主名称/路径为 ArcFlow，同时兼容读取旧 SmartZip 路径、占位符、日志分隔符和注册表归属标记。

## 程序入口

- **正式入口是 `ArcFlow.exe`**：
  - 双击（无参数）或执行 `ArcFlow.exe --settings` 打开 WPF 设置窗口；
  - 命令行与任务宿主也由同一个 `ArcFlow.exe` 承担，例如 `ArcFlow.exe x "a.zip"`、`ArcFlow.exe detect "a.zip"`、`ArcFlow.exe info`。
- `ArcFlow.Settings.exe` 是设置与预览窗口的内部宿主，由 `ArcFlow.exe` 自动启动；一般不需要手动运行。
- `ArcFlow.Core.dll` 是两者共用的核心库，必须与 `ArcFlow.exe` 放在同一目录。

## 仓库与构建产物

源码仓库只包含源码、打包文档和开发/测试脚本，构建结果单独输出，不写回源码目录：

| 路径 | 用途 | 是否入库 |
| --- | --- | --- |
| `src/` | C# 源码：`ArcFlow.Core`、`ArcFlow.Cli`、`ArcFlow.App` | 是 |
| `packaging/` | 随发布包分发的文档、模板和工具 | 是 |
| `tests/`、`tools/` | 回归测试与开发脚本 | 是 |
| `docs/` | 迁移与设计文档（含 SmartZip 4.16 原始文档归档） | 是 |
| `artifacts/` | 构建中间产物和测试程序 `ArcFlow.Tests.exe`（不随发布包分发） | 否（已忽略） |
| `Releases/ArcFlow_<版本>/` | 可直接运行/分发的绿色版程序目录（`ArcFlow.exe` 为入口） | 否（已忽略） |
| `Releases/ArcFlow_<版本>.zip` | 发布压缩包 | 否（已忽略） |
| `Releases/latest` | 目录联接（Junction），始终指向最新构建的 `ArcFlow_<版本>`，入口 `Releases\latest\ArcFlow.exe` | 否（已忽略） |

## 构建

要求 Windows 自带 .NET Framework 4.8 编译器（`C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe`），无需 dotnet SDK。发布包默认会尝试通过 `tools/get-7zip-zstd.ps1` 准备 7-Zip ZS；已有本地 7-Zip ZS 目录时可用 `-SevenZipSource` 指定，避免重复下载。

```powershell
pwsh -NoProfile -File E:\localRepo\ArcFlow\build.ps1
```

只构建并打包、不运行测试：

```powershell
pwsh -NoProfile -File E:\localRepo\ArcFlow\build.ps1 -NoRun
```

指定本机已有的 7-Zip ZS 目录：

```powershell
pwsh -NoProfile -File E:\localRepo\ArcFlow\build.ps1 -NoRun -SevenZipSource 'D:\Tools\7-zip-zstd'
```

构建完成后：

- 发布目录：`Releases\ArcFlow_1.0.0\`（可直接双击其中的 `ArcFlow.exe` 使用）
- 最新版链接：`Releases\latest\` 是指向本次构建发布目录的目录联接（Junction），每次构建自动更新；快捷方式可固定指向 `Releases\latest\ArcFlow.exe`
- 发布压缩包：`Releases\ArcFlow_1.0.0.zip`（构建脚本会输出 SHA-256）
- 中间产物与测试程序仍在 `artifacts/`，不会混入发布目录

发布目录 `Releases\ArcFlow_1.0.0\` 的内容：

```text
ArcFlow.exe                  ← 正式入口（双击打开设置，也支持命令行）
ArcFlow.Settings.exe         ← 设置/预览内部宿主（由 ArcFlow.exe 启动）
ArcFlow.Core.dll
ArcFlow-default.ini.template
7-zip\                       ← 内置 7-Zip ZS（7z.exe / 7zG.exe / 7zFM.exe 等）
tar.exe                      ← bsdtar 兜底
ArcFlow-Agent.md             ← AI Agent 命令行参考
功能说明.md
使用说明.txt
更新说明.txt
ReleaseNotes.en.txt
日文乱码处理软件.exe
README.md
ini.md
LICENSE
```

## 回归测试

```powershell
# 核心/CLI/INI/任务日志/监视/预览策略等回归
& E:\localRepo\ArcFlow\artifacts\ArcFlow.Tests.exe

# WPF 设置与预览 UI 自动化冒烟
pwsh -NoProfile -File E:\localRepo\ArcFlow\tests\ui-smoke.ps1

# 分层统一入口（quick / headless / ui / full）
pwsh -NoProfile -File E:\localRepo\ArcFlow\tools\run-regression.ps1 -Profile full
```

核心测试以 `ALL PASS` 结束；UI 冒烟以 `UI SMOKE PASS` 结束；分层入口以 `ARCFLOW REGRESSION PASS` 结束。

## CI 与发布

- `.github/workflows/release.yml`：推送 `v*` tag 时触发（tag 必须与 `src/ArcFlow.Cli/AssemblyInfo.cs` 的 `AssemblyInformationalVersion` 一致）。校验版本与 `packaging/更新说明.txt` 中对应版本段落，执行 `build.ps1`（核心回归 + 打包），生成 `Releases/ArcFlow_<版本>.zip` 和同名 `.sha256`，并创建 GitHub Release，Release 正文由 `tools/get-release-notes.ps1 -Version <版本>` 从 `packaging/更新说明.txt` 提取。
- `.github/workflows/selftest.yml`：仅支持手动触发，执行 `build.ps1` 构建并跑核心回归。
- `.github/dependabot.yml`：每周检查 GitHub Actions 依赖更新。

原始 SmartZip 4.16 回归脚本、AHK 单测和辅助工具已归档到 `tests/smartzip-4.16/` 与 `tools/smartzip-4.16/`，详见各自目录的 `README.md`；原始回归设计文档见 `docs/smartzip-4.16/`。

## 已迁移功能

- 配置：`ArcFlow.ini` 主路径与 `SmartZip.ini` 兼容回退、首次运行自动迁移旧 `SmartZip.ini`（同目录或从旧 SmartZip 右键菜单注册表定位旧安装目录；旧文件不改动）、默认值、旧版配置迁移、配置导入/导出/重置、密码库加密与保护。
- 执行：解压、压缩、复制、检查、计划、列目录、格式/编码/预检/深层检测、信息查询；7-Zip 失败后的 WinRAR/UnRAR/bsdtar 回退。
- CLI：`x`、`xhere`、`xc`、`a`、`copy`、`o`、`t`、`plan`、`list`、`detect`、`info`、`watch`、`preview`、`xto`；JSON 结果文件与任务日志。
- 任务日志：解析/格式化/兼容旧分隔符/筛选/密码条目/阶段解析；`x`、`a`、`copy`、`t` 等任务写入。
- 下载监视：状态记录、扫描/稳定等待、重复/失败记录、清理、按卷匹配、文件系统监听 + 轮询回退、互斥/所有权、宿主启动/停止与状态显示。
- 预览：目录树、加密锁定与密码解锁、文件/批量/智能解压、直接打开、嵌套压缩包自动展开、内嵌/隐藏压缩包探测展开、失败回退提示。
- 设置界面：常规/规则/密码库/任务/监视/预览缓存/右键菜单/关于等页面；右键菜单与发送到注册、经典菜单切换、拖入文件、任务重试/打开产物/复制路径等。
- 兼容：旧 `SmartZip.ini` / `SmartZip.log` / `%SmartZipDir%` / 旧数据目录 / 旧互斥与归属注册表均作为回退兼容，界面和主路径统一使用 ArcFlow。

## 文档

- [packaging/功能说明.md](packaging/功能说明.md)
- [packaging/使用说明.txt](packaging/使用说明.txt)
- [packaging/ArcFlow-Agent.md](packaging/ArcFlow-Agent.md)
- [packaging/更新说明.txt](packaging/更新说明.txt)
- [packaging/ReleaseNotes.en.txt](packaging/ReleaseNotes.en.txt)
- [ini.md](ini.md)
- [docs/state-ownership.md](docs/state-ownership.md)
- [docs/migration-plan.md](docs/migration-plan.md)
- [docs/smartzip-4.16/README.md](docs/smartzip-4.16/README.md)（SmartZip 4.16 原始文档归档）
- [tests/smartzip-4.16/README.md](tests/smartzip-4.16/README.md)（原始回归测试归档）
- [tools/smartzip-4.16/README.md](tools/smartzip-4.16/README.md)（原始工具归档）
- [LICENSE](LICENSE)
