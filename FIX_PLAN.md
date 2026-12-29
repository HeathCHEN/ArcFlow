# ArcFlow 修复执行计划

基线 `e5e0e98`，整合分支 `HeathCHEN/arcflow-audit-astra`。原三份评审保持原样。主责列表示逻辑分工，实际提交与状态随集成更新。跨模块修复由 Lead 负责联调和最终验收。

## 问题与验收映射

| 主责 | 批次 | 编号 | 文件（Core、UI、Cli 分别位于 src 对应项目，测试均在 tests/ArcFlow.Tests） | 验收 | 状态 |
|---|---|---|---|---|---|
| B | 0 | H10 A5 L02 | build.ps1、tools、workflows、tests/ArcFlow.Tests/Program.cs | 临时树内重建同版本保留旧目录，最新链接只在验收后切换。三组测试与 SKIP、引擎及最终 ZIP 冒烟，版本说明截断。 | 计划 |
| W | 0→2 | H02 H05 H07 M03 M04 M05 M06 A3 | Core/Watch、WatchTests.cs | 无按名结束进程，假 owner 与慢任务停止，配置刷新，5001 条、提示模式、补卷与产物跨重启不重入，不可读目录。 | 计划 |
| X | 0→2 | P1 H03 H04 M08 M10 M11 M12 M13 A1 P2 P3 | Core/Extraction、Execution、ExtractionTests.cs | 固定正式回收站实现，替身验证源包保留。冲突锁、批次失败、取消回退、落盘失败、重名上限、复制跳过与改名。 | 计划 |
| C | 1 | H08 H09 M18 M19 A4 P6 | Core/Config、Passwords、Util、ConfigTests.cs | 旧 INI 字节不变，交错保存、替换或备份失败保留原件，外部候选开关及去重。 | 计划 |
| V | 1→2 | M01 M02 H06 A6 P5 | Core/Archives、Verification、VolumeTests.cs | 卷组快照、防御复制、目录一次索引、缺尾补卷、零卷、孤儿卷、99/100 卷，探测与列目录使用代码页。 | 计划 |
| R | 2 | H01 M16 M17 A2 P8 | UI/PreviewStandaloneHost、ToolWindows、Core/Cache、PreviewTests.cs | 手动解锁复用，重名保护，切包不串树、缓存命中和失效、清理本次临时产物。 | 计划 |
| U | 2 | M20 M21 L01 L03 A7 P7 | UI/Settings*、WatchLogStore、Core/Shell、SettingsTests.cs | 修复重试与菜单契约、更新能力、错误提示，测试字段适配和保存确认。联调 W 的监视控制与 C 的导入接口。 | 计划 |
| K | 2 | M07 M09 M14 M15 A8 P9 | Cli/Program、Core/Compression、Tasks、CliTests.cs | 批次分组及目标、参数绑定、info、压缩无效输入、退出码和日志，中文空格路径、逐项对账 JSON，通知和任务页。 | 计划 |
| Lead | 0→3 | P4 | Core/Pipeline、PipelineTests.cs、程序集、文档及上述集成点 | 观察回调抛错、步骤副本、条件求值及异类子帧。统一接口、复核测试隔离、临时目录编译回归、报告。 | 计划 |

## 去重后的执行顺序

- 0 安全前置。B 隔离注册表、真实进程、用户目录与发布树。W 取消按名清理。X 去掉正式代码中环境切换永久删除。Lead 单独检查上述边界，过关前只读检查和编辑，不执行构建、测试、桌面程序。所有运行使用全新临时根。
- 1 纯对象和持久化。C 冻结 schema 并提供锁内编辑与导入。V 重用卷成员检查。Lead 收紧流水线观察接口。维持旧键、命令、日志、记录与旧名读取。
- 2 宿主到 Core 联调。W 和 K 交接通知、X 和 K 交接批次回收与选项、R 复用 X 和 C、U 复用 W 和 C。先串行保证结果语义。保留 WPF 双宿主、现有运行时、帧栈与小型测试宿主，不引入容器、数据库、总线或全窗 MVVM。
- 3 构建回归。按纯逻辑、隔离引擎、隔离桌面分组，外部程序及注册表操作不在真实桌面验证。静态检查和跳过不能冒充运行通过。每个编号记录文件、SHA、已修或剩余风险。只提交本地修复���支，不合并、不部署。

## 路线覆盖

| 报告 | 各项承接 |
|---|---|
| 审查改进 1–4 | 1 X/R/K 统一冲突与回收，2 V/W/X 目录索引及扫描计数，3 K/U/Lead 能力清单、README 与 INI，4 B 构建和测试分层。 |
| 架构路线 1–10 | 1 B，2 W/U，3 X/R，4 C/U，5 K，6 V，7 X/K，8 W/C，9 R/U，10 B/K/U/Lead。 |
| 模式目标 4.1–4.5 | X/K 帧工厂与嵌套值，X 引擎尝试和移动结果，C/V 不可变边界，U/R/W 会话及生命周期，Lead 复核保留项。 |
| 模式路线 1–8 | 1 X/B，2 X，3 Lead，4 V/C，5 X，6 K/U，7 R/W，8 K/X/V。 |
| 验证 P0 | W 假进程，X/R 同名冲突与落盘失败，C/U 备份和替换失败，W 关闭删源。 |
| 验证 P1 | V/K/W 分组矩阵，W 重启三轮、5001 条及暂停，K/R 中文路径、代码页、解锁和缓存，X/K 输出映射与跳过。 |
| 验证 P2 | C/U 多设置实例、导入重置与旧文件，B 人工发布树保护。 |
