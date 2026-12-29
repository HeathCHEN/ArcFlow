# ArcFlow 1.0.0 只读审查

基线 `e5e0e980e81ad24c05745b517e0d2edc9903bcc7` · Windows · 2026-12-29

## 结论

**建议暂缓以“完整兼容 SmartZip 4.16”发布。** 最先应修复预览覆盖、进程清理、解压落盘与配置写入。之后再处理分卷、监视和 CLI 契约。现有目录检测、显式帧栈和独立夹具值得保留，但模块单测通过无法证明入口已经调用它们。当前产品是 C# / .NET Framework 4.8 WPF（`README.md:3-9`、`build.ps1:24-59`），AHK 属于历史归档。

下文按可能造成的损失和影响面排序。共 34 项，High 10 项、Medium 21 项、Low 3 项，未确认 Critical。除注明的只读核验外，结论来自该提交的源码和契约对照，触发条件是建议补测的场景，不代表已在本机运行。标有“待验证”的部分依赖具体时序、系统或外部工具行为。

## High

**H01　预览「解压选中」会静默覆盖已有文件。**  
`src/ArcFlow.App/UI/ToolWindows.cs:853-870`、`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:352-376,393-413,429-451`。单条提取先暂存再 `UniquePath`，勾选即使只有一项也走批量路径，按包分组对同一实际目录执行 7-Zip `-y -aoa`。已有同名文件或两个内包内同路径的产物会被后写者替换。每组先解到独立暂存区，合并时默认编号、禁止覆盖，并逐项报告实际路径。`tests/ui-smoke.ps1:125-150` 恰好在批量操作前删除了同名文件，漏测此场景。

**H02　仅打开设置就可能强制结束无关的 SmartZip 进程，测试也会触发。**  
`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:86,360-380,388-397` → `src/ArcFlow.Core/Watch/WatchOwnership.cs:247-268,293-305`。监视关闭时仍调用旧版停止逻辑，检查当前安装目录之前就遍历所有无主窗口的 SmartZip.exe 并 Kill，没有验证任务角色。后台压缩或解压可能被中断。`src/ArcFlow.Core/Watch/WatchServiceHost.cs:79-87` 在判断 registerOwner 前也调用它，`tests/ArcFlow.Tests/Program.cs:2182-2187` 的私有锁和 false 参数不足以隔离。移除按名称清场，只向已核实身份的本实例发送退出请求，未确认归属时保留进程。测试注入空的旧版管理器。

**H03　手动解压与下载监视没有共用互斥锁，文件冲突处理存在竞态。**  
`packaging/更新说明.txt:13-16` 承诺互斥。`src/ArcFlow.Cli/Program.cs:1810-1823` 与 `src/ArcFlow.Core/Watch/WatchServiceCore.cs:249-275` 直接调用 `src/ArcFlow.Core/Extraction/ExtractionService.cs:809-858`，`src/ArcFlow.Core/Watch/WatchOwnership.cs:25-26`、`src/ArcFlow.Core/Watch/WatchServiceHost.cs:60-74` 只控制监视单实例。两个进程解出同名文件时，`src/ArcFlow.Core/Extraction/ExtractionService.cs:347-375` 先找空名，随后可能删除刚被另一方创建的文件再移动。目录合并也允许覆盖（`src/ArcFlow.Core/Extraction/ExtractionService.cs:383-397`）。具体碰撞时序待验证。恢复手动等待、监视非阻塞跳过的统一锁，最终提交即使失去锁也必须使用不覆盖操作，冲突重新编号。

**H04　内层包在产物落盘失败后仍会被永久删除。**  
`src/ArcFlow.Core/Extraction/ExtractionService.cs:1087-1109,449-455,1208-1219`、`src/ArcFlow.Core/Pipeline/Pipeline.cs:112-119,138-144`。引擎成功即设 ExtractSucceeded。随后规则清空结果或移动失败会 Stop，但已进入的回溯仍执行，默认 delIntermediate 开启时按时间和大小匹配后直接 File.Delete，异常也被吞掉。外层通常还在，但本应保留的内层原件丢失，成功路径也不符合 `ini.md:89` 的回收承诺。把清理条件改为该帧产物已提交且分支无错误，统一回收服务，失败需可见。

**H05　监视服务可能继续执行用户已关闭的删源或复制策略。**  
`src/ArcFlow.App/UI/SettingsPersistence.cs:162-195` 只发变更项，`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:464-468,1071-1105` 仅六个监视键和目录变更触发重启。`src/ArcFlow.Core/Watch/WatchServiceHost.cs:35-45,48-54` 只在托盘切换复制时另行刷新，`src/ArcFlow.Core/Watch/WatchServiceCore.cs:253-274` 持续按旧快照执行。运行中单独关闭 delSource、delAfterCopy 或变更目标路径，下个下载仍可能被回收、删除本地结果或写入旧目录。按版本在任务边界刷新完整快照，启动后验证当前生效策略，删除前再次核对授权变化。

**H06　同组分卷重复解压，回收却可能仅处理用户点中的后续卷。**  
`packaging/ArcFlow-Agent.md:214,513`、`src/ArcFlow.Cli/Program.cs:1742-1746,1810-1823`、`src/ArcFlow.Core/Extraction/ExtractionService.cs:833-846,1090-1096,1144-1169`。同时选择 part1.rar、part2.rar 会逐个启动，内部两次归一到首卷。只选择 part2 并要求删源时，日志记录首卷，待删列表却使用原始 SourcePath，可能拆散整组。多选并删源时先处理的一卷也能使后续任务缺卷。调度前按核实的卷组去重，保留所选项、实际首卷及成员清单。没有明确整组回收策略时保留整组并说明原因，切勿扩大删除范围。

**H07　监视会把自己输出的压缩包当作新下载。**  
`src/ArcFlow.Core/Watch/WatchServiceCore.cs:128-169,222-231,276-300`、`src/ArcFlow.Core/Watch/WatchStatePersistence.cs:130-135,216-224`。成功写入 Outputs，但下轮候选扫描不检查这些根，复制后只记最终路径，失败分支不登记已落盘结果。监视目录内解出 inner.zip，即使关闭嵌套，等待稳定后也可能再次解压、复制或删源。与 `ini.md:72` 和 `tests/smartzip-4.16/test-watch-nested-collision.ps1:1-5` 相悖。登记本地、复制、部分成功和中间产物，过滤自身输出及其子项，对被用户替换的文件重新判定。

**H08　配置和密码库写入可能丢失数据，界面仍当作成功。**  
`src/ArcFlow.Core/Passwords/PasswordLibraryStore.cs:25-36,60-61` → `src/ArcFlow.Core/Util/FileIo.cs:10-22` 先删旧文件再移动，失败时清掉临时文件且不抛错。`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:665-684,895-898` 随后按成功刷新或提示。`src/ArcFlow.Core/Config/ConfigService.cs:115-120,135-161` 还允许两个窗口先各自 Open，再依次用各自的旧文档整份写回。复现可用两个内存快照分别修改无关键，或模拟替换失败。统一在同一路径锁内重读、合并、原子替换并传播错误，失败保留原件和恢复副本。`src/ArcFlow.Core/Config/IniDocument.cs:268-283` 替换失败后也应避免先删旧件。

**H09　导入配置可在备份失败后覆盖现有配置并宣称已备份。**  
`src/ArcFlow.App/UI/SettingsPersistence.cs:33-39,70-81`、`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:957-971,470-472`。备份异常被忽略，接着覆盖 INI 并发送备份名。目录允许写现有文件但不允许创建备份时，用户可能失去原配置与密码库。另一个可见问题是“重新打开设置”只触发关闭（`src/ArcFlow.App/UI/SettingsWindow.cs:2684-2689`、`src/ArcFlow.App/UI/Program.cs:95-106`）。复用重置时备份失败即终止的策略，校验备份和导入文件后再替换，成功后真正重载设置和监视服务。

**H10　同版本构建会删除绿色版里的用户备份。**  
`build.ps1:74-90,138-145,155-157` 白名单仅保留部分 INI 与日志，重建前递归移除旧目录，打包成功后才恢复。`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:965-968,982-985` 创建的 `ArcFlow-导入前-*.ini`、`ArcFlow-重置前-*.ini` 都不匹配，目录中其他自存资料也会丢失。`tools/run-regression.ps1:22-25` 默认同样打包。用全新暂存目录构建及测试，成功后再切换 latest，隔离用户状态，遇普通 latest 目录应停止并说明。回归默认使用 -NoPackage。

## Medium

### 分卷与监视

**M01　缺尾卷时计划仍允许启动，补卷后监视又可能不重试。**  
`src/ArcFlow.Cli/Program.cs:565-583` 的计划只看缺首卷、缺号和空卷。对数字卷，`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:295-318,819-871` 先按文件名归组，实际解压另在 `src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:722-742` 校验总大小。只读核对 `tests/fixtures/split/num.7z.001` 为 1,024 字节，按 `src/ArcFlow.Core/Archives/EmbeddedArchive.cs:1224-1234` 头字段算出 5,122 字节，与 6 卷总长一致。仅首卷时 plan 会预计 1 个任务，x 会拒绝。`src/ArcFlow.Core/Watch/WatchServiceCore.cs:191-229,276-297` 稳定性按全组，失败去重却仅用首卷。尾卷迟到或空的后续卷写完后，首卷未变仍跳过。统一使用 InspectSplit 判定，未齐入 pending，持久化全组签名并在成员变化后重试。

**M02　数字卷到第 100 卷就脱组，嵌套分卷也未统一预检。**  
`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:295-318` 同时要求选中项和兄弟名以 0 开头，`.099` 后的 `.100` 不再计入整组，7z 总长检查可能误报缺卷。`src/ArcFlow.Core/Extraction/ExtractionService.cs:1268-1295,962-966` 对内层逐文件建帧，仅记录 detect 格式，无根帧的阻塞判断。完整组可能重复尝试，不完整组仍进入引擎。采用首卷确定格式和位宽，接受连续的跨百编号，根帧和子帧共用分组预检。对照 `tests/smartzip-4.16/test-item281-nested-volume.ps1:436-505`。

**M03　监视记录超过 5,000 条后，新下载可能每轮都解压。**  
`src/ArcFlow.Core/Watch/WatchStatePersistence.cs:140-160` 每次按字典遍历顺序仅写前 5,000 条，`src/ArcFlow.Core/Watch/WatchServiceCore.cs:132-133,222-232` 每轮重读，seen 只用于等稳定。保留 5,000 个已完成且仍存在的包再新增一项，未被写出的项会反复处理，具体受遍历顺序影响。持久化全部仍在监视范围的有效签名，单独限制历史展示，避免用展示上限裁剪去重依据。

**M04　只提示模式没有提示，部分监视开关只影响文案。**  
`src/ArcFlow.App/UI/SettingsWindow.cs:462-486` 与 `ini.md:64-71` 承诺提示、通知、链路和标记。`src/ArcFlow.Core/Watch/WatchServiceCore.cs:148-162,227,284-309` 在 watchAuto=0 直接跳过，watchSilent 只改记录文本，链路留空。后缀只见恢复，未见运行时标记。`src/ArcFlow.Cli/Program.cs:1108-1163` 的托盘气泡只反馈复制开关。默认仅开启监视时用户看不到“可以解压”。接通提示、去重、进度与完成事件，只恢复有任务记录的标记文件。未实现的开关应禁用并说明。

**M05　停止监视早于任务退出，取消还可能进入回退。**  
`src/ArcFlow.Core/Watch/WatchServiceHost.cs:203-238` 忽略 Join(3000) 返回值，随即清理状态并释放锁。`src/ArcFlow.Core/Watch/WatchServiceCore.cs:256-274` 没传取消回调，`src/ArcFlow.Core/Watch/WatchOwnership.cs:224-236` 超时会强制结束进程。即使由 Core 调用者传入回调，`src/ArcFlow.Core/Execution/SevenZipRunner.cs:101-109` 返回 Cancelled 和 -1 后，`src/ArcFlow.Core/Extraction/ExtractionService.cs:1050-1076` 仍可启动无取消参数的 `src/ArcFlow.Core/Execution/FallbackExtraction.cs:33-62`。大包中途停止时可能留子进程或半成品，实际时序待验证。先停止接单，贯穿取消并等待子进程及清理结束，再释放所有权。取消是终态，禁止回退、复制或删源。

**M06　单个不可读子目录会让整个监视根漏扫。**  
`src/ArcFlow.Core/Watch/WatchServiceCore.cs:136-145` 一次性递归 GetFiles 抛错就跳过根，重复扫描也没有原因提示。`src/ArcFlow.Core/Watch/WatchServiceHost.cs:141-175` 事件仅要求再扫一次。一个无权访问的子目录或不支持的长路径即可让其他正常目录的包失去处理机会。改成逐目录遍历，按目录记录失败并保留其余结果，UNC 暂时离线时安排重试。

### 解压、复制和 CLI

**M07　多目录输入用错目标目录。**  
`src/ArcFlow.Cli/Program.cs:120-124,1762-1772,1810-1816` 在循环外取 sources[0] 的父目录。对不同目录的两个包执行 xhere、x --output=source 或 targetDir 为空的 x，第二个也写到第一个旁边。a 未指定输出时则使用进程工作目录（`src/ArcFlow.Cli/Program.cs:1355-1358`、`src/ArcFlow.Core/Compression/CompressionService.cs:80-82`）。按 `packaging/ArcFlow-Agent.md:61,95` 在各组内解析解压目标，压缩默认取首输入父目录。

**M08　多输入解压在整批结果明确前就回收前面的源包。**  
`ini.md:88-90`、`packaging/ArcFlow-Agent.md:70` 写明全部成功才回收。`src/ArcFlow.Cli/Program.cs:1810-1838` 每项单独 Extract，`src/ArcFlow.Core/Extraction/ExtractionService.cs:855-863,1144-1152` 每项立刻执行收尾。先正常包后损坏包，整批 partial 时第一个已被回收。将待回收清单上移到批次，汇总错误、跳过和复制状态后统一决定，若产品打算按组删除则应明确修改界面和契约。

**M09　部分 CLI 与设置参数验证通过后没有生效。**  
`src/ArcFlow.Cli/Program.cs:104-105,413-422,953-975,1014,1642-1664,1690-1698,1729-1731,1810-1823`。xc 无选择器，x/list/preview 校验代码页后丢弃，as-ext 仅赋值，parallel 校验后仍串行，precheck、notify、open-folder 未进入解压请求，互斥的 folder-name 与 layout 也能共存。`src/ArcFlow.Core/Archives/ArchiveDetect.Detect.cs:403-404,454-456,520-555` 的探测代码页只影响报告，未实际重列目录。`src/ArcFlow.Core/Extraction/ExtractionService.cs:884-900,962-966` 始终探测并记偏移 0，未接入 embeddedAuto 或解压前空间检查。对照 `packaging/ArcFlow-Agent.md:25,59-76`。将选项绑定到强类型请求，在支持前明确报错，优先修空间预检、中文编码和交互反馈。

**M10　INI 排除规则没有进入解压，回退引擎也会丢失排除条件。**  
`src/ArcFlow.App/UI/SettingsWindow.cs:431-432`、`src/ArcFlow.Core/Config/ConfigBootstrapper.cs:349-360` 有 excludeExt、excludeName。`src/ArcFlow.Cli/Program.cs:1663,1684,1820` 仅传显式参数，`src/ArcFlow.Core/Watch/WatchServiceCore.cs:256-273` 未装配，`src/ArcFlow.Core/Extraction/ExtractionService.cs:1047-1050,1066,211-215` 只消费请求值并执行 deleteExp。`src/ArcFlow.Core/Execution/FallbackExtraction.cs:15-20,33-62` 不接收排除规则。仅在设置排除 tmp 时，产物可能仍有 tmp。统一生成规则计划，跨引擎验证实际结果，rules=off 仍保留 CLI 显式规则。

**M11　目录创建把所有 I/O 错误当作重名，可能长期卡住。**  
`src/ArcFlow.Core/Extraction/ExtractionService.cs:285-307,316,475` 在无限循环里捕获 IOException 就追加编号。磁盘满、共享目录异常或路径过长等非冲突错误若走此分支，换名无法恢复。仅识别真实名称冲突，设重试上限，返回原始错误和目标路径。

**M12　部分复制被跳过仍可能删除已复制的本地结果。**  
`src/ArcFlow.Core/Extraction/ExtractionService.cs:659-678,697-705,737-777`。多个顶层目录中，若复制目标位于其中一个目录内，过滤阶段 AddFailure 后仍复制其余项。局部 copyFailed 仍为 false，delAfterCopy 会删除成功项，违反 `src/ArcFlow.App/UI/SettingsWindow.cs:309-312` 的保留语义。以全部计划项成功且无错误、跳过或取消作为删除前提。独立 copy 也应在建目录前检查目标是否位于源内（`src/ArcFlow.Cli/Program.cs:717-751`）。

**M13　复制跳过、产物改名和 JSON 不一致。**  
`src/ArcFlow.Core/Extraction/ExtractionService.cs:679-685,859-864,922-939`、`src/ArcFlow.Cli/Program.cs:1831-1846,1866-1887`。关闭嵌套并复制仅含内包的结果时，CopySkipped 仅写步骤，JSON 仍 ok、skips 为空，`tests/ArcFlow.Tests/Program.cs:687-688` 甚至要求返回 0。乱码修复只更新 Outputs，LocalOutputs 旧路径会被移除，Copies 仍可能指向旧名。按 `packaging/ArcFlow-Agent.md:213-218` 统一登记产物及跳过原因，最后一次生成 status、映射、日志和退出码。

**M14　info --result 返回成功却不写 JSON。**  
`src/ArcFlow.Cli/Program.cs:162-173` 完全不读取 args，未知选项也成功，缺少 `packaging/ArcFlow-Agent.md:161-175` 的 build、引擎版本等字段。`tests/ArcFlow.Tests/Program.cs:1152-1161` 仅测无参。复用统一结果文件校验与写出，补合法路径、已存在、不可写和未知参数断言。

**M15　压缩在未指定结果文件时会静默漏掉失效输入。**  
`src/ArcFlow.Cli/Program.cs:1327-1341,1357-1377` 仅在 ResultPath 非空时拒绝不存在的项。多选一个有效文件和一个已移动文件，a 可只打包前者并报成功。若开启 `src/ArcFlow.Core/Compression/CompressionService.cs:217-219` 的 -sdel，已加入的文件还会被永久删除。先校验所有源，失败则不启动有删除副作用的任务。

### 预览、设置与兼容

**M16　预览手动解锁后，提取、打开和智能解压没有复用会话。**  
`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:60-72,361-375,485-500,595-605`。手动密码只用于本次列目录，提取重新创建空会话，智能解压另起静默进程，启动成功即关闭预览。仅手工解锁的目录加密的压缩包可见目录却无法继续操作。按包和窗口持有短期授权，安全交接或重新提示，完成后清理。`tests/ui-smoke.ps1:243-284` 只检查解锁后树项。

**M17　预览同步阻塞界面，树缓存和临时目录生命周期未接入。**  
`src/ArcFlow.App/UI/Program.cs:132-143` 在 app.Run 前同步加载，窗口回调也直调宿主。`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:65-110,119-148,157,212,413,466,521` 每次重列、展开，在普通文件夹节点不向下自动探测，embeddedProbes 切包未重置，只有单文件暂存能看到 finally 清理。`src/ArcFlow.Core/Cache/PreviewCache.cs:218-258` 的裁剪/清空由 `src/ArcFlow.App/UI/SettingsStandaloneHost.cs:482-486,1113-1121` 调用，未见预览树读写或会话目录回收。重复预览大包可能卡顿并积累临时文件。后台可取消探测，按包重置预算，接通缓存、分页和关闭清理，直接打开的文件延迟回收。

**M18　设置里的密码文件列表和总开关未驱动实际会话。**  
`src/ArcFlow.App/UI/SettingsPasswordLibrary.cs:216-218` 承诺主文件、附加字典和关闭自动尝试。`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:1094-1109` 保存 passFiles，`src/ArcFlow.Core/Passwords/PasswordSession.cs:31-72` 根据 vaultPath 或内部库装配，没有读取总开关或调用 `src/ArcFlow.Core/Passwords/PasswordLibrary.cs:218-240`。仅用新列表配置的文件可能未参与，关闭开关仍会读取已有库。统一设置页与任务的来源解析，分别验证关闭、仅手输、外部主文件和附加文件的行为。

**M19　同目录只有 SmartZip.ini 时，会写回旧文件。**  
`README.md:106` 承诺保留旧文件。`src/ArcFlow.Core/Config/ConfigMigration.cs:43-52` 直接返回，`src/ArcFlow.Core/Util/PathUtil.cs:114-122` 返回旧路径，`src/ArcFlow.Core/Config/ConfigBootstrapper.cs:112-125,249-295` 迁移并保存。仅放一份旧 INI 后启动设置即可改写。另有 `src/ArcFlow.Core/Config/ConfigMigration.cs:90-100` 对全文做名称替换，会误改包含 SmartZip.exe 等字样的自定义规则。先复制到新路径，只转换明确的路径键，保留旧文件逐字节一致并记录迁移完成标志。

**M20　任务列表的重试始终禁用，启用前还须修复重放逻辑。**  
`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:173-184` 连发三个 0，`src/ArcFlow.App/UI/SettingsWindow.cs:2792-2798,2886-2891` 因此禁用重试、隐藏控制。`src/ArcFlow.Core/Tasks/TaskLog.cs:150-159` 已有失败可重试判断。`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:230-249` 的备选处理只取首输入、移除输出路径、把检查映射为解压，给压缩加上 `src/ArcFlow.Cli/Program.cs:1196-1212` 不接受的选项。先做按动作的完整参数往返，再启用重试。拖入完成也应刷新列表（`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:1181-1190`）。

**M21　右键菜单命令存入多余的反斜杠，实际启动待验证。**  
`src/ArcFlow.Core/Shell/ShellMenuService.cs:38-53,58-61,79-80` 构造的注册表字符串在双引号前保留字面反斜杠，直接通过 RegistryKey.SetValue 写入。含空格安装路径可能无法正确启动。`tests/ArcFlow.Tests/Program.cs:2370-2375` 只查子串。改成标准 Windows 命令字符串，断言完整值，并在隔离桌面验证中文、空格路径的真正菜单启动。

## Low

**L01　更新和回滚入口没有对应的独立宿主操作。**  
`src/ArcFlow.App/UI/SettingsWindow.cs:557-570,2776-2777` 提供自动检查和回滚，`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:88,513-515,564-568` 启动后直接报告 unavailable，rollback-update 没有分支。点击回滚没有反馈。当前版本应隐藏或明确标注未提供的功能，并给出发布页入口。

**L02　当前版本发布说明混入旧版全部历史。**  
`tools/get-release-notes.ps1:9-16` 仅识别等号包围的 ArcFlow 标题，`packaging/更新说明.txt:4-12` 后续为方括号标题。只读运行取 1.0.0 得到 42,149 个字符，包含 [4.15.58]。`.github/workflows/release.yml:36-39,78` 直接采用这段正文。以首个历史标题或明确分隔符截止，并断言仅包含当前版本。

**L03　部分状态会报假成功，旧品牌错误前缀仍在。**  
`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:214-219,488-491` 在剪贴板被占用或日志删除失败后照常提示成功。`src/ArcFlow.Cli/Program.cs:1595-1603` 的 SmartZip 前缀还被 `tests/ArcFlow.Tests/Program.cs:787-794` 固化。失败显示具体动作和可重试提示，用统一资源表生成中英文文案，测试断言错误类型与退出码。

## 旧版专项对照

| 项目 | 核对结果 |
| --- | --- |
| 预览与无障碍 | `packaging/更新说明.txt:59-65` 已明确移除“上次实际结果”。`src/ArcFlow.App/UI/ToolWindows.cs:378-383,489-490` 只保留预计结构，树的无障碍名已同步。这两点符合基线。目录缓存仍应保留，见 M17。 |
| 孤儿卷和改后缀 | `src/ArcFlow.Core/Archives/ArchiveDetect.Detect.cs:235-247,271-314` 有分卷短路和原生包分支，`tests/ArcFlow.Tests/Program.cs:307-320,469` 有孤儿 z01 与完整 r32 夹具。未实测 4 GB 速度。检测结果在解压路径未完全消费，见 M02、M09。 |
| 回收站与设置页 | `src/ArcFlow.App/UI/SettingsWindow.cs:1871-1874,1991-2000` 已实现 4.15.57 总开关，`ini.md:88-90` 仍写三选一。`src/ArcFlow.Core/Extraction/ExtractionService.cs:1156-1180` 外层正常路径调用回收站，`tests/ArcFlow.Tests/Program.cs:690-733` 用永久删除模拟，未覆盖真实回收和嵌套失败。 |
| 监视及任务页 | `packaging/更新说明.txt:41-44,474` 的通知跳转与防重尚未完整接入。`src/ArcFlow.Cli/Program.cs:85-105,1572-1576` 将 --task-list 当作无效解压参数。参见 H05、H07、M04、M20。 |

## 改进顺序

1. **统一文件提交和回收。** 按 `docs/state-ownership.md:12-20` 拆出产物登记、目标预留和回收服务。解压、复制、预览共用同一套避让和结果映射。记录任务真正创建的文件，失败或取消只处理本任务拥有的临时产物。
2. **复用探测与目录索引。** `src/ArcFlow.Core/Watch/WatchServiceHost.cs:164-174` 每个事件都会唤醒全量扫描，`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:164-179,263-278,302-307,323-327` 又为每个文件重复枚举同目录。按目录一次建立卷索引，事件增量更新，定期核对。`src/ArcFlow.Core/Extraction/ExtractionService.cs:216-247,1111-1113` 可在第一次遍历时同时累计总数和大小。
3. **让界面、CLI 和文档共享能力清单。** 从实际参数绑定和宿主消息表生成帮助及配置可用性，测试每个选项确实改变请求或产物。将 `README.md:104-113` 的兼容声明按已实现、有限支持、未提供区分。
4. **隔离测试与发布。** `tests/ArcFlow.Tests/Program.cs:28-31,95-96,529-533,2081-2085` 把缺少引擎计作通过。区分 PASS、SKIP 和 FAIL，发布要求关键用例零跳过。让 `.github/workflows/release.yml:57-66` 在临时目录对发布包内的 7-Zip ZS 做一次冒烟，另设隔离桌面的 UI 验收。`tools/get-7zip-zstd.ps1:21-24,45-56` 下载时校验哈希，缓存复用也应检查引擎、DLL 及所需编码器齐全。

## 优先补的验证

| 优先级 | 建议用例与通过条件 |
| --- | --- |
| P0 | 用假进程管理器模拟同名后台任务，打开设置及启动测试不得向无关进程发停止请求。两个任务提交同名产物，原文件内容不变，两个新结果均可追溯。 |
| P0 | 在内层落盘、复制、备份、配置替换各阶段注入 I/O 失败。确认没有永久删除、假成功或丢失旧配置。运行中关闭删源后下一包必须保留。 |
| P1 | 对同组多选、单独次卷、缺尾再到齐、零字节次卷写完、跨 99/100 卷，比较 plan、x、t、list 和监视服务的分组与实际任务数。成功组只产出一份。 |
| P1 | 在监视根内输出，分别保留内包、复制副本和失败产物，跨三次扫描及重启不得二次派发。加测 5,001 条记录、只提示模式、暂停和停止中的大任务。 |
| P1 | 中文和空格路径、多源 xhere、不同工作目录的 a、两种代码页、手动解锁后打开文件及批量解压、切包、缓存二次命中与失效。解析 JSON 后逐项核对磁盘，退出码与 skips 一致。 |
| P2 | 两个设置实例交错保存，导入或重置后重开，核对旧 INI、备份、托盘状态。发布目录重建用假文件树验证所有非构建文件保留。 |

## 范围与限制

- 核对工作树基线、当前 71 个 C# 文件的入口及跨模块引用，深读解压、预览、监视、配置、分卷、CLI 与对应测试。对照 README、INI、迁移设计、打包文档、构建脚本、工作流与历史专项用例。旧版脚本仅作行为参照，未逐行复审全部历史归档、XAML 和翻译资源。
- 只读核验了分卷头与实际大小、发布说明提取结果。未执行构建、ArcFlow、7-Zip、完整回归、注册表操作或真实回收。构建会清理产物，监视及测试可影响本机其他进程（H02、H10），仅隔离文件目录不足以保证无副作用。未接触实际安装和生产数据。
- 未验证并发时序、真实长路径及 UNC 断连、重解析点行为、外部引擎差异或崩溃恢复。防御性验收还应包括输出边界、临时空间和累计资源预算、日志最小化以及发布完整性。本次未开展安全漏洞挖掘、攻击验证或密码算法分析，也未作安全通过结论。
