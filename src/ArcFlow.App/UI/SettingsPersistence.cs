using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ArcFlow.Settings
{
    internal sealed partial class SettingsWindow
    {
        private const string ConfigurationFileFilter = "ArcFlow 配置文件|*.ini";
        private readonly Dictionary<string, string> savedFields = new Dictionary<string, string>();
        private readonly Dictionary<string, string[]> savedRules = new Dictionary<string, string[]>();
        private readonly Queue<string[]> actionsAfterSave = new Queue<string[]>();
        private readonly DispatcherTimer saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        private readonly Dictionary<string, SettingsFieldAdapter> adapters = new Dictionary<string, SettingsFieldAdapter>();
        private SettingsSaveRequest pendingSave;
        private bool numberedSaves;
        private bool settingsReady;
        private bool closeAfterSave;
        private bool allowClose;
        private bool configurationImportPending;

        private void ImportConfiguration()
        {
            var file = new OpenFileDialog {
                Title = Localization.T("导入 ArcFlow 配置"), Filter = Localization.T(ConfigurationFileFilter), DefaultExt = ".ini"
            };
            if (file.ShowDialog(this) != true)
                return;
            if (!SettingsMessageDialog.Confirm(this, Localization.T("导入配置"),
                Localization.T("导入会替换当前配置和密码库。ArcFlow 会先备份当前配置，导入后重新加载设置。")
                + "\n\n" + Localization.T("请先确认配置来源可信，并核对外部工具路径、自动监视、复制和删除源文件设置。"), Localization.T("导入")))
                return;

            configurationImportPending = true;
            body.IsEnabled = false;
            SendAfterSaving("import-config", file.FileName);
        }

        private void ResetAllSettings()
        {
            if (!SettingsMessageDialog.Confirm(this, Localization.T("重置设置"),
                Localization.T("重置会把整个软件的所有设置和规则恢复为默认值，但不会重置密码库（已保存的密码、密码库保护、外部密码库位置、密码/字典文件列表都会保留）。当前配置会先备份到程序目录。继续吗？"),
                Localization.T("重置")))
                return;
            configurationImportPending = true;
            body.IsEnabled = false;
            SendAfterSaving("reset-settings");
        }

        private void SettingsReset(string backupName)
        {
            SettingsMessageDialog.Info(this, Localization.T("重置设置"),
                Localization.T("已重置全部设置，密码库已保留。原配置已备份到程序目录中的「") + backupName + Localization.T("」。"));
            if (!numberedSaves) Send("restart-settings");
        }

        private void ExportConfiguration()
        {
            var file = new SaveFileDialog {
                Title = Localization.T("导出 ArcFlow 配置"), Filter = Localization.T(ConfigurationFileFilter),
                FileName = Localization.T("ArcFlow-配置备份.ini"), DefaultExt = ".ini", AddExtension = true, CheckPathExists = true
            };
            if (file.ShowDialog(this) == true)
                SendAfterSaving("export-config", file.FileName);
        }

        private void ConfigurationImported(string backupName)
        {
            SettingsMessageDialog.Info(this, Localization.T("导入配置"),
                Localization.T("配置已导入。原配置已备份到程序目录中的「") + backupName + Localization.T("」。"));
            if (!numberedSaves) Send("restart-settings");
        }

        private void BeginConfigurationReload()
        {
            settingsReady = false;
            saveTimer.Stop();
            actionsAfterSave.Clear();
            savedRules.Clear();
            savedFields.Clear();
            foreach (var rule in rules.Values) rule.Items.Clear();
            StopPasswordRefresh();
            ResetPasswordList(PasswordListLoadingHint);
            passwordViewReady = false;
            passwordReloadAfterWrite = false;
            passwordProtectionMode = "";
            passwordViewUnlocked = false;
        }

        private void CloseForConfigurationRestart()
        {
            ExitCommand = null;
            allowClose = true;
            Close();
        }

        private void RestoreAfterConfigurationImport()
        {
            configurationImportPending = false;
            body.IsEnabled = true;
        }

        private void ConfigureAutoSave()
        {
            saveTimer.Tick += (sender, args) => SaveChanges();
            foreach (var pair in fields)
            {
                string key = pair.Key;
                adapters.Add(key, SettingsFieldAdapter.Bind(pair.Value, ScheduleSave,
                    number => ValidateNumber(key, number),
                    pathFields.Contains(key) ? new Func<string, string>(NormalizePathText) : null));
            }
            foreach (var rule in rules.Values)
                rule.Items.CollectionChanged += (sender, args) => ScheduleSave();

            Closing += (sender, args) =>
            {
                if (!settingsReady || allowClose)
                    return;
                args.Cancel = true;
                closeAfterSave = true;
                Dispatcher.BeginInvoke(new Action(SaveChanges));
            };
        }

        private void ScheduleSave()
        {
            if (!settingsReady)
                return;
            saveTimer.Stop();
            saveTimer.Start();
        }

        private void ValidateNumber(string key, SettingsNumberBox input)
        {
            if (!settingsReady || input.GetStoredValue() == savedFields[key] || input.HasValidValue)
                return;
            string value;
            if (pendingSave == null || !pendingSave.Fields.TryGetValue(key, out value))
                value = savedFields[key];
            input.SetStoredValue(value);
            SetStatus(string.Format("「{0}」请输入 {1} 到 {2} 之间的整数，已恢复有效值。",
                AutomationProperties.GetName(input), input.Minimum, input.Maximum));
        }

        private void SendAfterSaving(params string[] values)
        {
            if (!settingsReady)
                return;
            actionsAfterSave.Enqueue(values);
            SaveChanges();
        }

        private void SaveChanges()
        {
            saveTimer.Stop();
            if (!settingsReady || pendingSave != null)
                return;

            var changedFields = new Dictionary<string, string>();
            var changedRules = new Dictionary<string, string[]>();
            foreach (var pair in adapters)
            {
                var value = pair.Value.Read();
                if (value != null && value != savedFields[pair.Key])
                    changedFields.Add(pair.Key, value);
            }
            foreach (var pair in rules)
            {
                var ruleValues = pair.Value.Items.Select(entry => entry.Value);
                if (!ruleValues.SequenceEqual(savedRules[pair.Key]))
                    changedRules.Add(pair.Key, ruleValues.ToArray());
            }
            var watchFolders = CollectWatchFolders();
            if (!watchFolders.SequenceEqual(savedWatchFolders, StringComparer.OrdinalIgnoreCase))
                changedRules.Add(WatchFoldersKey, watchFolders);
            var passFiles = CollectPasswordFiles();
            if (!passFiles.SequenceEqual(savedPasswordFiles, StringComparer.OrdinalIgnoreCase))
                changedRules.Add(PasswordFilesKey, passFiles);

            if (changedFields.Count == 0 && changedRules.Count == 0)
            {
                while (actionsAfterSave.Count > 0)
                    Send(actionsAfterSave.Dequeue());
                if (closeAfterSave && !passwordWritePending && !configurationImportPending)
                {
                    allowClose = true;
                    Close();
                }
                return;
            }

            var request = new SettingsSaveRequest(numberedSaves ? Guid.NewGuid().ToString("N") : "apply",
                changedFields, changedRules);
            pendingSave = request;
            try { Send(request.Encode()); }
            catch (Exception ex)
            {
                if (pendingSave == request) SaveFailed(request.Id, ex.Message);
                else throw;
            }
        }

        private void CompleteSave(string id)
        {
            if (pendingSave == null || !pendingSave.Matches(id)) return;
            bool sourceChanged = pendingSave.Rules.ContainsKey(PasswordFilesKey);
            foreach (var field in pendingSave.Fields)
                savedFields[field.Key] = field.Value;
            foreach (var rule in pendingSave.Rules)
            {
                if (rule.Key == WatchFoldersKey)
                    savedWatchFolders = rule.Value.ToArray();
                else if (rule.Key == PasswordFilesKey)
                    savedPasswordFiles = rule.Value.ToArray();
                else
                    savedRules[rule.Key] = rule.Value.ToArray();
            }
            pendingSave = null;
            if (sourceChanged)
            {
                ResetPasswordList(PasswordListLoadingHint);
                if (IsPasswordLibraryOpen && !passwordWritePending) Send("password-list");
            }
            if (status.Text.StartsWith("保存设置失败", StringComparison.Ordinal) ||
                status.Text.StartsWith(Localization.T("保存设置失败"), StringComparison.Ordinal))
                SetStatus("");
            SaveChanges();
        }

        private void SaveFailed(string id, string error)
        {
            if (pendingSave == null || !pendingSave.Matches(id)) return;
            if (passwordWritePending && actionsAfterSave.Count > 0)
            {
                passwordWritePending = false;
                passwordReloadAfterWrite = false;
                UpdatePasswordProtectionControls();
            }
            pendingSave = null;
            actionsAfterSave.Clear();
            if (configurationImportPending)
                RestoreAfterConfigurationImport();
            SetStatus("保存设置失败。 " + error);
            if (!closeAfterSave)
                return;
            closeAfterSave = false;
            ExitCommand = "close";
            if (SettingsMessageDialog.Confirm(this, Localization.T("保存设置失败"),
                Localization.T("设置保存失败，是否关闭窗口？\n\n") + error, Localization.T("关闭窗口"), Localization.T("继续编辑")))
            {
                allowClose = true;
                Close();
            }
        }

    }
}
