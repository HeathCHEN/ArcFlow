# ArcFlow

ArcFlow 1.0.0 以 SmartZip 4.16.0（build 174）为行为基线，使用 C# / .NET Framework 4.8、WPF 设置与预览、WinForms 交互宿主。不是旧版逐项复刻。

### 能力矩阵

| 状态 | 使用边界 |
| --- | --- |
| 已实现 | 分卷归一与批内并行、交互解压与检查、预览规则投影、条件式 bsdtar/WinRAR 回退、外部主密码库读写及额外候选、任务控制、下载监视和登录自启。 |
| 有限支持 | 资源管理器多选需要重新应用旧菜单；无可量化数据的步骤只显示阶段和耗时，暂停在检查点生效。网络复制仅在本次任务内重试特定读取错误。预计结构受预算和可读性限制。 |
| 不提供（有意差异） | 不自动更新或回滚，不依赖 7zG 原生进度窗，不复用旧版内部启动参数。下载监视静默只管监视；完成通知优先打开产物位置。 |
| 需后续 | 原生速度/百分比、逐子任务冻结、跨进程断点续传和完整复现旧版预览的所有交互目前不可用。 |

完整边界见 [功能说明](packaging/功能说明.md)、[配置键状态](ini.md) 和 [脚本接口](packaging/ArcFlow-Agent.md)。设置语言 `zh-CN` / `en` 同时用于后续交互任务；语言切换会重启已启用的监视。既有快捷方式和注册表标签不会自动改写。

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
# 建议用 -OutputRoot 指向全新临时目录，避免触碰已有绿色版或发布目录
pwsh -NoProfile -File .\build.ps1 -OutputRoot "$env:TEMP\arcflow-build"
```

只构建并打包、不运行测试：

```powershell
pwsh -NoProfile -File .\build.ps1 -NoRun -OutputRoot "$env:TEMP\arcflow-build"
```

只编译到临时目录、不打包（回归测试推荐方式，测试程序会复制到隔离沙盒）：

```powershell
pwsh -NoProfile -File .\build.ps1 -NoRun -NoPackage -OutputRoot "$env:TEMP\arcflow-build"
```

指定本机已有的 7-Zip ZS 目录：

```powershell
pwsh -NoProfile -File .\build.ps1 -NoRun -SevenZipSource 'D:\Tools\7-zip-zstd' -OutputRoot "$env:TEMP\arcflow-build"
```

构建完成后：

- 构建先写入 `OutputRoot\.build-<运行号>` 临时 staging 目录；同版本重建不会覆盖或删除已有 `Releases\ArcFlow_<版本>` 与 `.zip`，而是生成带唯一后缀的新目录
- 发布目录：`Releases\ArcFlow_1.0.0\`（可直接双击其中的 `ArcFlow.exe` 使用）；只有通过测试与最终 ZIP 验收（未指定 `-NoRun`）后，`Releases\latest` Junction 才切换到新目录
- 最新版链接：`Releases\latest\` 是指向本次构建发布目录的目录联接（Junction）；快捷方式可固定指向 `Releases\latest\ArcFlow.exe`
- 发布压缩包：`Releases\ArcFlow_1.0.0.zip`（构建脚本会输出 SHA-256）
- 中间产物与测试程序仍在 `artifacts/`，不会混入发布目录；发布目录内如有普通文件 `Releases\latest` 而非 Junction，构建会停止并提示人工处理，不会删除它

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
# 纯逻辑组（无子进程、无引擎、无桌面）：配置/卷组/预览/设置/任务日志/Pipeline 等
pwsh -NoProfile -File .\tools\run-regression.ps1 -Profile pure -Strict

# 纯逻辑 + 隔离引擎/CLI 组；需要指向 7-Zip（含同目录 7z.dll）
$env:ARCFLOW_TEST_7Z = 'C:\path\to\7z.exe'
pwsh -NoProfile -File .\tools\run-regression.ps1 -Profile headless -Strict

# 发布说明截断、同版本保留旧目录与 Junction 验收契约
pwsh -NoProfile -File .\tools\test-release.ps1

# 桌面 WPF 冒烟：只能在一次性隔离 Windows 桌面/VM 上显式运行
pwsh -NoProfile -File .\tools\run-regression.ps1 -Profile ui -IsolatedDesktop -Strict
```

测试程序以 `PASS=<n> FAIL=<n> SKIP=<n>` 汇总；`--strict`/`-Strict` 把任何 SKIP 也视为失败。回归脚本默认使用全新临时构建根和隔离沙盒，不读取或修改真实用户配置、真实桌面发布目录或真实回收站；缺少引擎时相关用例明确记为 SKIP，不冒充通过。桌面 UI 冒烟必须显式传 `-IsolatedDesktop`，脚本会拒绝在普通桌面运行。

## CI 与发布

- `.github/workflows/release.yml`：推送 `v*` tag 时触发（tag 必须与 `src/ArcFlow.Cli/AssemblyInfo.cs` 的 `AssemblyInformationalVersion` 一致）。校验版本与 `packaging/更新说明.txt` 中对应版本段落，执行 `tools/test-release.ps1`，在全新临时目录运行 `build.ps1 -StrictTests`（纯逻辑 + 打包 + 解包最终 ZIP 用随包 7-Zip ZS 跑引擎回归），再生成 `.sha256` 并创建 GitHub Release；Release 正文由 `tools/get-release-notes.ps1 -Version <版本>` 截取当前版本段落。
- `.github/workflows/selftest.yml`：PR / 手动触发运行纯逻辑与发布脚本检查；手动触发可选在临时目录打包并跑最终 ZIP 引擎回归，或显式开启隔离桌面 UI 冒烟。
- `.github/dependabot.yml`：每周检查 GitHub Actions 依赖更新。

原始 SmartZip 4.16 回归脚本、AHK 单测和辅助工具已归档到 `tests/smartzip-4.16/` 与 `tools/smartzip-4.16/`，详见各自目录的 `README.md`；原始回归设计文档见 `docs/smartzip-4.16/`。

## 已迁移功能

- 配置：`ArcFlow.ini` 主路径与 `SmartZip.ini` 兼容回退、首次运行自动迁移旧 `SmartZip.ini`（同目录或从旧 SmartZip 右键菜单注册表定位旧安装目录；旧文件不改动）、默认值、旧版配置迁移、配置导入/导出/重置、密码库加密与保护。
- 执行：解压、压缩、复制、检查、计划、列目录、格式/编码/预检/深层检测、信息查询；7-Zip 失败后的 WinRAR/UnRAR/bsdtar 回退。
- CLI：`x`、`xhere`、`xc`、`a`、`copy`、`o`、`t`、`plan`、`list`、`detect`、`info`、`watch`、`preview`、`xto`；统一命令/参数表与 `info` 能力清单；JSON 结果文件、退出码与任务日志逐项对账；错误前缀统一为 `ArcFlow:`。
  - 多输入按分卷组去重，同批并行解压（`--parallel=0` 按 CPU 核数、最多 8；`1` 串行；`2..64` 限并发）。右键菜单需在设置中重新注册以启用 Explorer 多选聚合；发送到快捷方式直接传多路径。右键、设置拖入保留交互，下载监视静默设置不会影响它们。
  - 升级时仅替换程序不会更新已有注册。核对设置页的勾选与名称后重新应用：智能解压、预览分别使用 `"…\ArcFlow.exe" --shell x "%1"`、`"…\ArcFlow.exe" --shell preview "%1"`，设置入口仍为 `"…\ArcFlow.Settings.exe" --standalone`。仅当前前台资源管理器选区包含点击项时聚合，否则处理点击项。
  - `xc` 未给代码页时、`xto` 和 `preview` 需要桌面交互。桌面压缩、复制、超过 10 MiB 的检查使用可按 Esc 取消的进度窗；检查汇总独立于解压摘要。脚本请传 `--notify=off` 或 `--result`。自动更新与回滚已移除，关于页打开 GitHub 发布页。
  - 右键解压和非静默监视解压共用实时流水线窗口，随 `appearance` 和 `language` 切换。横向轨道中央是当前工位，左侧是已走过的步骤，右侧是后续步骤；滚轮可回看，进入下一步自动跟随。悬停下方圆点可看各步骤状态。窗口显示压缩包、嵌套层、密码候选序号和耗时；按 Esc 或取消请求停止。`hideRunSize` 只控制进度窗（0 表示始终显示），不关闭密码输入或结果提示。
  - 解压百分比来自 7-Zip 当前层的实时输出。可读目录提供总量，`≈` 表示按百分比估算的已解大小；速度和剩余时间为估计值。跨卷布局和复制按实际写入计数。不同层和阶段单独计量，无法量化时不显示进度条。
  - 主动解压遇到同一文件的未关闭窗口时，可查看原窗口或继续；仍在执行的解压会串行等待。预计目标已有同名产物时会先询问，继续后自动编号，不覆盖原件。目录不可读时，在暂存完成、提交前核对。`--result`、`--notify=off` 和下载监视不询问同名冲突。
  - 设置窗口按安装路径复用；`--task-list` 导航至任务页。运行中的 CLI 批次按秒刷新，控制信号在任务检查点处理，取消交给引擎作业和暂存清理逻辑；不是强制挂起任意进程。任务日志不会保存明文密码；仅在已有匹配的保护库凭据时封存，可用当时的库密码解锁。导出配置会把未加密的外部密码库合入备份，请妥善保管。
- 任务日志：解析/格式化/兼容旧分隔符/筛选/密码条目/阶段解析；`x`、`a`、`copy`、`t` 等任务写入；覆盖成功/部分成功/失败/取消/跳过状态与日志写入警告，重试按记录参数和输入往返且不恢复密码。
- 下载监视：状态记录、扫描/稳定等待、重复/失败记录、清理、按卷匹配、文件系统监听 + 轮询回退、互斥/所有权、宿主启动/停止与状态显示；支持只提示模式、通知/链路/进度开关、自身产物识别、跨重启去重与不可读子目录降级。
  - 下载监视行为：恢复旧版内容识别候选（伪装后缀/PE SFX/排除 Office 等容器/浏览器临时文件/占用等待）；`watchAuto=0` 弹出“发现可解压的文件”窗口（立即解压/稍后，稍后记录 prompted 并在改为自动后重新处理）；锁占用立即取消并记录跳过、不重试；`watchSilent=0` 显示进度/密码/解锁/结果摘要、`watchSilent=1` 仅关闭交互窗；`watchInProgressMark` 当前层 `.解压中` 标记与任意遗留恢复；完整待补分卷状态机（嵌套缺卷/补齐续解/组指纹去重）；解压完成与复制完成分阶段通知及 watcher 退出后仍可点击的独立通知宿主。
- 预览：后台串行会话、手动解锁密码在提取/打开/智能解压间复用（仅在当前窗口会话内）、选中项暂存后按冲突编号提交不覆盖、切包代数隔离与旧回信丢弃、树/探测预算按包重置、列表缓存命中与失效、直接打开文件的延迟回收。
- 设置界面：常规/规则/密码库/任务/监视/预览缓存/右键菜单/关于等页面；右键菜单与发送到注册（标准 Windows 命令字符串，支持中文/空格安装路径）、经典菜单切换（注销后生效，不再结束 explorer）、拖入文件、任务重试/打开产物/复制路径等。
  - 有限支持/未提供：自动更新/回滚入口明确提示不可用并打开 GitHub 发布页；外部主密码文件已恢复旧版可读写、额外文件合并与保护前迁移（外部模式下不能直接开启密码库保护）；配置导入/重置先校验并备份，失败保留原件且不发送成功回执。
- 兼容：旧 `SmartZip.ini` / `SmartZip.log` / `%SmartZipDir%` / 旧数据目录 / 旧互斥与归属注册表均作为回退兼容，界面和主路径统一使用 ArcFlow；旧 INI 源文件在迁移/保存后保持逐字节不变。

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
