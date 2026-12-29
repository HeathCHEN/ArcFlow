# ArcFlow 架构与设计评审

基线 `e5e0e98`　|　2026-12-29　|　只读静态评审。H、M、L 编号沿用同目录 `AUDIT_REPORT.md`。下文的严重度表示架构问题的处理优先级。

## 1. 总判断

**保留现有框架，建议在 Core 内分批收拢用例，不建议大重写。** 以持续发布的 Windows 便携工具、小规模维护为假设，.NET Framework 4.8、WPF、两个 EXE 加一个共享 DLL 与产品匹配。真实团队规模和未来系统支持窗口待确认。`README.md:3-17`、`build.ps1:24-59`。

| 判断对象 | 结论 | 决策 |
|---|---|---|
| 工程分层、依赖方向、独立 WPF 进程 | 对 | 共享 Core，继续隔离窗口、托盘与短命命令的生命周期 |
| 任务上下文、显式帧栈、配置快照 | 对 | 保留机制，补齐批次、引擎尝试和提交的状态归属 |
| CLI、预览、监视复用业务能力 | 勉强 | 三个入口对输入、冲突、密码、结果的解释不同，需要共享执行计划和提交规则 |
| 监视单实例与事件加轮询 | 勉强 | 保留唤醒与对账，集中配置切换、去重和停止确认 |
| 删源判定、进程退出确认、配置写入确认 | 不对 | 不允许局部成功替代整个操作已经完成的证据 |
| 行为兼容测试和发布方式 | 勉强 | 保留可执行回归，默认隔离机器状态，验收最终包后才切换版本 |

**优先明确谁有权宣布完成。** 例如 CLI 还没处理第二个输入，第一个输入就已走完回收。监视线程还可能在解压，停止流程就释放了所有权。设置保存和后台生效也被混成一次用户操作。建议明确三条约束。批次协调者独占回收决定，监视线程退出后才归还所有权，保存回执与运行中使用的配置版本分别可见。证据见 A1、A3、A4。

## 2. 现状与依赖

```text
资源管理器 / 命令行
  └─ ArcFlow.exe  (Cli，WinExe)
       ├─ 命令解析、任务组装、JSON、退出码 ─→ Core.dll
       ├─ watch 模式和 WinForms 托盘 ─→ WatchServiceHost → WatchServiceCore → ExtractionService
       └─ 启动 ArcFlow.Settings.exe  (App，WPF)
            ├─ 设置窗口 ↔ SettingsStandaloneHost → Core、监视进程控制、再启动 CLI
            └─ 预览窗口 ↔ PreviewStandaloneHost → Core 探测、直接调用引擎或启动 CLI

ArcFlow.Tests.exe → Core.dll，并启动真实 EXE
PowerShell → csc、资源与引擎打包、回归、发布目录 → GitHub Actions 发布
```

**编译依赖清楚。** 两个宿主在项目内都只引用 Core。Core 没有反向引用 WPF 或 CLI，但已包含注册表、文件、进程等 Windows 适配。对当前产品可以接受。CLI 还承担桌面入口和托盘，不能把它完全当成无界面控制台。`build.ps1:24-59`、`src/ArcFlow.Cli/Program.cs:85-129,953-1017,1026-1058,1085-1096`、`tests/ArcFlow.Tests/Program.cs:861-880`。

**运行时有两层边界。** CLI 和 WPF 之间是进程启动，正式 standalone 下窗口与宿主之间却是同进程字符串数组回调，Core 各自在进程内加载。设置可同步回调窗口，预览回信用 Dispatcher 排队。旧命名管道客户端仍存在，在当前 src 中未见配套服务端，外部消费者待验证。不可假设两个进程共享静态锁、密码会话或配置实例。`src/ArcFlow.App/UI/Program.cs:20-57,95-106,132-143,158-210`、`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:222-249,360-397`、`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:485-500`。

## 3. 做得对，值得保留

- **跨版本兼容有明确目标。** 保留 SmartZip 的 INI、命令参数、日志、监视记录、预览行为和 WPF 资源，对便携用户有直接价值。按同一组夹具对比行为的迁移计划很合适。兼容边界应放在读取、解析、序列化和迁移入口。`docs/migration-plan.md:7-18`、`README.md:5-9,104-113`。
- **单次任务和单帧已有独立上下文。** 每次 Extract 新建上下文和密码会话，栈明确表示下行、子帧和逆序返回。已有测试约束 Stop 和顺序。配置快照从文本重新构造，另有隔离测试。`src/ArcFlow.Core/Config/ConfigService.cs:9-21`。未见需要把所有 static 都改成实例的理由，当前语言和主题属于界面进程。`src/ArcFlow.Core/Extraction/ExtractionService.cs:809-818,851-858`、`src/ArcFlow.Core/Pipeline/Pipeline.cs:51-71,99-153`、`tests/ArcFlow.Tests/Program.cs:1507-1524,1564-1620`、`src/ArcFlow.App/UI/Localization.cs:33-35`、`src/ArcFlow.App/UI/SettingsTheme.cs:132`。
- **有可直接复用的局部模式。** 设置页有差量、防抖和待确认状态，路径检查用代际号拒收过期结果。内嵌包探测把候选、格式确认、切片分开，提供取消和进度入口。监视用事件唤醒加定期扫描，可应对漏事件。`src/ArcFlow.App/UI/SettingsPersistence.cs:148-245`、`src/ArcFlow.App/UI/SettingsPathCheck.cs:310-354,379-383`、`src/ArcFlow.Core/Archives/EmbeddedArchive.cs:114-131,287-315,340-352,725-746`、`src/ArcFlow.Core/Watch/WatchServiceHost.cs:108-144,164-175`。

## 4. 按严重度评审

### High · A1　帧执行结束与产物提交混淆，批次没有统一负责人　不对

- `src/ArcFlow.Cli/Program.cs:1810-1846` 逐个源调用 Extract，最后才聚合。`src/ArcFlow.Core/Extraction/ExtractionService.cs:834-865,1144-1153` 在每次调用内部折算首卷、单独跑收尾帧并判断回收。组内其他卷和后续输入的结果此时还不可知。监视单实例锁只覆盖监视宿主，手动入口没有加入同一解压互斥范围。`src/ArcFlow.Core/Watch/WatchServiceHost.cs:60-72`、`src/ArcFlow.Core/Watch/WatchServiceCore.cs:249-275`。
- `src/ArcFlow.Core/Extraction/ExtractionService.cs:884-900,1087-1096,1208-1219` 先标引擎成功，再布局。嵌套回溯按成功标记和源元数据删除内层包。最终改名 44 先于复制 40 依靠逆序 Up。根帧另有复制跳过、错误、取消判据，结果又按错误数及引擎标记计算。步骤各自只能看到部分事实。对应 H03、H04、H06、M08、M12、M13。
- `src/ArcFlow.Core/Pipeline/Pipeline.cs:111-149` 的 Stop 仅停止当前帧余下的 Down，已有子帧和已进入步骤的 Up 仍执行。异常也不会自动完成全部退栈。当前 Up 含业务副作用，不能整体移入 finally。应把无条件释放资源、成功后提交、整批完成后回收拆开，保留原有遍历语义。

### High · A2　预览成为另一套提取器，回退又改变执行条件　不对

`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:60-110,152-225,339-451,485-500` 一边维护树、密码和目的地，一边直接启动 7-Zip。单项改名、批量直出和智能解压另启 CLI 走不同路径。H01、M16、M17 都与这条分叉有关。选中条目应共用引擎、暂存与冲突处理，显式禁止继承整包删源、递归或自动复制。若智能解压仍跨进程，需明确重新授权行为，避免把密码塞进参数或日志。

`src/ArcFlow.Core/Execution/SevenZipRunner.cs:70-113,125-169` 已支持取消与可选 JobObject。`src/ArcFlow.Core/Extraction/ExtractionService.cs:984,1016,1050-1076` 的调用没有传入作业对象，已启动且非零就可能进入回退，清理失败仍复用同一暂存路径。`src/ArcFlow.Core/Execution/FallbackExtraction.cs:15-62` 另起执行器，未传递等价的取消和排除条件。M05、M10 的共同原因是引擎之间缺少一致的请求与结束原因。应区分取消、能力不支持和可尝试其他引擎的失败，每次尝试拥有独立暂存区。`src/ArcFlow.Core/Extraction/ExtractionService.cs:855-858` 两次传空观察者，现有流水线事件可先用于阶段进度，无法测量时显示阶段名。

### High · A3　监视缺少唯一的生命周期负责人　不对

1. **启动和停止。** `src/ArcFlow.App/UI/SettingsStandaloneHost.cs:86,360-397,422-438` 打开设置就可能进入停止逻辑，对当前 owner 有安装目录判断，但此前已执行旧进程清理。`src/ArcFlow.Core/Watch/WatchOwnership.cs:224-236,293-305` 包含按同名无窗口进程结束旧程序的路径。`src/ArcFlow.Core/Watch/WatchServiceHost.cs:79-94,203-232` 启动也调用该清理，停止时未验证三秒 Join 的返回值就清 PID、owner、互斥量和进度。UI 不应拥有推断进程用途或宣告退出的权力。对应 H02、M05。
2. **配置切换。** `src/ArcFlow.Core/Watch/WatchServiceHost.cs:35-54,120-144` 托盘替换 core.Config，周期和监听目录仍读宿主原快照。`src/ArcFlow.Core/Watch/WatchServiceCore.cs:33-72,249-274` 又组合初始化时的目录、引擎和当前配置。`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:1071-1112` 仅六个标量键与目录列表触发监视刷新，复制、删源等也会改变任务行为。快照自身有效，谁在何时切换快照尚无统一规则。对应 H05。
3. **发现和去重。** `src/ArcFlow.Core/Watch/WatchServiceCore.cs:128-169,212-232,276-300` 稳定等待按整组签名，持久化判断只看首卷，记录输出却没有在候选路径排除自身产物。`src/ArcFlow.Core/Watch/WatchStatePersistence.cs:108-164` 限量留存也会令已处理项重新变成候选。应把当前输入的处理状态、产物来源、可裁剪历史分开，用同一组签名判断补卷与重启。对应 H07、M01、M03。事件只提示哪里变了，最终判断以扫描事实为准。

### High · A4　读、迁移、保存和后台生效的边界重叠　不对

- `src/ArcFlow.Core/Util/PathUtil.cs:114-122` 求配置路径即触发迁移。`src/ArcFlow.Core/Config/ConfigMigration.cs:23-53` 同目录只有旧 INI 时保留旧路径，`src/ArcFlow.Core/Config/ConfigBootstrapper.cs:112-125` 每次加载都 Save，与 `README.md:106` 的旧文件不改动承诺冲突。`src/ArcFlow.Core/Config/ConfigService.cs:115-167` 打开和修改各自持锁，后者保存此前读到的文档。两个实例先后修改不同键仍可能互相覆盖。
- `src/ArcFlow.Core/Config/IniDocument.cs:254-283` 替换失败会退化为先删后移。`src/ArcFlow.Core/Util/FileIo.cs:10-49` 的文本写入吞错，结果文件另有拒绝覆盖语义。`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:950-975,1010-1028` 导入自行备份和覆盖，重置另写一套临时文件操作。`src/ArcFlow.Core/Passwords/PasswordLibraryStore.cs:25-36,60-61` 也依赖写入结果。应统一失败传播，区分替换已有配置、仅新建结果文件、可丢弃缓存三种写法。对应 H08、H09、M19。
- `src/ArcFlow.App/UI/SettingsStandaloneHost.cs:454-468,566-577` 先发 saved 再应用监视配置。应区分“设置已写入”和“监视已使用该版本”。`src/ArcFlow.Core/Passwords/PasswordSession.cs:31-72` 的会话工厂接收快照和授权是对的，但额外密码文件读取能力 `src/ArcFlow.Core/Passwords/PasswordLibrary.cs:218-240` 未见接进生产会话。建议由 Core 统一解析开关、候选来源、授权失效与读取失败，窗口只持本次授权和展示状态，避免在日志或通用结果里复制敏感内容。对应 M18。

### High · A5　回归和打包可以改变运行环境　不对

`tests/ArcFlow.Tests/Program.cs:28-31,529-533,861-880,1903-1933,2182-2188` 使用真实进程和当前用户的 owner 注册表项。测试监视采用专用互斥量且关闭 owner 注册，仍会经过 `src/ArcFlow.Core/Watch/WatchServiceHost.cs:79-87` 的旧进程清理。缺少本机 7-Zip 时有用例以 PASS 计跳过。`tests/ArcFlow.Tests/Program.cs:2356-2364` 给菜单测试单独注册表根的做法可推广。

`tools/run-regression.ps1:15-32` 改了临时环境，但默认仍以 -NoRun 调构建。`build.ps1:74-93,135-156` 在测试之前重建同版本目录、保留部分状态并切换本地 latest，构建输出和可运行绿色目录混用，导致 H10。线上发布另有步骤，`.github/workflows/release.yml:26-39,57-78` 在前序步骤成功后才发布，不能据此推断失败包已经上线。`.github/workflows/selftest.yml:3-5,22-25` 自测为手动触发。

### Medium · A6　分卷有多种视图，缺少唯一执行计划　勉强

`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:258-328,627-633,722-762,819-871` 区分文件名候选、内容确认和组信息合理。问题是各入口自行选择证据深度。`src/ArcFlow.Cli/Program.cs:473,565,1466` 列表、计划、检查走不同入口，`src/ArcFlow.Core/Extraction/ExtractionService.cs:834,1279` 根包和嵌套包预检路径也不同，监视和预览缓存又分别用组信息、卷列表。`src/ArcFlow.Core/Watch/WatchServiceCore.cs:166-169`、`src/ArcFlow.Core/Cache/PreviewCache.cs:141-171`。计划与执行可能对同一组给出不同结论，关联 H06、M01、M02。

- 监视先枚举文件，再逐个求组。`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:164-179,270,302,327` 部分格式会重新枚举同目录。大量同目录分卷时枚举量疑似接近平方级，尚无性能数据。用一次扫描内的目录索引复用候选，按需读头尾，执行前复核变化。不要维护跨进程永久索引。
- `src/ArcFlow.Core/Archives/ArchiveDetect.Detect.cs:403-420,434-456,593-598,624-651,699,829` 同时含引擎调用、检查编排与 JSON。`src/ArcFlow.Core/Verification/ArchiveCheckService.cs:69-78` 又回用 ArchiveDetect 求卷。应由探测用例调用底层卷解析和校验，序列化移至契约边缘。保留 EmbeddedArchive 的格式算法。
- `src/ArcFlow.App/UI/SettingsStandaloneHost.cs:482-486,1113-1121` 可管理预览缓存，`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:60-110` 正式加载链未见读写树缓存。`src/ArcFlow.Core/Cache/ProbeCache.cs:27-38` 在 `tests/ArcFlow.Tests/Program.cs:1623-1677` 有直接测试，不能据此推断正式预览会命中。先验证命中、失效和关闭清理，再承诺缓存效果。

### Medium · A7　UI 把同进程调用当成位置协议，耗时工作还在界面线程　勉强

`src/ArcFlow.App/UI/SettingsPersistence.cs:148-245` 组装字段数组，`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:1071-1112` 再按索引解包。`src/ArcFlow.App/UI/SettingsWindow.cs:559,2604-2605,2792-2798,2886-2891` 仍含更新回滚和流程状态消息，独立宿主分发存在静默 default，任务重试能力固定关闭，见 `src/ArcFlow.App/UI/SettingsStandaloneHost.cs:173-184,454-468,566-577`。对应 M20、L01。建议保留旧协议适配器，在进程内先迁移保存、预览两个命令，能力不可用时明确原因。

`src/ArcFlow.App/UI/Program.cs:132-143` 在 app.Run 前调用 SelectArchive，`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:60-110,152-225,352-385` 同步列目录、展开、提取。回信排队不能消除请求阻塞。建议窗口显示后启动有并发上限的后台工作，为每次选择分配序号，只接收当前序号的结果，切包和关闭时取消。临时文件由预览会话登记，交给外部应用的文件要考虑占用和延迟清理。

### Medium · A8　操作、日志、菜单和命令行各有一份契约　勉强

- `src/ArcFlow.Cli/Program.cs:1553-1566,1642-1664,1810-1846` 允许值、校验、请求赋值和状态聚合分别手写，例如代码页校验通过后没有进入该请求。`src/ArcFlow.Core/Compression/CompressionService.cs:40` 压缩复用解压结果，`src/ArcFlow.Core/Tasks/TaskLogWriter.cs:24-49,59-82` 与 CLI 又把结果简化成成功或失败。跳过、取消、部分成功、结果文件写入失败应分开记录。日志写入出错在 CLI 被忽略，应给出独立警告，避免让用户重新执行已完成的文件操作。
- `src/ArcFlow.Cli/Program.cs:311,502,593,787,882,1374,1541,1843` 八处分别写结果，`src/ArcFlow.Cli/Program.cs:92,162-173` 的 info 单独输出并固定九个命令，`tests/ArcFlow.Tests/Program.cs:1152-1161` 锁定该列表，而 `README.md:108` 列出十四项。哪些属于别名或仅桌面操作应明示，再按 `packaging/ArcFlow-Agent.md:161-175,213-218` 验证 v1 输出和退出码。对应 M09、M13–M15。
- `src/ArcFlow.App/UI/WatchLogStore.cs:84-125,241-311` 与 `src/ArcFlow.Core/Watch/WatchStateStore.cs:198-233,246,347-368` 分别处理监视记录与锁。`src/ArcFlow.Core/Shell/ShellMenuService.cs:13-53,159-186`、`src/ArcFlow.App/UI/SettingsWindow.cs:43-55`、`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:25-26` 按数组位置对齐菜单。共享一套记录编解码与稳定菜单 ID，保留注册表适配和 WPF 本地化各自职责。

### 归因与历史包袱

**系统性问题**集中在三个决定上。谁能提交或回收文件（H01、H03、H04、H06、M08、M12、M13），谁拥有后台任务及其输入版本（H02、H05、H07、M01、M03、M05），谁可以写持久状态并宣布成功（H08–H10、M14、M19）。逐个修复入口的条件判断很容易漏掉另一个入口。

**局部实现问题**可以独立修。数字卷匹配对前导零的要求（M02 的一部分，`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:295-318`）、单个子目录不可读导致跳过整个根（M06，`src/ArcFlow.Core/Watch/WatchServiceCore.cs:136-145`）、错误前缀仍写 SmartZip（L03 的一部分，`src/ArcFlow.Core/Util/FileIo.cs:35-45`）都无需架构改造。对 M14 可先补 info 的结果文件路径，再合并发布逻辑。两类工作可以并行交付。

**有局部补接造成漂移的迹象，无法据此判定作者或是否使用 AI。** 例如原有窗口协议仍展示未接通的能力、管理缓存的页面先于加载链落地、测试锁定旧命令列表、配置写入又多出 UI 私有实现。`docs/state-ownership.md:5-8,14-25,29-32` 已明确输出登记、预览会话、解压锁和步骤顺序的设计目标。A1–A4 表明这些职责仍分散。建议为每项标明“已接入入口、实际负责人、兼容夹具、尚缺行为”，用运行路径和测试确认完成度。不要为了与设计稿同名而增加空壳类。

## 5. 演进路线

下表按先控制不可逆影响、再减少重复决策、最后改善吞吐排序。风险指迁移时引入回归的风险。工作量“小”可独立合入，“中”需跨调用方联调，“大”需兼容新旧状态并分批切换。证据编号对应第 4 节的调用链。

### 立即做，分批交付可独立验收的改动

| 顺序与涉及模块 | 收益 / 风险 / 工作量 | 目标、迁移和验收 |
|---|---|---|
| 1 · A5 测试、脚本、CI | 高 / 低 / 小 | 回归构建用现有 -NoRun -NoPackage（`build.ps1:1-5,62-73`），默认禁用真实 owner 和进程控制，显式 PASS / FAIL / SKIP。先把纯逻辑组接入 PR，确认默认测试不触及生产注册表或 Releases。引擎缺失对必测组应失败。 |
| 2 · A3 监视与设置 | 高 / 低 / 小 | 移除打开设置和普通启动时按名称清理旧进程的副作用。无法确认归属时提示用户处理，停止超时保持“正在停止”，不提前释放所有权。验收旧实例并存、慢任务和第二实例被拒绝。代价是旧托盘图标可能暂留。 |
| 3 · A1、A2 提取与预览 | 高 / 中 / 小至中 | 暂不能确认提交时保留源包和中间包，批量预览改为暂存后逐项处理冲突，取消直接终止回退。单独提交三个改动。覆盖重名、布局失败、第二个输入失败和部分复制，允许多保留文件并解释原因。 |
| 4 · A4 持久化 | 高 / 中 / 中 | 先让替换或备份失败向上返回并保留旧文件，再让设置、密码库、导入重置共享同一路径锁内重读、验证、合并、替换。路径查询无副作用，首次启动显式迁移。替换不受支持时保持原件并报错。验收并发改不同键、旧 INI 字节不变、失败不发成功回执。 |
| 5 · A8 CLI 与日志 | 高 / 低 / 小起步 | 从 info 和 x 的样例锁定 stdout、结果文件、退出码和旧日志。命令表区分主命令、别名、桌面入口及可用参数。逐个迁移写出点，保留 v1 的模式差异。避免一次重写解析器。 |

### 中期做，按可回退的调用路径迁移

| 顺序与涉及模块 | 收益 / 风险 / 工作量 | 目标、迁移和验收 |
|---|---|---|
| 6 · A6 卷解析与扫描 | 高 / 中 / 中 | 建立一次目录扫描的索引，输出选择项、首卷、成员、签名、缺卷与完整度未知原因。先让 plan 和旧逻辑并排比较纯计划，再接 x、嵌套、监视、预览和检查。未知时允许只读探测，阻止自动回收。测第 100 卷、补尾卷、孤儿卷及同目录枚举次数。 |
| 7 · A1、A2、A8 Core 任务入口 | 最高 / 高 / 大 | 引入一个协调入口，先串行，按批次 → 卷组 → 帧 → 引擎尝试管理状态。手动、监视、预览共用跨进程解压锁，从目标分配持有至提交结束，监视单实例锁独立。先让现有 Extract 适配单组，再迁多输入和监视。产物清单记录来源、最终位置、复制、跳过和错误，生成通用结果与动作明细。全部必需步骤成功且来源未变，才允许按组回收。崩溃后只清理能确认归属的暂存区，不自动补删原件。用故障注入逐阶段验证，严禁同时运行两套有写入的实现。 |
| 8 · A3、A4 监视与配置 | 高 / 中高 / 中 | 监视循环串行接收暂停、刷新、停止请求。每个任务捕获一份带版本的快照，目录或引擎变化时重建监听。撤销删源等策略时，旧任务提交前再次确认授权。先实现可确认的停止重启，再考虑热切换。旧记录缺组签名时保守对账，避免升级后批量重跑。测试补卷、重启、超过 5000 项、自身产物和设置生效版本。 |
| 9 · A2、A7 窗口与会话 | 高 / 中 / 中 | 预览会话持有本窗口的树、授权、取消与临时文件，提取复用第 7 项。先迁初次加载和切包，再迁批量提取。保存命令返回已持久化版本及监视应用结果。适配旧数组时保留回调顺序。测快速切包、关闭、锁库和迟到回信。 |
| 10 · A5、A8 发布与共享契约 | 高 / 中 / 中 | 构建到全新暂存目录，分开纯逻辑、随包引擎集成、隔离桌面测试。解开最终 ZIP 验证后再切本地 latest 和发布，失败保留上一包。合并菜单描述和监视记录读写。发布版本从程序集读取，单列配置兼容基线 174，避免升级产品版本触发意外迁移。见 `src/ArcFlow.Cli/AssemblyInfo.cs:8-10`、`src/ArcFlow.Cli/Program.cs:167,1761`、`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:76,355`、`src/ArcFlow.Core/Watch/WatchServiceHost.cs:87`。 |

**建议作为下一版发布条件。** 第 1–4 项中涉及原件、无关进程及配置的保护应先落地。完整的批次模型和热刷新可以后移。切换前若不能证明原件可回收，就保持原件并标明未执行的动作。每次功能改动至少给一个宿主到 Core 的行为测试，避免只新增独立帮助类测试。

### 保持现状或暂缓

- **保留 WPF、Framework 4.8、两个 EXE 与一个 Core。** 没有证据表明更换运行时能解决上述所有权问题。暂不增加常驻服务、数据库、消息总线或 DI 容器。先在 Core 内按用例、规则、系统适配分目录。若拆 UI 子目录，先改 `build.ps1:38-54` 的非递归源文件清单并核验资源。
- **保留帧栈、同步的核心文件操作和串行执行基线。** 把耗时调用移出界面线程，先统一取消和输出归属。没有测量前不扩大全局并行，不为每个静态工具包装接口。优先隔离真实进程、注册表、时钟、文件提交这些影响测试和恢复的边界。
- **保留既有 INI、日志、旧名读取和必要的兼容适配。** 旧名不等于冗余。管道协议移除、全面 MVVM 化或更换自造测试宿主应由实际消费者、维护成本和测试覆盖决定。

## 6. 范围与限制

核对了本工作树的 C# 宿主与 Core 调用链、测试宿主、回归和构建脚本、Actions、README、迁移与状态归属文档、Agent 契约及上轮报告。未改动代码、配置、测试或原报告。未运行构建、应用、测试、注册表操作或发布，未接触已安装实例及用户数据。以上为静态结论和建议验收用例，尚未测定真实性能、实际并发时序、外部管道使用、跨文件系统替换行为、不同引擎兼容性及旧版逐项一致性。未对团队人数、历史提交动机或线上事故作推断。
