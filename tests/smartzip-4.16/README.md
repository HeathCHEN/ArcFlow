# SmartZip 4.16 原始回归测试归档

本目录保留 SmartZip 4.16.0（build 174）原始仓库 `tools/` 下的回归测试脚本与 AHK 单测入口，未改写其文件名与内部逻辑：

- 统一入口：`run-regression.ps1`（profile：`quick`/`headless`/`ui`/`notify`/`full`）
- 测试隔离：`isolate-test-env.ps1`
- 聚合/界面自测：`selftest.ps1`、`selftest-ui.ps1`
- 各专项测试：`test-*.ps1`、`test-*.ahk`
- AHK 单元测试：`pipeline-unit.ahk`、`settings-deeplink-unit.ahk`
- 监视测试辅助：`watch-test-session.ps1`、`watch-test-watchdog.ps1`

## 说明

这些脚本面向原始 SmartZip 4.16 的 AutoHotkey/WPF 实现、发布包与 AHK 模块源码，依赖 `modules\Pipeline.ahk`、`SmartZip.exe`、AutoHotkey 等基线文件；在 ArcFlow 纯 C# 移植仓库中作为行为对照与回归用例设计参考保留，不能直接替代 ArcFlow 当前回归入口。

ArcFlow 当前可运行的回归入口：

- 核心/CLI/INI/任务日志/监视/预览策略回归：`build.ps1` 构建并运行 `artifacts\ArcFlow.Tests.exe`
- WPF 设置与预览 UI 自动化冒烟：`tests\ui-smoke.ps1`
- 分层包装入口：`tools\run-regression.ps1`

原始 4.16 回归设计文档见 `docs\smartzip-4.16\regression-test-plan.md` 与 `docs\smartzip-4.16\testing-rules.md`，非测试工具见 `tools\smartzip-4.16\`。