using System;
using System.Windows.Controls;

namespace ArcFlow.Settings
{
    internal sealed class SettingsFieldAdapter
    {
        private readonly Action<string> load;
        private readonly Func<string> read;

        private SettingsFieldAdapter(Action<string> load, Func<string> read)
        {
            this.load = load;
            this.read = read;
        }

        internal string Load(string stored)
        {
            load(stored ?? "");
            return Read() ?? stored ?? "";
        }

        // null means an unfinished number. Do not turn it into a deletion.
        internal string Read() { return read(); }

        internal static SettingsFieldAdapter Bind(Control control, Action changed,
            Action<SettingsNumberBox> validate, Func<string, string> normalize)
        {
            var number = control as SettingsNumberBox;
            if (number != null)
            {
                number.TextChanged += (sender, args) => changed();
                number.LostKeyboardFocus += (sender, args) => validate(number);
                return new SettingsFieldAdapter(number.SetStoredValue,
                    () => number.HasValidValue ? number.GetStoredValue() : null);
            }
            var check = control as CheckBox;
            if (check != null)
            {
                check.Checked += (sender, args) => changed();
                check.Unchecked += (sender, args) => changed();
                return new SettingsFieldAdapter(value => check.IsChecked = value == "1",
                    () => check.IsChecked == true ? "1" : "0");
            }
            var combo = control as ComboBox;
            if (combo != null)
            {
                combo.SelectionChanged += (sender, args) => changed();
                return new SettingsFieldAdapter(value => combo.SelectedItem = combo.Items.Contains(value)
                    ? value : combo.Items.Count == 0 ? null : combo.Items[0], () => combo.SelectedItem as string ?? "");
            }
            var input = (TextBox)control;
            input.TextChanged += (sender, args) => changed();
            return new SettingsFieldAdapter(value => input.Text = normalize == null ? value : normalize(value), () =>
            {
                var value = normalize == null ? input.Text : normalize(input.Text);
                if (input.Text != value) input.Text = value;
                return value;
            });
        }
    }
}
