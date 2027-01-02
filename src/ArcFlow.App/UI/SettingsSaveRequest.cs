using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using ArcFlow.Core.Config;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ArcFlow.Tests")]

namespace ArcFlow.Settings
{
    // Only this adapter knows the positional format of the legacy pipe.
    internal sealed class SettingsSaveRequest
    {
        internal static readonly string[] RuleSections = { "compressExclude", "ext", "extExp", "extForOpen",
            "excludeExt", "excludeName", "deleteExp", "renameExt", "renameName", "renameExp" };
        internal readonly string Id;
        internal readonly ReadOnlyDictionary<string, string> Fields;
        internal readonly ReadOnlyDictionary<string, ReadOnlyCollection<string>> Rules;

        internal SettingsSaveRequest(string id, IDictionary<string, string> fields, IDictionary<string, string[]> rules)
        {
            Id = id;
            Fields = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(fields));
            Rules = new ReadOnlyDictionary<string, ReadOnlyCollection<string>>(
                rules.ToDictionary(pair => pair.Key, pair => Array.AsReadOnly(pair.Value.ToArray())));
        }

        internal bool Matches(string id)
        {
            return Id == "apply" ? string.IsNullOrEmpty(id) || id == Id : id == Id;
        }

        internal string[] Encode()
        {
            var values = new List<string> { "save", Id, Fields.Count.ToString(CultureInfo.InvariantCulture) };
            foreach (var field in Fields)
            {
                values.Add(field.Key);
                values.Add(field.Value);
            }
            foreach (var rule in Rules)
            {
                values.Add(rule.Key);
                values.Add(rule.Value.Count.ToString(CultureInfo.InvariantCulture));
                values.AddRange(rule.Value);
            }
            return values.ToArray();
        }

        private static int Count(string[] data, ref int index, int width)
        {
            int count;
            if (index >= data.Length || !int.TryParse(data[index++], NumberStyles.None, CultureInfo.InvariantCulture, out count)
                || count > (data.Length - index) / width)
                throw new FormatException(Localization.T("保存请求不完整。"));
            return count;
        }

        internal static SettingsSaveRequest Decode(string[] data)
        {
            Guid id;
            if (data.Length < 3 || data[0] != "save" || data[1] != "apply" && !Guid.TryParseExact(data[1], "N", out id))
                throw new FormatException(Localization.T("保存请求编号无效。"));
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rules = new Dictionary<string, string[]>();
            var index = 2;
            var count = Count(data, ref index, 2);
            for (int i = 0; i < count; i++)
            {
                var entry = ConfigSchema.Find(data[index++]);
                if (entry == null || entry.Section == "temp") throw new FormatException(Localization.T("未知设置项。"));
                fields.Add(entry.Key, data[index++]);
            }
            while (index < data.Length)
            {
                var key = data[index++];
                if (key != "watchDirs" && key != "passFiles" && !RuleSections.Contains(key))
                    throw new FormatException(Localization.T("未知规则列表。"));
                var length = Count(data, ref index, 1);
                var values = new string[length];
                Array.Copy(data, index, values, 0, length);
                index += length;
                rules.Add(key, values);
            }
            return new SettingsSaveRequest(data[1], fields, rules);
        }

        internal ConfigChangeSet Changes()
        {
            var changes = new ConfigChangeSet();
            foreach (var field in Fields) changes.Set(field.Key, field.Value);
            foreach (var rule in Rules) changes.ReplaceList(rule.Key, rule.Value);
            return changes;
        }
    }
}
