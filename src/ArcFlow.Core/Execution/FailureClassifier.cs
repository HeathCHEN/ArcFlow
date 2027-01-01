using System;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Execution
{
    internal enum FailureKind
    {
        None,
        WrongPassword,
        NoPassword,
        Truncated,
        UnsupportedFormat,
        Crc,
        Permission,
        DiskFull,
        MissingEngine,
        Timeout,
        Cancelled,
        LinkRejected,
        NoOutput,
        Other
    }

    /// <summary>
    /// 旧版 CheckEncrypted / DescribePasswordProbe 的失败原因归类。
    /// 只输出去密码后的原因文本，任何日志/步骤/异常都不包含候选密码。
    /// </summary>
    internal static class FailureClassifier
    {
        internal const string WrongPasswordReason = "密码错误或压缩包已加密";
        internal const string TruncatedReason = "压缩包不完整：缺少后续分卷（.z02/.z03…）或文件未下载完整";
        internal const string UnsupportedReason = "无法读取压缩包（不是压缩包、格式不支持或文件已损坏）";
        internal const string CrcReason = "压缩包数据损坏（CRC 校验失败）";
        internal const string PermissionReason = "权限不足或目标文件被占用";
        internal const string DiskFullReason = "磁盘空间不足";
        internal const string NoOutputReason = "未能解压出任何文件（可能是密码错误、格式不支持或压缩包已损坏）";

        public static FailureKind ClassifyText(string text, out string reason)
        {
            text = text ?? "";
            reason = "";
            // 旧 DescribePasswordProbe 顺序：先判定密码错误，再判定缺卷/损坏。
            if (Regex.IsMatch(text, @"(?i)wrong password|enter password|incorrect password|password is incorrect|bad password|wrong passphrase|incorrect passphrase|encrypted = \+|password error"))
            {
                reason = WrongPasswordReason;
                return FailureKind.WrongPassword;
            }
            if (Regex.IsMatch(text, @"(?i)unexpected end of archive|unexpected end|truncated (?:archive|file|zip|tar)|missing volume|缺少分卷"))
            {
                reason = TruncatedReason;
                return FailureKind.Truncated;
            }
            if (Regex.IsMatch(text, @"(?i)there is not enough space on the disk|not enough space|no space left on device|disk full|磁盘空间不足|磁盘已满"))
            {
                reason = DiskFullReason;
                return FailureKind.DiskFull;
            }
            if (Regex.IsMatch(text, @"(?i)data error|crc failed|crc error|checksum error|checksum failed"))
            {
                reason = CrcReason;
                return FailureKind.Crc;
            }
            if (Regex.IsMatch(text, @"(?i)cannot open the file as archive|can not open the file as archive|cannot open encrypted archive|is not rar archive|unrecognized archive format|unknown archive format|unsupported method|not supported|headers error"))
            {
                reason = UnsupportedReason;
                return FailureKind.UnsupportedFormat;
            }
            if (Regex.IsMatch(text, @"(?i)access is denied|permission denied|拒绝访问|being used by another process|cannot create|create file error|cannot open output file"))
            {
                reason = PermissionReason;
                return FailureKind.Permission;
            }
            return FailureKind.None;
        }

        public static FailureKind ClassifySevenZip(string text, int exitCode, out string reason)
        {
            var kind = ClassifyText(text, out reason);
            if (kind != FailureKind.None) return kind;
            if (exitCode == 2)
            {
                reason = UnsupportedReason;
                return FailureKind.UnsupportedFormat;
            }
            if (exitCode == 255)
            {
                reason = "";
                return FailureKind.Cancelled;
            }
            if (exitCode != 0)
            {
                reason = "7-Zip 退出码 " + exitCode;
                return FailureKind.Other;
            }
            return FailureKind.None;
        }

        public static FailureKind ClassifyUnrar(string text, int exitCode, out string reason)
        {
            text = text ?? "";
            reason = "";
            if (Regex.IsMatch(text, @"(?i)incorrect password|wrong password|password is incorrect|encrypted file"))
            {
                reason = WrongPasswordReason;
                return FailureKind.WrongPassword;
            }
            var kind = ClassifyText(text, out reason);
            if (kind == FailureKind.WrongPassword) return kind;
            if (kind != FailureKind.None) return kind;
            if (exitCode == 11)
            {
                reason = WrongPasswordReason;
                return FailureKind.WrongPassword;
            }
            if (exitCode == 3)
            {
                reason = CrcReason;
                return FailureKind.Crc;
            }
            if (exitCode == 10)
            {
                reason = NoOutputReason;
                return FailureKind.NoOutput;
            }
            if (exitCode == 4 || exitCode == 5 || exitCode == 6 || exitCode == 9)
            {
                reason = PermissionReason;
                return FailureKind.Permission;
            }
            if (exitCode == 255 || exitCode == 12)
            {
                reason = "";
                return FailureKind.Cancelled;
            }
            if (exitCode != 0 && exitCode != 1)
            {
                reason = "UnRAR 退出码 " + exitCode;
                return FailureKind.Other;
            }
            return FailureKind.None;
        }

        public static FailureKind ClassifyWinRar(string text, int exitCode, out string reason)
        {
            text = text ?? "";
            reason = "";
            if (Regex.IsMatch(text, @"(?i)incorrect password|wrong password|password is incorrect|encrypted file"))
            {
                reason = WrongPasswordReason;
                return FailureKind.WrongPassword;
            }
            var kind = ClassifyText(text, out reason);
            if (kind == FailureKind.WrongPassword) return kind;
            if (kind != FailureKind.None) return kind;
            switch (exitCode)
            {
                case 0:
                case 1:
                    return FailureKind.None;
                case 3:
                    reason = CrcReason;
                    return FailureKind.Crc;
                case 5:
                case 6:
                case 9:
                    reason = PermissionReason;
                    return FailureKind.Permission;
                case 10:
                    reason = NoOutputReason;
                    return FailureKind.NoOutput;
                case 11:
                    reason = WrongPasswordReason;
                    return FailureKind.WrongPassword;
                case 255:
                case 12:
                    reason = "";
                    return FailureKind.Cancelled;
                case 2:
                    reason = UnsupportedReason;
                    return FailureKind.UnsupportedFormat;
                default:
                    reason = "WinRAR 退出码 " + exitCode;
                    return FailureKind.Other;
            }
        }

        public static FailureKind ClassifyBsdtar(string text, int exitCode, out string reason)
        {
            text = text ?? "";
            reason = "";
            if (Regex.IsMatch(text, @"(?i)incorrect passphrase|wrong passphrase|couldn't read passphrase|passphrase"))
            {
                reason = WrongPasswordReason;
                return FailureKind.WrongPassword;
            }
            var kind = ClassifyText(text, out reason);
            if (kind != FailureKind.None) return kind;
            if (Regex.IsMatch(text, @"(?i)unrecognized archive format|cannot open|could not open|archive format"))
            {
                reason = UnsupportedReason;
                return FailureKind.UnsupportedFormat;
            }
            if (exitCode != 0)
            {
                reason = "bsdtar 退出码 " + exitCode;
                return FailureKind.Other;
            }
            return FailureKind.None;
        }

        /// <summary>
        /// 回退引擎失败时选择最终对用户展示的原因：保留旧版优先级——
        /// 链接拒绝/超时/权限总是暴露；识别为 RAR 时使用 WinRAR/UnRAR 的明确结论；
        /// 其余格式保留 7-Zip 原本的密码/损坏/缺卷原因，避免被备用工具的泛化错误覆盖。
        /// </summary>
        public static string Combine(string primaryReason, string fallbackReason, FailureKind fallbackKind, bool rarDetected)
        {
            primaryReason = primaryReason ?? "";
            fallbackReason = fallbackReason ?? "";
            if (fallbackReason == "") return primaryReason;
            if (fallbackKind == FailureKind.LinkRejected || fallbackKind == FailureKind.Timeout || fallbackKind == FailureKind.Permission)
                return fallbackReason;
            if (rarDetected && (fallbackKind == FailureKind.MissingEngine || fallbackKind == FailureKind.NoPassword
                || fallbackKind == FailureKind.WrongPassword || fallbackKind == FailureKind.UnsupportedFormat
                || fallbackKind == FailureKind.NoOutput || fallbackKind == FailureKind.Other))
                return fallbackReason;
            return primaryReason != "" ? primaryReason : fallbackReason;
        }
    }
}
