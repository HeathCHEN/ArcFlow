namespace ArcFlow.Core.Flow
{
    public static class FlowDisplay
    {
        public static string StepTitle(string id)
        {
            switch (id)
            {
                case "frame-setup": return "帧初始化";
                case "volume-preflight": return "分卷预检与归一";
                case "content-gate": return "内容识别门禁";
                case "precheck": return "解压前预检";
                case "exclude-rules": return "排除规则";
                case "archive-scan": return "内嵌扫描 / 切片";
                case "extract-list": return "列目录 / 加密检测";
                case "password-probe": return "密码探测";
                case "embedded-extract": return "7-Zip 解压";
                case "fallback-engines": return "回退引擎";
                case "extract-classify": return "结果判定";
                case "output-rules": return "删除规则 / 清理空目录";
                case "output-final-rename": return "最终产物改名";
                case "nested-mark": return "嵌套帧回溯清理";
                case "watch-layer": return "下载监视层标记";
                case "layout-direct": return "直接输出到目标目录";
                case "layout-folder": return "同名文件夹布局";
                case "layout-smart": return "智能布局";
                case "nested-expand": return "压入嵌套帧";
                case "nested-cleanup": return "嵌套中间包回收";
                case "copy-watch-before": return "监视复制前通知";
                case "copy-outputs": return "复制到目标目录";
                case "copy-delete-originals": return "复制后删除原产物";
                case "copy-watch-after": return "监视复制后通知";
                case "finalize-maintain": return "维护密码记录";
                case "mojibake-auto": return "乱码检测 / 自动还原";
                case "mojibake-tool": return "乱码工具兜底";
                case "finalize-mojibake": return "延迟复制兜底";
                case "finalize-delete-sources": return "删除源文件";
                case "preview-connect": return "连接与初始化";
                case "preview-load": return "读取目录 / 规则投影";
                case "preview-probe-plan": return "探测计划";
                case "preview-password": return "密码阶段";
                case "preview-node-probe": return "逐层探测";
                case "preview-close": return "关闭与清理";
                case "watch-startup": return "监听启动";
                case "watch-settings": return "读取配置";
                case "watch-loop": return "监听主循环";
                case "watch-cleanup": return "监听收尾清理";
                case "watch-notify-sync": return "同步目录事件通知";
                case "watch-notify-flush": return "应用目录事件";
                case "watch-prune": return "清理失效标记";
                case "watch-scan": return "扫描监视目录";
                case "watch-recover": return "恢复遗留标记";
                case "watch-pending-volumes": return "等待分卷补齐";
                case "watch-stable": return "稳定性检查";
                case "watch-prompt": return "提示或自动处理";
                case "watch-dispatch": return "派发解压流水线";
                case "watch-after": return "回溯复查";
                case "watch-wait": return "等待下一次扫描";
                case "watch-cycle-cleanup": return "回溯清理本轮";
                case "load": return "读取目录与编码";
                case "preview-cache": return "预览缓存";
                case "password-stage": return "密码处理";
                case "depth-guard": return "探测预算与深度限制";
                case "direct-expand": return "按当前后缀展开";
                case "embedded-expand": return "内藏压缩包探测";
                case "probe-cleanup": return "探测临时清理";
                case "auto-probe-disabled": return "后台自动探测";
                case "preview-rules": return "排除 / 删除 / 重命名规则";
                case "tree-projection": return "预览结构投影";
                case "write-cache": return "写入预览缓存";
                case "close-cleanup": return "关闭与清理";
                default: return id;
            }
        }

        public static string StepDetailFallback(string id)
        {
            switch (id)
            {
                case "frame-setup": return "创建隔离临时目录、设置工作目录、准备结果报告";
                case "volume-preflight": return "分卷归一到第一卷；缺卷/未下完等待；RAR5 .r32 单卷不误判";
                case "content-gate": return "内容识别开关控制的入口门禁";
                case "precheck": return "检查目标盘/临时盘空间与同名冲突";
                case "exclude-rules": return "按当前排除扩展名/名称重新生成 7-Zip 排除参数";
                case "archive-scan": return "内容探测/内嵌扫描/切片/--as-ext 别名，取消时清理临时切片";
                case "extract-list": return "7-Zip 列目录探测加密与读取状态";
                case "password-probe": return "密码库/字典/手动输入与自动保存策略";
                case "embedded-extract": return "7-Zip x 解压（密码/排除参数/别名切片）";
                case "fallback-engines": return "bsdtar / WinRAR 回退重试";
                case "extract-classify": return "产物检查、空包成功、失败归类、临时清理";
                case "output-rules": return "deleteExp 移入回收站并清理空目录；改名规则已移至最终产物步骤";
                case "output-final-rename": return "全部嵌套解压完成后，对最终产物应用 renameExt/renameName/renameExp";
                case "nested-mark": return "嵌套帧入栈/出栈标记；出栈时回收成功解开的单卷中间包";
                case "watch-layer": return "下载监视层标记嵌套/外层路径，回溯时恢复";
                case "layout-smart": return "单顶层保留，多顶层直接放入，不套压缩包名文件夹";
                case "layout-folder": return "创建同名文件夹并按需编号";
                case "nested-expand": return "按嵌套开关展开内层/顶层嵌套压缩包";
                case "nested-cleanup": return "回收成功解开的单卷嵌套中间包";
                case "copy-watch-before": return "下载监视复制前通知";
                case "copy-outputs": return "回溯阶段复制文件/文件夹到目标文件夹（含复制确认与取消清理）";
                case "copy-delete-originals": return "复制成功后按配置删除解压产物";
                case "copy-watch-after": return "下载监视复制后通知";
                case "finalize-maintain": return "维护密码使用次数与成功密码缓存";
                case "mojibake-auto": return "检测乱码名并按编码往返校验自动还原";
                case "mojibake-tool": return "调用修复工具并在改名完成后自动关闭";
                case "finalize-mojibake": return "无工具调用时执行延迟复制";
                case "finalize-delete-sources": return "按配置在成功后删除源文件";
                case "preview-connect": return "连接设置窗口并初始化预览状态";
                case "preview-load": return "解析目录、探测编码、应用规则并渲染树";
                case "preview-probe-plan": return "缓存检查、外层密码门、候选与阶段计划";
                case "preview-password": return "外层/内层密码库、解锁与手动输入";
                case "preview-node-probe": return "逐节点运行 preview-probe 步骤";
                case "preview-close": return "断开连接并清理预览临时目录";
                case "watch-startup": return "单实例锁 / 所有权 / 状态载入";
                case "watch-settings": return "读取监视/自动/通知配置";
                case "watch-loop": return "循环调度扫描周期";
                case "watch-cleanup": return "回溯：关闭句柄 / 释放锁 / 清理";
                case "watch-notify-sync": return "同步目录事件通知句柄";
                case "watch-notify-flush": return "应用目录事件 / 溢出对账";
                case "watch-prune": return "清理失效处理标记";
                case "watch-scan": return "扫描监视目录";
                case "watch-recover": return "恢复 .解压中 遗留 / 清理失效项";
                case "watch-pending-volumes": return "分卷暂存 / 补齐后继续";
                case "watch-stable": return "稳定性检查 / 占用重试";
                case "watch-prompt": return "自动处理或弹窗询问";
                case "watch-dispatch": return "调用解压流水线（被监视文件）";
                case "watch-after": return "回溯：复查分卷 / 等待下一次扫描";
                case "watch-wait": return "等待目录事件 / 间隔 / 稳定期";
                case "watch-cycle-cleanup": return "回溯：清理本轮临时扫描状态";
                case "load": return "读取压缩包目录与文件名编码";
                case "preview-cache": return "复用/写入预览缓存";
                case "password-stage": return "验证外层/内层密码";
                case "depth-guard": return "限制探测深度、候选数和体积";
                case "direct-expand": return "按当前后缀展开嵌套";
                case "embedded-expand": return "内容识别内藏压缩包";
                case "probe-cleanup": return "失败/取消时清理探测临时目录";
                case "preview-rules": return "排除/删除/重命名规则";
                case "tree-projection": return "投影预计解压结构";
                case "write-cache": return "写入目录/树缓存";
                case "close-cleanup": return "关闭连接并清理预览临时目录";
                default: return "";
            }
        }

        public static string Phase(string id)
        {
            switch (id)
            {
                case "frame-setup":
                case "volume-preflight":
                case "content-gate":
                case "precheck":
                    return "准备与预检";
                case "exclude-rules":
                case "archive-scan":
                case "extract-list":
                case "password-probe":
                case "embedded-extract":
                case "fallback-engines":
                case "extract-classify":
                    return "解压引擎";
                case "output-rules":
                case "layout-folder":
                case "layout-smart":
                case "layout-direct":
                    return "输出整理与规则";
                case "output-final-rename":
                    return "最终产物";
                case "nested-mark":
                case "watch-layer":
                case "nested-expand":
                case "nested-cleanup":
                    return "嵌套展开";
                case "copy-watch-before":
                case "copy-outputs":
                case "copy-delete-originals":
                case "copy-watch-after":
                    return "复制结果";
                case "finalize-maintain":
                case "mojibake-auto":
                case "mojibake-tool":
                case "finalize-mojibake":
                case "finalize-delete-sources":
                    return "任务收尾";
                case "preview-connect":
                case "preview-load":
                case "preview-probe-plan":
                case "preview-password":
                case "load":
                case "preview-cache":
                case "password-stage":
                    return "加载与密码";
                case "preview-node-probe":
                    return "后台探测";
                case "depth-guard":
                case "direct-expand":
                case "embedded-expand":
                case "probe-cleanup":
                case "auto-probe-disabled":
                    return "后台探测";
                case "preview-rules":
                case "tree-projection":
                case "write-cache":
                    return "结构与规则";
                case "preview-close":
                case "close-cleanup":
                    return "收尾";
                case "watch-startup":
                case "watch-settings":
                case "watch-loop":
                case "watch-cleanup":
                    return "监听会话";
                case "watch-notify-sync":
                case "watch-notify-flush":
                case "watch-prune":
                case "watch-scan":
                case "watch-recover":
                case "watch-pending-volumes":
                case "watch-stable":
                case "watch-prompt":
                case "watch-dispatch":
                case "watch-after":
                case "watch-wait":
                case "watch-cycle-cleanup":
                    return "监听扫描周期";
                default:
                    return "";
            }
        }
    }
}
