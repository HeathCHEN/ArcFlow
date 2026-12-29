# ArcFlow 修复报告（整合收尾）

- 基线：`e5e0e98`（`master`）
- 整合分支：`HeathCHEN/arcflow-audit-astra`（未合并 master、未部署、未 push、未 force push）
- 工作区：`C:/Users/Administrator/orca/workspaces/ArcFlow/arcflow-audit-astra`
- 原始评审保持原样：`AUDIT_REPORT.md`、`ARCHITECTURE_REVIEW.md`、`DESIGN_PATTERN_REVIEW.md`（本轮未修改内容，已随文档提交纳入版本库以便追溯）。
- 本报告与 `FIX_PLAN.md` 同步更新；代码、测试、计划、文档均已提交到整合分支本地。

## 1. 完成度统计

| 范围 | 已修/已整合 | 部分修 | 未修 | 说明 |
|---|---:|---:|---:|---|
| High H01–H10 | 10 | 0 | 0 | 全部实现并有自动化验证 |
| Medium M01–M21 | 20 | 1 | 0 | M21 代码/单测已修，隔离桌面注册表菜单实测未跑 |
| Low L01–L03 | 2 | 1 | 0 | L03 假成功与错误前缀已修；新宿主文案未全部补入英文资源表 |
| 架构 A1–A8 | 7 | 1 | 0 | A7 重型监视/预览已移出 UI 线程；配置文件/密码库同步小 I/O 仍在 UI 线程 |
| 模式 P1–P9 | 9 | 0 | 0 | P9 保留公开兼容字段并去掉已证实无用的内部字段/假对象 |
| 合计（报告项） | 46 | 3 | 0 | 无整项未修；剩余风险见第 6 节 |

K/R/U 三组被中断的 WIP 已无损保存到各自分支（`7368eed`、`3aa157f`、`3d451d1`），并整合/补完到整合分支；三组分别新增了 `CliTests.cs`、`PreviewTests.cs`、`SettingsTests.cs`。Lead 的 P4 已完整落在 `71f05f2`/`4cb7bd8`，本轮补充了跨组联调、测试断言修正、7-Zip 26 时间格式兼容与文档收尾。

## 2. 提交与文件映射

| 提交 | 内容 |
|---|---|
| `03649eb` | 计划与验收矩阵 |
| `71f05f2` | P4 流水线：查询副本、观察者异常隔离与 `ObserverFault`、不可变 `PipelineProgress`、异类子帧显式校验、时序/条件求值测试 |
| `4cb7bd8` | 产品版本 `ProductInfo.Release` 与旧配置基线 `ConfigRevision=174` 分离，更新 ini/state-ownership 文档 |
| `d221ca7` `1bc0ae1` | C：配置锁内重读/合并/原子替换、导入/重置校验备份、旧 INI 只复制不修改、密码库快照与外部主/附加文件去重、schema 冻结 |
| `2285c76` `a32ddf9` `eaf1aa3` `d06f74e` `b52abca` | W + X：监视所有权/协作停止/策略刷新/整组去重/输出身份；固定正式回收站并注入替身；引擎取消终态/回退独立暂存；批次协调/嵌套预检/复制跳过/重名上限/延迟回收/落盘提交 |
| `8f537e7` | B：临时 staging 构建、同版本保留旧目录、Junction 仅在 ZIP 验收后切换、回归隔离、`test-release.ps1`、工作流与版本说明截断 |
| `57424df` | V：不可变卷快照与 `BuildVolumeGroups` 一次目录索引、缺尾/100 卷/孤儿卷/空卷、探测与列表代码页 |
| `43fab4d` | Lead 联调修复：CLI/Core 分卷选中来源与回收授权、监视目录批量索引、乱码步骤日志、帧临时短路径、7z 加密头探测退出码、`--task-list` 与配置基线、行为变更断言调整 |
| `8057abe` | K 整合：`CliArguments`/`Desktop` 拆分、统一命令与参数表、批次分组与目标、info/result 契约、压缩校验先于 `-sdel`、任务日志状态/重试摘要、通知/托盘/任务页入口 |
| `21e1dd7` | R 整合：`PreviewEngine`/`PreviewNativeArchive`/`PreviewTree`/`PreviewWorkspace`/`PreviewListingCache`、后台串行预览宿主、暂存冲突提交、解锁复用、缓存与延迟回收；修正 `Program.RunStandalonePreview` 新接口接线和 `ask-password` 回执 |
| `8ff0533` | U 整合：`SettingsSaveRequest`/`SettingsFieldAdapter`/`ShellTaskRetry`、配置保存/导入/重置走 C 接口、密码外部来源只读、后台监视队列、任务重试与刷新、菜单标准命令字符串、更新/回滚改为发布页提示 |
| `4555a0b` | 最终联调：CLI 分卷 `SelectedSources` 绑定、恢复 Shell 标签旧名兼容、7-Zip 26 时间字段归一化为秒精度、设置窗口处理 `watch-busy`/`watch-idle`；新增 CLI/预览/设置测试并修正旧错误前缀断言 |
| `4797e17` | 文档与计划状态：README 能力边界/构建测试命令、ArcFlow-Agent/ini/功能说明/使用说明差异说明、FIX_PLAN 状态、纳入只读原始报告 |
| 本报告提交 | 新增 `FIX_REPORT.md` |

## 3. 逐项验收清单

> 验证列中“纯逻辑”对应 `ArcFlow.Tests.exe pure --strict`，“引擎”对应 `ArcFlow.Tests.exe engine --strict`（隔离目录、临时沙盒、系统 7-Zip 19 与随包 7-Zip ZS 26.05 均跑过）。

### High

| 编号 | 状态 | 主要文件 | 提交 | 验证 |
|---|---|---|---|---|
| H01 | 已修 | `UI/PreviewStandaloneHost.cs`、`Core/Preview/PreviewEngine.cs`、`Core/Extraction/ExtractionBatch.cs` | `21e1dd7` `4555a0b` | 引擎：预览选中文件/批量暂存后提交，同名文件自动编号且原文件不变；`PreviewEngine` 冲突测试与 `CommitPreview` 单测 |
| H02 | 已修 | `Core/Watch/WatchOwnership.cs`、`UI/SettingsStandaloneHost.cs` | `2285c76` `8ff0533` | 纯逻辑：假 owner PID-only/旧版/不同安装目录均拒绝停止与刷新；`OwnsWatcher` 单测；代码中无按名 `Kill` 旧监视路径 |
| H03 | 已修 | `Core/Extraction/ExtractionBatch.cs`、`ExtractionService.cs`、`WatchServiceCore.cs`、`Cli/Program.cs` | `eaf1aa3` `d06f74e` `8057abe` | 纯逻辑：手动锁与监视非阻塞 `Busy`、冲突编号、目录合并；CLI/监视共用同一 Core 批次入口 |
| H04 | 已修 | `Core/Extraction/ExtractionService.cs`、`ExtractionBatch.cs` | `d06f74e` | 纯逻辑：嵌套布局清空/失败时内层保留且不回收，仅提交成功的帧产物进入回收计划 |
| H05 | 已修 | `Core/Watch/WatchServiceCore.cs`、`WatchServiceHost.cs`、`UI/SettingsStandaloneHost.cs` | `2285c76` `b52abca` `8ff0533` | 纯逻辑：运行中关闭 `delSource`/`delAfterCopy` 后下一包保留、重启后新策略生效、`StillCurrent`/`CanRecycle` 删除前复核 |
| H06 | 已修 | `Core/Archives/ArchiveDetect.Split.cs`、`WatchDiscovery.cs`、`Core/Extraction/ExtractionBatch.cs`、`Cli/CliArguments.cs` | `57424df` `43fab4d` `8057abe` `4555a0b` | 纯逻辑+引擎：多选同组只生成一个任务/计划项；CLI 选中来源保留；Core 替身验证仅明确选中全部分卷才逐卷回收；无真实回收站操作 |
| H07 | 已修 | `Core/Watch/WatchDiscovery.cs`、`WatchStatePersistence.cs`、`WatchServiceCore.cs` | `2285c76` `b52abca` `43fab4d` | 纯逻辑：输出/复制/部分成功/中间产物登记，跨三次扫描与重启不重入；替换文件重新成为候选；目录索引接受后下载的新文件 |
| H08 | 已修 | `Core/Util/FileIo.cs`、`Core/Config/ConfigService.cs`、`IniDocument.cs`、`Passwords/PasswordLibraryStore.cs` | `d221ca7` `1bc0ae1` | 纯逻辑：锁内重读合并两实例交错保存、替换失败保留恢复副本与原文件、内存快照不更新、回调中止回滚 |
| H09 | 已修 | `Core/Config/ConfigTransfer.cs`、`UI/SettingsStandaloneHost.cs`、`SettingsPersistence.cs` | `d221ca7` `8ff0533` | 纯逻辑：导入/重置先校验再备份，备份碰撞/无法替换终止且原件不变；宿主通过 `ImportWithBackup`/`ResetWithBackup` 并在成功后重新加载，错误回执带失败信息；桌面弹窗未实测 |
| H10 | 已修 | `build.ps1`、`tools/release-helpers.ps1`、`run-regression.ps1`、`workflows/*.yml` | `8f537e7` | 脚本：`tools/test-release.ps1` 12 项 PASS（同版本旧目录/旧 ZIP/备份文件保留、未验收不切换 latest、普通 latest 目录阻止发布、缺 DLL 引擎拒绝）；完整打包构建通过 |

### Medium

| 编号 | 状态 | 主要文件 | 提交 | 验证 |
|---|---|---|---|---|
| M01 | 已修 | `Core/Archives/ArchiveDetect.Split.cs`、`Core/Watch/WatchDiscovery.cs`、`Cli/Program.cs` | `57424df` `43fab4d` `8057abe` | 纯逻辑+CLI：缺尾数字卷 plan 阻塞，补齐后重开；监视 pending/补卷/签名变化重试 |
| M02 | 已修 | `ArchiveDetect.Split.cs`、`EmbeddedArchive.cs`、`ExtractionService.cs` | `57424df` `d06f74e` | 纯逻辑：99/100 卷跨百连续、空 100 卷并入并改变签名；嵌套不完整分卷组在引擎前阻断 |
| M03 | 已修 | `Core/Watch/WatchStatePersistence.cs` | `2285c76` `b52abca` | 纯逻辑：5001 条状态与输出身份完整持久化/重读三轮 |
| M04 | 已修 | `Core/Watch/WatchServiceCore.cs`、`WatchDiscovery.cs`、`UI/SettingsWindow.cs`、`UI/SettingsStandaloneHost.cs`、`ini.md`、文档 | `2285c76` `b52abca` `8ff0533` `4797e17` | 纯逻辑：只提示模式每包只提示一次且写记录、`watchNotifyEnabled=0` 仅静默通知、提示/开始/完成/复制/链路事件；`watchInProgressMark` 按报告要求禁用并在设置页/文档明确说明，旧键保留兼容，仅恢复已登记标记（未登记 `.解压中` 文件保留） |
| M05 | 已修 | `Core/Watch/WatchServiceHost.cs`、`WatchOwnership.cs`、`Core/Extraction/Execution/*` | `2285c76` `eaf1aa3` | 纯逻辑：慢任务停止超时保留所有权与 PID/模式文件，取消回调贯穿后协作停止，取消为终态且不回退/复制/删除 |
| M06 | 已修 | `Core/Watch/WatchDiscovery.cs`、`WatchServiceHost.cs` | `43fab4d` `b52abca` | 纯逻辑：不可读子目录记录日志且同根可读兄弟仍处理；UNC/轮询降级路径代码审计 |
| M07 | 已修 | `Cli/CliArguments.cs`、`Cli/Program.cs`、`Core/Compression/CompressionService.cs` | `8057abe` `4555a0b` | 引擎+CLI：`xhere`/`x --output=source` 对中文/空格多目录各自解析目标；`a` 默认取首个输入父目录而非 cwd；压缩输出目录由 Core 方法统一 |
| M08 | 已修 | `Core/Extraction/ExtractionBatch.cs`、`Cli/Program.cs` | `d06f74e` `8057abe` | 纯逻辑：批次任一错误/跳过/取消保留全部源包与中间产物；CLI 汇总后统一决定 allowRecycle |
| M09 | 已修 | `Cli/CliArguments.cs`、`Cli/Program.cs`、`Core/Extraction/ExtractionService.cs`、`Archives/ArchiveDetect.Detect.cs`、`ArchiveListService.cs` | `8057abe` `4555a0b` `57424df` | 引擎+CLI：参数表绑定 `code-page`/`as-ext`/`precheck`/`notify`/`open-folder`/`nested`/布局互斥等；GBK 文件名在 `x`/`list --code-page=936` 正确解码；`--parallel` 非 1 明确退出 2；`xc --result` 缺代码页退出 2；空间预检进入请求 |
| M10 | 已修 | `ExtractionService.cs`、`Execution/FallbackExtraction.cs` | `d06f74e` `eaf1aa3` | 纯逻辑：INI 排除/删除/重命名规则进入引擎参数；fallback 使用独立干净暂存并共享规则；`rules=off` 仍保留 CLI 显式排除/重命名 |
| M11 | 已修 | `Core/Extraction/OutputCommit.cs`、`ExtractionService.cs` | `d06f74e` | 纯逻辑：仅名称冲突错误重试且上限 1000；磁盘满等原始错误带目标路径立即返回 |
| M12 | 已修 | `ExtractionService.cs`、`OutputCommit.cs`、`ExtractionBatch.cs` | `d06f74e` | 纯逻辑：复制目标在源内/部分跳过/取消时保留所有本地结果；独立 copy 创建目标前校验 |
| M13 | 已修 | `ExtractionService.cs`、`Cli/Program.cs`、`Core/Tasks/TaskLogWriter.cs` | `d06f74e` `8057abe` `43fab4d` | 引擎+CLI：复制跳过进入 `skips`、状态为 `partial`、退出码 1；乱码改名后本地/复制/输出路径一致；逐项 JSON 与磁盘对账 |
| M14 | 已修 | `Cli/Program.cs`、`Cli/CliArguments.cs` | `8057abe` `4555a0b` | 引擎+CLI：`info --result` 写出同一 JSON（含 build、引擎版本、命令/别名/选项表），已存在/无父目录/未知选项/位置参数均退出 2 |
| M15 | 已修 | `Core/Compression/CompressionService.cs`、`Cli/CliArguments.cs` | `8057abe` `4555a0b` | 引擎+Core：多输入含缺失路径时在启动 7-Zip 前失败，`--delete-source=on` 不删除有效源；校验 tar 密码/级别、zip+7z 专用选项、加密头需密码、多文件夹自定义名称 |
| M16 | 已修 | `Core/Preview/PreviewEngine.cs`、`PreviewNativeArchive.cs`、`UI/PreviewStandaloneHost.cs` | `21e1dd7` | 引擎：AES ZIP 与头加密 7z 手动解锁后列表/选中提取/智能解压复用会话，错误密码返回锁定；密码仅在进程内回调，不写入参数文件/缓存；提取结果不含密码字段 |
| M17 | 已修 | `UI/PreviewStandaloneHost.cs`、`UI/Program.cs`、`Core/Cache/PreviewListingCache.cs`、`Core/Preview/PreviewWorkspace.cs`、`PreviewTree.cs` | `21e1dd7` `4555a0b` | 纯逻辑+引擎：预览 I/O 在后台单消费者线程执行，切包代数隔离旧回信；缓存命中/源变化/设置变化/加密不缓存/取消单测；临时产物释放与延迟回收（保留被改动文件）；桌面 UI 自动化未运行 |
| M18 | 已修 | `Core/Passwords/PasswordSession.cs`、`PasswordLibrary.cs`、`PasswordLibraryStore.cs`、`UI/SettingsStandaloneHost.cs`、`SettingsPasswordLibrary.cs` | `d221ca7` `8ff0533` | 纯逻辑：`passProbeEnabled=0` 不读库、只用手输；外部主文件+附加文件去重顺序；设置宿主外部主文件只读查看/导出，拒绝写入且不改原文件 |
| M19 | 已修 | `Core/Util/PathUtil.cs`、`Config/ConfigMigration.cs`、`ConfigBootstrapper.cs` | `d221ca7` | 纯逻辑：路径查询无副作用；仅 `SmartZip.ini` 时先复制到 `ArcFlow.ini` 并记录迁移标志，旧文件逐字节不变；仅转换明确路径键，保留自定义规则/密码文本 |
| M20 | 已修 | `Core/Shell/ShellTaskRetry.cs`、`Core/Tasks/TaskLog.cs`、`TaskLogWriter.cs`、`UI/SettingsStandaloneHost.cs`、`SettingsWindow.cs` | `8057abe` `8ff0533` `4555a0b` | 纯逻辑：任务列表为失败/部分成功/取消/中断且有完整结构化参数的任务启用重试；宿主按代次拒绝过期重试、先校验源存在；`ShellTaskRetry` 往返全部允许选项与代码页但拒绝密码/相对路径；拖入完成刷新列表；重试实际启动进程未端到端拉起（避免在测试中启动真实任务），参数构造已单测 |
| M21 | 部分修（实现+单测完成，隔离桌面实测未执行） | `Core/Shell/ShellMenuService.cs` | `8ff0533` `4555a0b` | 纯逻辑：`CommandFor` 全部 9 项完整字符串断言，含中文/空格路径且无双引号前多余反斜杠；标签兼容旧名替换；未写入真实注册表、未做隔离桌面菜单启动实测（受隔离硬约束与无一次性桌面环境限制） |

### Low

| 编号 | 状态 | 主要文件 | 提交 | 验证 |
|---|---|---|---|---|
| L01 | 已修 | `UI/SettingsWindow.cs`、`UI/SettingsStandaloneHost.cs` | `8ff0533` | 纯逻辑：关于页移除自动更新/回滚按钮，改为“打开发布页”；宿主对 `check-update`/`install-update`/`rollback-update` 统一提示当前版本不提供并指向发布页；桌面弹窗未实测 |
| L02 | 已修 | `tools/get-release-notes.ps1`、`.github/workflows/release.yml` | `8f537e7` | 脚本：`tools/test-release.ps1` 断言当前 1.0.0 说明仅含当前段落，遇 `[4.15.58]` 等历史标题即截断 |
| L03 | 部分修（假成功/前缀已修，统一英文资源表未全覆盖） | `Cli/Program.cs`、`UI/SettingsStandaloneHost.cs`、`UI/SettingsWindow.cs`、`tests/ArcFlow.Tests/Program.cs` | `8057abe` `8ff0533` `4555a0b` | 纯逻辑+引擎：CLI 错误前缀统一 `ArcFlow:` 且旧断言已更新；丢弃/复制路径/清空日志失败返回具体原因不再假成功；宿主未知命令给出状态；新宿主文案仍主要为中文，未全部加入 TSV 英文翻译表（见剩余风险） |

### 架构评审 A1–A8

| 编号 | 状态 | 实现与验证 |
|---|---|---|
| A1 | 已修 | 批次协调入口 `ExtractionBatch` 统一组去重、卷组快照、帧提交与延迟回收；CLI/监视共用；`ExtractionTests` 覆盖批次失败、冲突、复制跳过、取消终态 |
| A2 | 已修 | 预览选中项走 `PreviewEngine.Stage` + `ExtractionService.CommitPreview`，暂存后冲突编号提交，不删源/不复制/不可用回退；智能解压走同一引擎与取消策略，仅窗口内会话复用授权（`21e1dd7`/`4555a0b`） |
| A3 | 已修 | 监视单实例/所有权/协作停止/状态机/配置刷新/产物身份分离；`WatchTests` 覆盖状态、暂停、慢停止、超时保留所有权、5001 条、补卷、跨重启去重 |
| A4 | 已修 | 配置查询无副作用、显式迁移、锁内编辑/原子替换/失败传播；宿主保存后统一入监视刷新队列，监视以应用版本回报（`d221ca7` `1bc0ae1` `8ff0533`） |
| A5 | 已修 | `build.ps1`/`run-regression.ps1`/`ui-smoke.ps1` 隔离沙盒、临时构建根、PASS/FAIL/SKIP、strict、随包引擎与 ZIP 验收；`8f537e7` + 本轮完整打包/严格测试验证 |
| A6 | 已修 | `VolumeSnapshot`/`BuildVolumeGroups` 单次目录索引；`plan`/`list`/`t`/`detect`/`x`/监视/预览共用卷组与代码页参数；`VolumeTests` 验证目录枚举次数 1/0 与不可变快照 |
| A7 | 部分修 | 设置保存改为不可变 `SettingsSaveRequest` + 编号回执 + 字段适配器；监视操作移入后台串行队列；预览 I/O 全部移入后台单消费者并做代数隔离；宿主未知命令不再静默；但配置/密码文件保存等小 I/O 仍在 UI 线程同步执行，独立宿主任务详情“显示密码”按钮仍未接线（非本轮审查编号项，保留为已知限制） |
| A8 | 已修 | 统一 CLI 命令/选项表驱动解析与 `info`；统一结果发布与退出码；任务日志状态/失败映射与写入警告；`WatchLogStore` 复用 `WatchStateStore` 编解码/锁；`ShellMenuService.Items` 成为稳定菜单 ID；README/Agent/ini 能力与差异文档同步 |

### 模式评审 P1–P9

| 编号 | 状态 | 实现与验证 |
|---|---|---|
| P1 | 已修 | 生产入口固定 `ExtractionService.Recycle`；内部 `ExtractBatch` 接收回收委托，测试替身验证时机/失败；源码无环境变量切换永久删除 |
| P2 | 已修 | `MoveOutcome`/`MoveKind`/`FailFrame`/`PlaceSmart`/`PlaceFolder` 返回结果并分离引擎退出码与布局失败；`ExtractionTests` 覆盖同路径、放置失败、编号上限、磁盘满、改名 |
| P3 | 已修 | `SevenZipRunner` 统一进程/取消/结果分类 `AttemptKind`；`FallbackExtraction` 共享取消/规则/独立暂存；取消为终态；单测覆盖分类、取消零回退、回退链取消 |
| P4 | 已修 | `Pipeline.cs` 步骤查询返回脱离注册表副本、观察回调统一隔离并上报 `ObserverFault`、`PipelineProgress` 不可变快照、异类子帧显式抛错、保留原先选择/执行顺序；`PipelineTests` 全项覆盖（`71f05f2`） |
| P5 | 已修 | `VolumeSnapshot`/`VolumeSet`/`MakeVolumeSet` 构造时复制并暴露只读视图，`ArchiveExtensions` 内置列表只读；配置 schema 条目只读数组+冻结字段；`VolumeTests`/`ConfigTests` 验证修改来源列表/旧 DTO 不影响快照 |
| P6 | 已修 | `PasswordSession.Candidates` 只读、首次出现保序去重、空密码过滤、`RecordSuccess` 历史；`ConfigTests` 验证主开关、去重、冻结、历史与候选快照 |
| P7 | 已修 | `SettingsFieldAdapter` 绑定加载/读取/订阅/失焦校验；`SettingsSaveRequest` 不可变字段与规则、序列化往返校验、编号回执匹配；`SettingsTests` 覆盖数字自动值往返、无效恢复、多实例保存、按 ID 错误关联（桌面 UI 自动化未跑） |
| P8 | 已修 | `PreviewTree` 统一父容器与索引，分页 token 与嵌套展开同步；`PreviewBudget` 每次载入独立预算并区分尝试/展开；`PreviewTests` 验证父子/索引一致、重复展开拒绝、取消、预算边界；切包不串树由宿主代数+测试验证 |
| P9 | 已修 | `TaskLogWriter.BuildEntry` 取代为日志伪造 `ExtractionResult`；`ArchiveCheckService` 去掉未用配置字段；`SevenZipGExe`/`CurrentDir` 等公开字段保留并注明兼容用途；未删除公开表面 |

## 4. 构建与测试记录（真实执行）

所有构建输出均在进程新建的临时目录执行；未在 `E:/localRepo/ArcFlow`、真实绿色版目录、`F:\系统软件\SmartZip`、真实用户配置/回收站/注册表上写入或删除。

1. **编译整个解决方案（Core + CLI + App + Tests）**
   - 命令：`pwsh -NoProfile -File .\build.ps1 -NoRun -NoPackage -OutputRoot <全新临时目录>`
   - 结果：exit 0，生成 `ArcFlow.Core.dll`、`ArcFlow.exe`、`ArcFlow.Settings.exe`、`ArcFlow.Tests.exe`。

2. **纯逻辑 + 隔离引擎/CLI 回归（系统 7-Zip 19，临时沙盒）**
   - 命令：`$env:ARCFLOW_TEST_7Z = <临时复制的7z目录>\7z.exe; pwsh -NoProfile -File .\tools\run-regression.ps1 -Profile headless -Strict`
   - 结果：exit 0；`GROUP pure` + `GROUP engine`；`PASS=872 FAIL=0 SKIP=0`。
   - 纯逻辑组（`pure`）661 条断言；引擎/CLI 组（`engine`）211 条断言。
   - 引擎组覆盖：CLI plan/copy/info/preview/detect/extract/compress/list/check/open、7-Zip 解析、RAR5/分卷/加密/嵌套/复制跳过、监视服务核心与宿主慢停止、预览引擎（冲突编号、解锁复用、头加密 7-Zip、缓存、智能解压、切包）、回退引擎、CLI 新增联调用例。
   - 纯逻辑组覆盖：路径/INI/分卷探测/密码库/配置迁移与锁/卷组快照/目录索引/预览树与预算/预览缓存/预览工作区/设置保存请求与字段适配/设置宿主多实例与密码外部来源/监视记录/任务重试参数/任务日志/监视状态/流水线/提取批次、锁、冲突、复制和取消等。

3. **最终发布包完整验收（随包 7-Zip ZS 26.05，严格模式）**
   - 命令：`pwsh -NoProfile -File .\build.ps1 -OutputRoot <全新临时目录> -SevenZipSource <临时下载的7-Zip ZS> -StrictTests`
   - 结果：exit 0。
   - 纯逻辑严格组：`PASS=661 FAIL=0 SKIP=0`。
   - 打包：生成 `Releases\ArcFlow_1.0.0\`、`ArcFlow_1.0.0.zip`（临时目录内 SHA-256 `E18E1C1687577746F719DE1A178154ACEC6D25E8457EC5B96C2D6A62228C070E`），解包校验必需文件、拒绝用户状态/测试程序入包、随包 7-Zip ZS 校验 ZIP 完整性。
   - 解包后以随包引擎跑最终回归：`PASS=211 FAIL=0 SKIP=0`；ZIP 验收通过后才将 `Releases\latest` 切到新目录（`PASS latest -> ...`）。
   - 期间发现并修复：7-Zip ZS 26 的 `Modified` 输出带 100ns 小数，旧 `list` 精确 JSON 断言失败；已在 `ArchiveDetect.Detect.cs` 归一化为秒精度以保持旧契约（非放宽断言）。

4. **发布/构建脚本契约测试**
   - 命令：`pwsh -NoProfile -File .\tools\test-release.ps1`
   - 结果：12 项全部 PASS（说明截断、同版本保留旧包/旧文件、未验收不切换 latest、失败发布保留 latest、普通 latest 目录阻止发布、缺 DLL 引擎拒绝）。

5. **桌面 UI 冒烟**
   - 命令：未执行 `tools/run-regression.ps1 -Profile ui -IsolatedDesktop -Strict`。
   - 原因：`tests/ui-smoke.ps1` 明确要求一次性隔离交互 Windows 桌面/独立用户配置；当前会话在共享桌面环境，且硬约束禁止操作真实桌面、真实注册表和真实进程。无 UI 自动化结果，不冒充通过。
   - 受影响的验证项：M21 注册表菜单实际启动、设置/预览 WPF 窗口端到端交互、托盘气泡/任务详情弹窗；对应业务逻辑与协议已有单元/引擎测试覆盖。

### 测试断言调整说明（有报告依据）

- 将 39 条 CLI 断言中的旧错误前缀 `SmartZip:` 改为 `ArcFlow:`（L03 明确要求统一错误前缀，`packaging/ArcFlow-Agent.md` 已写 `ArcFlow:`）。
- “cli t missing input”“a missing input”由旧的泛化消息改为具体的 `ArcFlow: 输入路径不存在：`（M09/L03 要求参数校验报错具体且退出码 2）。
- `x split rar5 from second part` 调整为校验 `first` 为第一卷且 `sources` 保留用户所选第二卷（H06/V 卷组契约，`43fab4d`）。
- `x copy skips archive-like` 由旧的 exit 0 改为 `status=partial`、exit 1、`skips` 非空（M13 要求跳过原因统一登记并反映在状态/退出码，`43fab4d`）。
- 监视残留 `.解压中` 用例由“自动改名恢复”改为“未登记后缀保留原文件”（M04 要求仅恢复有任务记录的标记文件，`43fab4d`）。
- `list sample exact` 保持旧秒精度契约，由生产代码归一化 7-Zip 26 时间输出解决，而非放宽测试断言。

## 5. 新增/补齐测试概览

- `tests/ArcFlow.Tests/CliTests.cs`（新增，约 20 组断言场景）：`info --result`/参数错误、多目录 `xhere`/`x --output=source`、`a` 默认目录、强类型参数绑定、布局/并行/代码页/布尔校验、`xc` 代码页要求、分卷多选计划与执行去重、缺尾补卷、中文/空格路径、GBK 文件名代码页、压缩全量校验与 `-sdel` 保护、partial 日志/退出码/重试参数、日志写入失败警告、结果文件写入失败码 3、任务日志状态映射。
- `tests/ArcFlow.Tests/PreviewTests.cs`（新增）：安全条目、树/父子/索引/分页/嵌套展开/取消、预算边界、工作区创建/释放/打开交接/延迟回收保留改动文件、列表缓存命中/失效/设置变化/不缓存加密/取消、预览引擎密码复用顺序；引擎组覆盖冲突编号不覆盖、暂存清理、预览缓存文件、加密封锁/错误密码/正确密码、头加密 7z、请求禁用删源与回退、解锁后提取与智能解压复用、后台宿主切包不串树。
- `tests/ArcFlow.Tests/SettingsTests.cs`（新增）：字段适配器（数字自动值/无效恢复/复选/文本/下拉）、保存请求不可变与编解码/校验/匹配/持久化、双设置宿主交错保存与保存错误按 ID 关联、更新能力与未知命令提示、监视者所有权判定、外部密码来源只读/导出/拒绝写入、任务列表重试标记/代次拒绝/源校验、监视记录读写与清理、右键菜单标准命令字符串、重试参数往返与密码/成功/相对路径拒绝。

## 6. 剩余风险、未实测项与需主人决定事项

1. **真实回收站与真实进程未直接验证**：按硬约束未让 CLI `--source=delete` 操作真实回收站；回收授权与逐卷范围通过 Core 注入替身和命令行选中来源测试验证。真实 `Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin` 行为仍依赖目标 Windows 环境。
2. **桌面 UI/注册表/托盘实测未运行**：需要一次性隔离交互桌面/VM。M21 注册表右键菜单在中文/空格路径下的实际启动、设置/预览 WPF 窗口自动化、托盘通知/任务列表交互未做端到端验证；建议在隔离 VM 执行 `tools\run-regression.ps1 -Profile ui -IsolatedDesktop -Strict` 后再发布。
3. **M21 与 A7 的有限范围**：M21 注册表写入/启动实测缺失；A7 中配置/密码库保存仍在 UI 线程同步执行（文件小，未测量大密码库/慢盘卡顿），独立设置宿主任务详情“显示密码”按钮仍未接线（原有未迁移功能）。
4. **L03 英文资源覆盖**：新增宿主错误/提示文案主要中文，未全部加入 `Localization* .tsv` 英文翻译；英文界面下可能回退显示中文。统一资源表扩展未完成。
5. **M04 的 `.解压中` 标记**：按报告“未实现开关应禁用并说明”处理，未实现运行时重命名源文件；旧键兼容保留，只恢复已登记旧标记。若主人要求恢复该行为，需要另行实现并同步文档/测试。
6. **重试真实启动未端到端执行**：M20 参数往返、代次和源校验已测；测试避免在 CI/会话中真正拉起 `ArcFlow.exe` 任务。真实重试进程与日志刷新仍需隔离桌面验收确认。
7. **文档差异提示**：`packaging/功能说明.md`、`packaging/使用说明.txt` 体量很大，本轮在顶部增加了当前版本差异说明，正文仍保留 SmartZip 4.16 历史描述；README 与 `ArcFlow-Agent.md` 已按当前实现/有限支持/未提供更新。若需要逐段重写历史说明，可作为后续文档工作。
