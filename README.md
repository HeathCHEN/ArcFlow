# ArcFlow

ArcFlow 是 SmartZip 4.16 的纯 C# / WPF 迁移项目。

- 目标：保留现有 SmartZip WPF 设置界面、预览界面、主题、本地化与全部功能行为；
- 不保留 AutoHotkey 作为核心运行时；
- 兼容 SmartZip 的 INI 配置、CLI 命令/参数、任务日志、下载监视记录和预览结构；
- 迁移原则：先行为等价，再整理架构；每个模块的状态必须归还给该模块自有的上下文对象，禁止把 AHK 的共享 `this` 状态直接搬进 C# 单例/全局字段。

## 文档

- [docs/state-ownership.md](docs/state-ownership.md)
- [docs/migration-plan.md](docs/migration-plan.md)

## 状态

初始脚手架阶段。以 SmartZip v4.16（4.16.0, build 174）作为行为对照基线。
