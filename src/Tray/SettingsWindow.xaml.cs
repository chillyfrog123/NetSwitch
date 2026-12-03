using System.Windows;
using System.Windows.Automation;
using System.Windows.Media.Animation;

namespace NetSwitch.Tray;

public partial class SettingsWindow : Window
{
    internal event Action? ThemeRequested;
    internal event Action? ShortcutRequested;
    internal event Action? ExitRequested;

    internal SettingsWindow(ResourceDictionary palette)
    {
        Resources.MergedDictionaries.Add(palette);
        InitializeComponent();
        Categories.SelectedIndex = 0;
        Loaded += (_, _) =>
        {
            Categories.Focus();
            if (SystemParameters.ClientAreaAnimation)
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
                    { FillBehavior = FillBehavior.Stop });
        };
    }

    private void CategoryChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (AppearancePanel is null || ShortcutPanel is null || GeneralPanel is null) return;
        var panels = new[] { AppearancePanel, ShortcutPanel, GeneralPanel };
        for (int i = 0; i < panels.Length; i++)
        {
            panels[i].Visibility = i == Categories.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
            if (i == Categories.SelectedIndex && SystemParameters.ClientAreaAnimation)
                panels[i].BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(125)));
        }
    }

    internal void UpdateTheme(bool dark)
    {
        string label = dark ? "Use light theme" : "Use dark theme";
        ThemeButton.Content = label;
        AutomationProperties.SetName(ThemeButton, label);
    }

    internal void SetShortcut(string label) => ShortcutButton.Content = label;
    internal void SetShortcutNotice(string message) => ShortcutNotice.Text = message;
    private void ShortcutClick(object sender, RoutedEventArgs e) => ShortcutRequested?.Invoke();
    private void ThemeClick(object sender, RoutedEventArgs e) => ThemeRequested?.Invoke();
    private void ExitClick(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
