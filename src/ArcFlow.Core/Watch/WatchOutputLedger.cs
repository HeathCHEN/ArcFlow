using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    /// <summary>
    /// 跨进程共享的解压产物台账。手动/右键/CLI/设置任务解压结束后（成功、失败、取消、嵌套），
    /// 把落在监视目录内的输出根目录/真实产物登记到 watch-state outputs；目录用 tree 标记，
    /// 监听扫描会整棵跳过，不再把已解压目录里的 .var/zip 当成新下载。
    /// </summary>
    public static class WatchOutputLedger
    {
        public static string DefaultDataDir()
        {
            var baseDir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(baseDir)) baseDir = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
            return PathUtil.DataDir(baseDir);
        }

        public static int RecordResult(ConfigSnapshot config, ExtractionResult result, string dataDir = null)
        {
            if (config == null || result == null) return 0;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (result.LocalOutputs != null)
                foreach (var p in result.LocalOutputs) paths.Add(p);
            if (result.Outputs != null)
                foreach (var p in result.Outputs) paths.Add(p);
            if (result.WatchOwnedPaths != null)
                foreach (var p in result.WatchOwnedPaths) paths.Add(p);
            if (result.Copies != null)
                foreach (var copy in result.Copies)
                {
                    if (copy == null) continue;
                    paths.Add(copy.Source);
                    paths.Add(copy.Path);
                }
            return Record(config, paths, dataDir);
        }

        public static int Record(ConfigSnapshot config, IEnumerable<string> paths, string dataDir = null)
        {
            if (config == null || paths == null) return 0;
            var watchDirs = WatchStateStore.WatchDirsFromConfig(config);
            if (watchDirs.Count == 0) return 0;
            var rootKeys = watchDirs.Select(WatchStateStore.PathKey).Where(k => k != "").Distinct().ToList();
            if (rootKeys.Count == 0) return 0;
            var time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var chosen = new Dictionary<string, WatchStateOutput>(StringComparer.OrdinalIgnoreCase);
            var dirs = new List<string>();
            foreach (var raw in paths)
            {
                var normalized = WatchStateStore.NormalizePath(raw);
                if (normalized == "" || normalized.Length <= 3) continue;
                if (WatchStateStore.IsArcFlowStagingPath(normalized)) continue;
                var isDir = Directory.Exists(normalized);
                var isFile = !isDir && File.Exists(normalized);
                if (!isDir && !isFile) continue;
                var key = WatchStateStore.PathKey(normalized);
                if (!rootKeys.Any(root => WatchStateStore.PathIsUnder(key, root))) continue;
                // Never register a watched folder root or one of its ancestors as an output.
                if (rootKeys.Any(root => WatchStateStore.PathIsUnder(root, key))) continue;
                if (isDir)
                {
                    chosen[key] = new WatchStateOutput
                    {
                        Path = normalized, Time = time, Sig = WatchStateStore.OutputTreeSig
                    };
                    dirs.Add(key);
                }
                else
                {
                    chosen[key] = new WatchStateOutput
                    {
                        Path = normalized, Time = time, Sig = WatchStateStore.PathStamp(normalized)
                    };
                }
            }
            if (dirs.Count > 0)
            {
                foreach (var kv in chosen.ToArray())
                {
                    if (kv.Value.Sig == WatchStateStore.OutputTreeSig) continue;
                    if (dirs.Any(d => !string.Equals(d, kv.Key, StringComparison.OrdinalIgnoreCase)
                        && WatchStateStore.PathIsUnder(kv.Key, d)))
                        chosen.Remove(kv.Key);
                }
            }
            if (chosen.Count == 0) return 0;
            if (string.IsNullOrEmpty(dataDir)) dataDir = DefaultDataDir();
            try { return new WatchStateStore(dataDir).MergeOutputs(chosen.Values); }
            catch { return 0; }
        }
    }
}
