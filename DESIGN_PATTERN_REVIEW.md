# ArcFlow 设计模式专项评审

基线 `e5e0e98` · C# / .NET Framework 4.8 / WPF · 只读静态评审

## 1. 总判断

**最需要补的是对象的行为约束。** ArcFlow 已经有一些好用的模式，尤其是显式帧栈、可组合的步骤、按任务创建的会话、WPF 控件回调。薄弱处集中在三个问题上。

- **谁能改状态**。流水线允许查询者改执行委托，卷集合允许调用者改成员却不更新完整度，配置表声明只读却能被改写。见 P4、P5。
- **谁解释状态**。移动函数用路径表达失败，调用方再用字符串比较猜结果。一个进程执行结果还要调用者结合多个标志、退出码和输出参数还原。见 P2、P3。
- **谁负责变更**。改一次候选顺序要找多个消费者，新增一种设置控件要同步改加载、事件订阅和保存。见 P6、P7。

对持续维护、兼容 SmartZip 的小型桌面工具，建议把约束放在**构造函数、命名工厂、少量有行为的对象和可替换的系统操作**上。先在现有项目里改，外部参数、INI、旧日志和消息格式继续由边界转换。判断改动是否值得，看它能否让一个错误组合无法构造、让一条规则只需改一处，或让一个测试脱离真实系统副作用。

## 2. 现有模式逐项判断

| 实际结构与位置 | 意图与评价 |
|---|---|
| 显式栈、步骤组合，`src/ArcFlow.Core/Pipeline/Pipeline.cs:45-71,93-153` | **对。** 执行器控制顺序，步骤提供下行和回溯行为。和职责链有区别，步骤没有 next，也不选择下一站。继续用委托即可。 |
| 流式注册和静态工厂，`src/ArcFlow.Core/Pipeline/Pipeline.cs:45-49`、`src/ArcFlow.Core/Extraction/ExtractionService.cs:168-177,884-900`、`src/ArcFlow.Core/Passwords/PasswordSession.cs:31-72` | **部分对。** Add 返回原对象，属于流式注册，缺少独立的构建产物。BuildPipeline 和 Create 是普通工厂函数。NewFrame 只统一了部分帧的创建。没有多族产品需要抽象工厂。 |
| 模板方法与框架钩子，`src/ArcFlow.App/UI/SettingsNumberBox.cs:50-63,89-110` | **对。** WPF 控制调用时机，子类覆盖模板和文本变化钩子。换模板先解绑旧按钮再绑定新按钮，值得保留。Core 的流水线通过组合实现可变行为，无需再做步骤继承树。 |
| 观察者与事件，`src/ArcFlow.App/UI/TaskTimelineView.cs:55,391-392`、`src/ArcFlow.App/UI/SettingsWindow.cs:864`、`src/ArcFlow.Core/Pipeline/Pipeline.cs:22-25,156-172` | **UI 对，流水线勉强。** 时间线发布用户动作，窗口选择如何响应。流水线的两个观察回调故障语义不一致，且能接触可写帧。 |
| 策略选择与进程适配，`src/ArcFlow.Core/Extraction/ExtractionService.cs:892-895,1116-1132`、`src/ArcFlow.Core/Execution/FallbackExtraction.cs:15-68` | **勉强。** 布局是互斥算法，当前由三个独立谓词选出。引擎回退是固定顺序的条件分支，工具选择、参数和成功判定尚未形成可独立替换的策略。 |
| 状态机，`src/ArcFlow.Core/Pipeline/Pipeline.cs:74-80,102-149`、`src/ArcFlow.App/UI/SettingsPathCheck.cs:34-67,296-354`、`src/ArcFlow.Core/Watch/WatchServiceHost.cs:26-45,58-62` | **有好有坏。** 帧栈已有明确的三个阶段，路径检查有枚举与版本号，能拒绝过期回信。监视生命周期仍由多个布尔值拼成。三处都无需每个状态一个类。 |
| 命令队列，`src/ArcFlow.App/UI/SettingsPersistence.cs:16-24,148-159,200-225`、`src/ArcFlow.App/UI/SettingsWindow.cs:239,405,872` | **意图对，封装不足。** 保存后再执行动作有实际价值。排队的是位置数组，没有独立命令行为、参数校验或完成标识。适合先做有类型的请求。 |
| 门面与参数对象，`src/ArcFlow.Core/Extraction/ExtractionService.cs:16-42,809-818`、`src/ArcFlow.Core/Archives/ArchiveListService.cs:48-65,81-105` | **入口对，参数对象勉强。** 调用方可以一次请求完成用例。请求会继续被任务引用，公开的字段和集合没有冻结。只传输数据的列表条目可以维持简单 DTO。 |
| 配置快照、文档模型、存储封装，`src/ArcFlow.Core/Config/ConfigService.cs:9-27,102-120,155-167`、`src/ArcFlow.Core/Config/IniDocument.cs:14-44,182-187,247-260` | **快照对，仓储边界勉强。** 快照从文本生成私有文档。ConfigService 兼做加载和保存，但 Mutate 把可保存的文档交给外部，尚不能约束一次修改的范围。 |
| 围绕操作管理资源，`src/ArcFlow.Core/Config/ConfigFileLock.cs:9-18`、`src/ArcFlow.Core/Util/NativeMutex.cs:35-54` | **对。** 调用方提供要执行的动作，封装内部成对管理获取和释放，异常路径也进 finally。小而清晰，无需为每种锁设计继承体系。 |
| 树形组合和索引，`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:19-40,258-310` | **勉强。** 一个节点表示目录、普通项或内层包，树适合统一遍历。节点、索引、发送状态交织，类型字符串和可改子列表允许表达相互矛盾的状态。 |
| 静态规则和共享数据，`src/ArcFlow.Core/Preview/PreviewProbePolicy.cs:29-34,64-94`、`src/ArcFlow.Core/Config/ConfigBootstrapper.cs:24-36,73-85` | **纯规则对，共享可写元数据不对。** 分类函数无需实例。静态类不等于单例，关键在共享对象是否允许外部改写。 |

## 3. 反模式与坏味道

严重度按错误使用接口可能造成的影响及当前调用范围排序。**已见**代表源码存在相应调用，**待验证**代表存在可表达的误用或运行期后果未实测。

### 高 · P1　生产代码靠环境变量切换测试行为

**已见。** `src/ArcFlow.Core/Extraction/ExtractionService.cs:1144-1178` 在执行源文件处理和构造错误文案时分别读取进程环境，决定使用回收站还是永久删除。`tests/ArcFlow.Tests/Program.cs:690-702,722-733` 在测试进程设置并恢复环境，再启动子进程。于是相同的请求对象并不能说明会执行哪一种动作，测试还依赖进程继承。未观察到真实用户环境触发。

**改法。** 保留正式 Extract 入口并固定绑定回收站实现。给内部执行入口传入一个回收操作，单元测试传只记录调用的替身。需要跨进程验收时用独立测试宿主和临时夹具，不能让正式程序靠全局开关进入永久删除模式。这里值得使用依赖注入，一个委托或单方法接口足够。

### 高 · P2　上下文兼任文件操作服务，路径充当返回码

**已见。** `src/ArcFlow.Core/Extraction/ExtractionService.cs:110-178,267-383,433-526,648-678,783-803` 的 ExtractionTaskContext 持有请求、运行器和结果，又负责命名、移动、布局、复制、改名。MoveItem 在路径相同、复制成功但清理失败、抛异常时都返回源路径。PlaceSmart 和 PlaceFolder 多次比较返回路径与源路径，随后手动同步 Stop、FailReason、ExitCode、Errors。`src/ArcFlow.Core/Extraction/ExtractionService.cs:451-454,497-500,512-515,861-865` 中布局失败写入的 Result.ExitCode 还会被帧的引擎退出码覆盖。两个码可能描述不同事实，现有名字无法区分。

**改法。** 第一步只抽取 MoveOutcome 和 FailFrame，失败携带原因，成功返回最终路径。用独立字段保留原始引擎码。第二步让布局方法返回只读的 Placement，任务状态只登记事实。`src/ArcFlow.Core/Extraction/ExtractionService.cs:95-99,458-462,522-526,1222-1258` 里的模式、列表首项、目录标志、主路径目前要一起维护。让 Primary 和 Direct 两个工厂规定各自合法形态，调用方不再约定第零项的含义。无需一个方法一个服务。

### 高 · P3　进程运行器与引擎策略混为一谈，取消没有唯一表示

**已见。** `src/ArcFlow.Core/Execution/SevenZipRunner.cs:60-122,125-178` 的 Run 和 RunCapture 各自管理进程、读流、取消、退出。前者取消后直接返回，后者跳出循环再读结果。`src/ArcFlow.Core/Execution/FallbackExtraction.cs:33-68` 用名为 SevenZipRunner 的类型运行其他工具，TryExtract 的 false 既可能表示禁用，也可能表示未找到或运行失败。`src/ArcFlow.Core/Verification/ArchiveCheckService.cs:163-169` 把运行结果压成文本和退出码，无法保留独立的 Cancelled 信息。

`src/ArcFlow.Core/Extraction/ExtractionService.cs:42,102,119-121,984,1016,1050-1054,1147,1293` 有请求取消回调、帧回调和任务 Cancelled 字段。当前源码中运行器读取请求回调，未见任务 Cancelled 的赋值路径。加一个同名标志无法让其他层自动获知取消。

**改法。** 先合并进程生命周期，按需保留输出。引擎适配只负责参数与结果分类，调用方用一次尝试的结束原因决定是否继续。采用一个 CancellationToken 贯穿新内部接口，旧 Func<bool> 在迁移期间由同一处检查。取消是终态，退出码保留用于诊断。先用伪执行器验证，再迁移真实工具。

### 中高 · P4　流水线的查询、调度、观察边界可互相穿透

- **可改写注册表。** `src/ArcFlow.Core/Pipeline/Pipeline.cs:13-19,45-58` 的 ActiveSteps 返回新列表，但元素仍是私有注册表里的可变步骤。外部改列表顺序只影响副本，改元素的 Down 却能影响下一次运行。当前调用方未见这样使用，属于 API 暴露风险。让步骤构造后只读，新增只返回 ID 和顺序等描述的查询。兼容期旧查询返回脱离注册表的副本。
- **观察者没有统一故障约定。** `src/ArcFlow.Core/Pipeline/Pipeline.cs:7-10,22-25,156-172` 直接调用 Steps，却吞掉 Event 的异常。两者都拿到真实帧，理论上可修改 Stop 和 Children。`src/ArcFlow.Core/Extraction/ExtractionService.cs:855-858` 现在传空观察者，`tests/ArcFlow.Tests/Program.cs:1491-1504,1560-1562` 只覆盖正常通知。将两者都定位为诊断事件，统一隔离并报告观察异常，新观察接口只交付不可变快照。需要干预流程的逻辑另走步骤。
- **选择时刻隐含在压栈顺序中。** `src/ArcFlow.Core/Pipeline/Pipeline.cs:95-112,123-132,156-165` 在根或兄弟倒序入栈时就计算 When，同时通知 Steps。A、B 两帧执行顺序是 A→B，选择顺序却是 B→A。若 B 的条件依赖 A 的输出，会读到旧状态。当前布局谓词未见此依赖，不能据此认定现有解压顺序错误。先规定 When 只依赖固定输入，补时序测试，再决定是否延迟到首次执行。
- **泛型边界不完整。** `src/ArcFlow.Core/Pipeline/Pipeline.cs:7-10,126-132` 的 Children 装基类，再用 as TFrame 静默跳过异类帧。优先增加显式类型检查和诊断，暂不把所有帧重写成递归泛型。

### 中高 · P5　只读引用和一次计算的属性缺少不可变保证

**已见共享，尚未证实外部篡改。** `src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:10-21,111-131,610-623` 保存传入列表引用，同一次构造又计算 Complete、Signature。RAR5 的内外两个对象共享 Missing 和 Zero。调用者随后修改列表会留下旧的派生值。`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:834-848,853-868` 还出现只为求大小而创建残缺 VolumeSet，以及另一条创建路径未设置 Complete、Signature。未赋值不等于已证明不完整。

**另一个例子。** `src/ArcFlow.Core/Config/ConfigBootstrapper.cs:24-36,73-85` 声明不可变 schema，但公有 readonly 数组的槽位可替换，Entry 字段可改。按键字典只建立一次，`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:55-68` 枚举和 `src/ArcFlow.Core/Config/ConfigService.cs:23-27` 查找不一定能一直指向同一份定义。

**改法。** 先冻结内部 Entry，旧数组仅作为兼容副本，对内改用只读枚举。卷成员在构造时复制并提供只读视图，成员本身也不可变。区分本次选择中的 IsFirst 和卷组本身的事实。由具名工厂统一生成签名与完整度，未知状态单列。SetSize 只接收它需要的路径序列。快照只说明观察时的事实，文件后续变化仍需重新读取。

### 中 · P6　密码会话提供数据，去重规则却归消费者

`src/ArcFlow.Core/Passwords/PasswordSession.cs:12-34,66-77` 公开可变 Candidates、Used，CandidateCount 每次临时去重。解压、校验、目录探测和预览分别重建 HashSet，见 `src/ArcFlow.Core/Extraction/ExtractionService.cs:1008-1021`、`src/ArcFlow.Core/Verification/ArchiveCheckService.cs:172-185`、`src/ArcFlow.Core/Archives/ArchiveDetect.Detect.cs:442-451`、`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:361-369`。这是特性依恋的具体表现。修改候选顺序、重复值或空值处理时，消费者需要一起检查。

**改法。** 会话创建时按首次出现顺序去重，私有保存候选，暴露只读序列、计数和 RecordSuccess。是否先尝试无密码由具体操作决定，不能让四条链都多试一次。授权变化时创建新会话。保留静态创建函数即可。

### 中 · P7　WPF 通过控件类型反推配置语义

**已见三次分派。** `src/ArcFlow.App/UI/SettingsWindow.cs:2471-2500` 按控件类型赋值，`src/ArcFlow.App/UI/SettingsPersistence.cs:90-114,162-186` 又分别根据类型绑定变化、读取值。新增控件要改三个分支。SettingsNumberBox 本身继承 TextBox，有自动值与实际存储值转换，见 `src/ArcFlow.App/UI/SettingsNumberBox.cs:12-26,66-86`。一旦漏掉专门分支，显示值可能被当成配置值。

**命令队列还依赖回调时机。** `src/ArcFlow.App/UI/SettingsPersistence.cs:212-254` 先保存 pendingSave 再发送，完成后更新快照并立即重入 SaveChanges。`src/ArcFlow.App/UI/Program.cs:95-105` 同线程可直接回调，`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:48-50,464-468` 的 Emit 忽略回调异常。`src/ArcFlow.App/UI/SettingsWindow.cs:2698-2703` 按消息名确认当前保存，未绑定请求编号。同步路径设置 pendingSave 的顺序应保留。重复或迟到回执造成错误归属属于待验证风险。

**改法。** 字段注册时绑定加载、取值、验证、订阅四个小操作。把已有 SettingsChanges 提升为一次不可变保存请求，回执带序号。保留 400 毫秒防抖和待保存动作队列，只有协议适配器负责数组编解码。无需全窗改用 ICommand。

### 中 · P8　预览节点由多份容器同步，进度计数缺少作用域

`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:258-310,548-558` 同时维护父节点 Children、根列表、按 ID 的索引。手动展开生成新 ID 并替换索引，原父列表未同步替换。`src/ArcFlow.App/UI/ToolWindows.cs:1112-1129` 界面又单独替换控件。自动展开则直接改节点类型和子列表，见 `src/ArcFlow.App/UI/PreviewStandaloneHost.cs:126-148`。**已见两种身份规则**，界面是否会重读旧节点待验证。

`src/ArcFlow.App/UI/PreviewStandaloneHost.cs:60-67,103-125,136-148` 载入时重置 autoExpanded，embeddedProbes 是宿主字段，未见切包时重置，candidates 则在每层递归重新计数。`ini.md:102-104` 只明确部分限额的单位，跨包共享是否符合原意待验证。建议让每次载入持有一个树对象和一个预算对象，分别提供 ReplaceNode 与 TryBeginProbe。明确“尝试数”和“成功展开数”，由消息层单独记录哪些子节点已发送。无需为每种叶节点派生类型。

### 较低 · P9　保留了缺少行为的公开接口

`src/ArcFlow.Core/Extraction/ExtractionService.cs:24-35,95-99,458-462,522-526` 的 SevenZipGExe、CopyCancelCleanup 未见生产读取，PrimaryOutput、PrimarySingle 有写入，嵌套选择实际读取 OutputsPlanItems 和 PrimaryOutputIsDir。`src/ArcFlow.Core/Verification/ArchiveCheckService.cs:46-59,163-185` 保存 config 字段，当前文件未见后续使用。`src/ArcFlow.Cli/Program.cs:1517-1529` 校验为了调用日志构建器还要模拟一个 ExtractionResult。应让日志接收真正需要的摘要，并停止在内部复制无消费字段。外部 DLL 消费者待验证，公开字段先标记兼容用途，不直接删除。

## 4. 关键对象的目标形态

以下是局部 C# 伪代码，省略校验细节和兼容包装。无需新建项目，示意类型名也不构成必须新增的类清单。

### 4.1 请求、帧和布局　用值与函数消除重复判断

`src/ArcFlow.Cli/Program.cs:1774-1803` 把四种嵌套模式转成两个布尔量，`src/ArcFlow.Core/Extraction/ExtractionService.cs:892-895,1222-1265` 再组合判断。`src/ArcFlow.App/UI/SettingsWindow.cs:299-304,641-660,2593-2599` 只有一个可见开关，打开设置时将两项按或运算合并。`ini.md:31-32` 明确规定了这次归一化，`packaging/ArcFlow-Agent.md:58` 又明确 CLI 支持四种模式。**两套语义都要保留。** 此处两个布尔量有四种有效组合，适合标志枚举。源包处理的三种互斥意图则用普通枚举。

```csharp
[Flags]
enum Nesting { Off = 0, Single = 1, Top = 2, All = Single | Top }
enum SourcePolicy { Keep, Recycle, RecycleIfPassword }
enum FrameKind { Root, Nested, Finalize }
enum LayoutStep { None, Direct, Folder, Smart }

static LayoutStep SelectLayout(FrameKind kind, Layout layout, string folder)
{
    if (kind == FrameKind.Finalize) return LayoutStep.None;
    if (layout == Layout.Direct) return LayoutStep.Direct;
    if (kind == FrameKind.Nested) return LayoutStep.Smart;
    return layout == Layout.Smart && String.IsNullOrEmpty(folder)
        ? LayoutStep.Smart : LayoutStep.Folder;
}
```

保留旧的注册 ID，三个谓词先共享这个函数。`src/ArcFlow.Core/Extraction/ExtractionService.cs:168-177,851-858,1281-1295` 的根、嵌套、收尾三种创建路径可分别用具名工厂，构造时选定 FrameKind。请求转换只做一次，复制列表和字典，保留旧 INI 键的拼写。无须为每个枚举值建立策略类。

### 4.2 结果和策略　让调用点读得出下一步

对应 P1–P3。进程负责执行，引擎负责解释，协调函数负责选择。每次尝试只返回一种分类。引擎成功后，布局操作仍有自己的结果。

```csharp
enum AttemptKind { Succeeded, Cancelled, Unsupported, RetryableFailure, Failed }
enum MoveKind { Moved, SamePath, CopiedSourceRetained, Failed }

interface IArchiveEngine
{
    AttemptResult TryExtract(AttemptRequest request, CancellationToken cancellation);
}

foreach (var engine in selectedEngines)
{
    if (cancellation.IsCancellationRequested) return AttemptResult.Cancelled();
    var result = engine.TryExtract(request, cancellation);
    if (result.Kind != AttemptKind.Unsupported &&
        result.Kind != AttemptKind.RetryableFailure) return result;
    failures.Add(result);
}
return AttemptResult.Exhausted(failures);
```

结果用私有构造和命名工厂。MoveOutcome.CopiedSourceRetained 必须保留目标、源和原因，调用方不能按完全失败盲目重试。引擎若无法满足必需选项，应在写文件前报告 Unsupported。取消过程中产生的输出要随尝试结果交还调用方。回收动作只在有资格执行时调用，替身只记录路径。具体错误保留操作名、路径和原始原因，UI 再转换为用户提示。

### 4.3 配置、密码与卷组　按行为选择封装程度

| 对象 | 最小接口与约束 |
|---|---|
| 配置编辑，`src/ArcFlow.Core/Config/ConfigService.cs:106-112,155-167`、`src/ArcFlow.App/UI/SettingsStandaloneHost.cs:1081-1112` | 服务接收 ChangeSet，对私有工作副本应用差量。回调不持有可再保存的原始文档。写入成功才替换内存状态。ConfigOptions 构造后固定，防止调用者改动后续快照的 AppDir。 |
| 密码库存储，`src/ArcFlow.Core/Passwords/PasswordLibraryStore.cs:25-36,60-61` | 保留专用 Store。授权检查与文本生成仍归它，配置和密码库共享最小的文件提交操作。避免引入提供任意增删改查的通用仓储。候选选择留在 P6 的会话。 |
| 卷组，`src/ArcFlow.Core/Archives/ArchiveDetect.Split.cs:111-131,806-848` | VolumeSnapshot 保存封闭的成员和检查结论，Selection 只记用户选项。组装期允许 List，交付时复制后再包只读视图。用输入列表变更测试验证快照不受影响。 |
| 配置表，`src/ArcFlow.Core/Config/ConfigBootstrapper.cs:24-36,73-85,137-143` | 内部只维护一组不可变 Entry，把缺键回退值和新配置初值分别命名。nesting 的回退值为 0，新配置初值为 1，不能为了去重直接合并。 |

### 4.4 设置、预览和监视　按生命周期分配状态

- **设置字段适配器。** P7 的数字输入只需一条注册记录，组合 SetStoredValue、尝试读取有效值、订阅变化、失焦校验。`src/ArcFlow.App/UI/SettingsPersistence.cs:136-145,228-245` 还要求失焦时优先恢复待确认值。保留这条规则。先覆盖数字与复选框，按需要扩展，避免引入反射式自动表单。
- **预览会话。** P8 的窗口负责选中项和展示，载入对象持有当前树、预算和授权。替换节点时先同步父容器和索引，然后发出变更。旧界面需要新 ID 时仍可传旧、新 ID 对。只把一个低成本操作移到该对象里就能测试“从父节点遍历和从索引查询得到同一节点”。
- **监视状态机。** `src/ArcFlow.Core/Watch/WatchServiceHost.cs:26-45,58-62,97-114,203-238` 同时允许 RequestScan 发信号和 ScanOnceNow 直接调用核心。后者绕过循环的暂停判断，仓内未见正式调用，实际并发影响待验证。对外保留发请求，单轮扫描测试直接使用 `src/ArcFlow.Core/Watch/WatchServiceCore.cs:128-136` 的 ScanOnce(now)。用 Stopped → Running ↔ Paused → Stopping → Stopped 表示生命周期，Dispose 后拒绝新请求。状态转换和扫描调度交给同一执行者，停止信号要能独立中断耗时操作。单改枚举无法保证线程安全。

### 4.5 明确不引入

- **不引入通用插件系统、抽象工厂族或 IoC 容器。** P1 的回收动作一个委托就够。P3 只有引擎确实存在不同参数和结果语义时才提取策略接口。
- **不把每个 DTO 都改成领域实体。** `src/ArcFlow.Core/Archives/ArchiveListService.cs:15-21` 的条目仅承载展示数据。P5 的卷组含联动派生值，才需要封闭构造。P8 的树先集中变更，暂缓 Visitor 和多层节点继承。
- **不全量套用 MVVM、事件总线或状态类层级。** 已有控件钩子、局部事件、路径检查枚举足够。`src/ArcFlow.App/UI/SettingsNumberBox.cs:50-63`、`src/ArcFlow.App/UI/TaskTimelineView.cs:391-392`、`src/ArcFlow.App/UI/SettingsPathCheck.cs:310-354` 展示了合适的复杂度。

## 5. 分阶段落地与验收

按收益、迁移风险和前置依赖排序。小表示局部方法或类型，中表示需要调整多个调用方，大表示要验证多种真实工具和兼容行为。每行可独立评审。涉及公开类型时，先加兼容重载并迁移仓内调用，确认外部使用后再收窄旧 API。

| 顺序 | 范围 | 收益 / 风险 / 工作量 | 最小交付与验收 |
|---|---|---|---|
| 1 | P1 测试替身 | 很高 / 中 / 小至中 | 正式入口只有回收站语义。替身验证何时调用、如何报告失败。旧子进程测试切换到隔离宿主，只在独立临时目录使用合成夹具。 |
| 2 | P2 移动结果 | 很高 / 中 / 中 | 先迁移 PlaceSmart 和 PlaceFolder，覆盖移动成功、同路径、复制后留源、移动异常。验证引擎成功且布局失败时两项事实均保留。 |
| 3 | P4 流水线 | 高 / 低 / 小 | 冻结步骤并统一观察回调异常策略。保留 `tests/ArcFlow.Tests/Program.cs:1507-1524,1560-1584` 顺序和 Stop 断言，另测两根帧、异类子帧、观察者抛异常。首批不改 When 求值时机。 |
| 4 | P5、P6 值对象与会话 | 高 / 低至中 / 中 | 分开迁移配置表、候选枚举和卷快照。检查查找与枚举一致、候选保序去重、空密码先试次数、构造后修改来源列表不改变快照。 |
| 5 | P3 引擎与取消 | 高 / 中高 / 大 | 先合并运行器再切换各引擎。替身验证取消后零次回退、不可用与执行失败可区分。补充 `tests/ArcFlow.Tests/Program.cs:2237-2252` 的真实引擎测试。 |
| 6 | 请求和布局、P7 设置 | 中高 / 中 / 中 | 对根帧、嵌套、收尾和各种布局做组合测试。CLI 四种嵌套模式、旧 INI 非对称值与设置合并行为分别验收。数字自动值往返，重复确认不覆盖新修改。 |
| 7 | P8 会话与监视状态 | 中高 / 中 / 中 | 分两次合入。树替换后父子和索引一致，跨包计数按约定重置。监视补暂停期间请求、重复停止、处置后调用，扩展 `tests/ArcFlow.Tests/Program.cs:2183-2207`。 |
| 8 | P9 清理接口 | 中 / 低至中 / 小 | 先查外部引用与序列化兼容性。只删除已证实无调用的内部代码，公开表面按版本弃用。 |

**首批建议只做 1–3。** 能直接回答“测试会做什么文件操作”“移动到了哪一步”“观察代码会不会改变执行”三个问题。旧行为未明确时，先写特征测试记录现状，再单独提交行为变更。若新类型只会原样转发，既不约束状态，也没有第二种实现或测试替身，就停止拆分。

## 6. 未覆盖范围

本轮核对当前工作树的 C# 类型、字段读写、构造及调用点，抽查 INI、CLI 约定和相关测试，重点是对象行为。未编译或运行示意代码、应用、测试、注册表或真实引擎。未实测 UI 重入、线程时序、外部 DLL 客户端、反射使用和旧版逐项兼容。仓内未见读取仅代表本基线静态检索结果。文中“高”描述设计风险，不表示已发生相应事故。
