# ArcFlow 状态归属设计

## 原则

1. 每个模块只维护自己的状态；跨模块只通过明确的接口/上下文读写。
2. 每次任务创建独立 `TaskContext`；每层嵌套帧创建独立 `FrameContext`；禁止任务级共享字段挂在单例上。
3. 步骤只接收 `StepContext`（任务 + 当前帧 + 所需服务），不再通过 `this` 访问任意模块字段。
4. 外部契约（INI、CLI、任务日志、监视记录、预览树）保持与 SmartZip 4.16 兼容，内部状态优先使用强类型对象。

## 流水线的执行约定

步骤按 order 稳定排序，同级帧按倒序压栈、正序执行。每个帧的条件在压栈时确定，只能依赖当时已经固定的输入。当前帧设置 Stop 后跳过其余下行步骤，已有子帧和已进入步骤的回溯仍继续执行。资源释放使用独立的 finally，业务操作只在满足自身成功条件后执行。

进度订阅使用 `PipelineProgress.Observe`。它提供只读事件快照，观察回调抛错时可通过 `ObserverFault` 获取事件名与异常类型。旧 `IPipelineObserver` 为兼容受信调用方仍能读取具体帧。查询 `ActiveSteps` 得到的步骤副本不影响下次运行。对应测试见 `TestPipelineRepairs` 和 `TestPipelineEngine`。

## 状态归属设计目标

| 状态 | 归属对象 | 生命周期 |
| --- | --- | --- |
| 解析后的配置、默认值、规则表 | `ConfigSnapshot`（由 `ConfigService` 加载） | 每次任务/每次设置读取 |
| 压缩包格式、内嵌探测结果、别名/切片路径 | `ArchiveScanResult`（`ScanStep` 内） | 单帧 |
| 当前帧输入路径、临时目录、分卷信息、提取结果 | `FrameContext` | 单帧 |
| 任务级输出列表、产物 owner、wrapper 保留名、复制映射 | `OutputRegistry` | 单次任务 |
| 最终产物布局/改名/复制/删除后置处理状态 | `OutputPostProcessor` 内部状态 | 单次任务/根帧回溯 |
| 密码候选、缓存、最近密码、已用密码、锁定状态 | `PasswordSession` | 单次任务（外部库/保护解锁另由 `VaultService` 管理） |
| 全局解压互斥锁持有状态 | `ExtractionLock`（`LockManager`） | 单个解压任务 |
| 下载监视目录、文件状态、pending volume、通知、去重 | `WatchJobContext` / `WatchStateStore` | 监视进程 / 单个下载任务 |
| 预览会话、缓存、树模型、密码状态 | `PreviewSession` | 单次预览窗口 |
| 预览逐候选探测的 stage/expanded/branch/跳过原因计数 | `ProbeFrame`（`ProbeContext`） | 单节点探测帧 |
| 任务日志、阶段、耗时、错误/跳过/密码记录 | `TaskLogSession` | 单次任务 |
| 设置窗口字段、未保存改动、校验状态 | `SettingsViewModel` / 现有 WPF 设置状态 | 设置窗口 |

## 禁止事项

- 禁止用 `static`/单例保存会随任务/帧变化的状态（唯一例外：不可变配置缓存、系统级互斥量句柄/注册表 owner 等由对应服务管理）；
- 禁止在一个步骤里直接修改另一个模块的内部集合；
- 禁止把 AHK 的隐式全局状态（`this.outputs`、`this.detectedArchiveFormat`、`activeRootId`、预览 `frame` 共享字段等）直接移植成 C# 字段；
- 禁止新增依赖步骤执行顺序的隐式假设；需要顺序时用显式帧/上下文传递。
