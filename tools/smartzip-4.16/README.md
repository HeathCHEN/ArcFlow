# SmartZip 4.16 原始工具归档

本目录保留 SmartZip 4.16.0（build 174）原始仓库 `tools/` 下的非测试辅助工具与少量根目录工具/构建资源：

- `get-7zip-zstd.ps1`、`get-release-notes.ps1`
- `install-shell.ps1`、`uninstall-shell.ps1`
- `update-localization.ps1`
- 原始 AHK 编译/运行工具：`AutoHotkey32.exe`、`AutoHotkey64.exe`、`Ahk2Exe.exe`
- `Update.ps1`（原始更新脚本）与 `root-misc/`（setup/ico 等）
- 原始回归测试脚本见 `tests\smartzip-4.16\`

这些文件面向 SmartZip 4.16 的 AutoHotkey 实现与发布流程，作为迁移对照和来源归档保留；ArcFlow 当前构建不依赖它们。ArcFlow 的构建、测试与发布入口以仓库根目录 `build.ps1`、`tools\run-regression.ps1` 与 `tests\ui-smoke.ps1` 为准。