using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using NetSwitch.Shared;
using Forms = System.Windows.Forms;

namespace NetSwitch.Tray;

public partial class Popout : Window, IDisposable
{
    private const string Settings = @"HKEY_CURRENT_USER\Software\NetSwitch\ManualTray";
    private readonly ReleaseChecker releases;
    private HwndSource? source;
    private int activeHotkey;
    private ModifierKeys modifiers;
    private Key key;
    private bool capturing;
    private bool dark;
    private bool customTheme;
    private Snapshot? state;
    private System.Drawing.Point anchor;

    internal event Action? ToggleRequested;
    internal event Action<Guid, Guid>? PairRequested;
    internal event Action? ExitRequested;

    internal Popout(ReleaseChecker checker)
    {
        InitializeComponent();
        releases = checker;
        var installed = Assembly.GetExecutingAssembly().GetName().Version;
        VersionLabel.Text = $"v{installed?.ToString(3)}";
        customTheme = Registry.GetValue(Settings, "Dark", null) is int;
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += ThemeChanged;
        Deactivated += (_, _) => { if (!WiredChoice.IsDropDownOpen && !PhoneChoice.IsDropDownOpen) HidePanel(); };
        SizeChanged += (_, _) => { if (IsVisible) Position(); };
        PreviewKeyDown += KeyPressed;
        Closing += (_, e) => { if (IsVisible) { e.Cancel = true; HidePanel(); } };
        UpdateNetwork(null);
    }

    internal void InitializeHotkey()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        source = HwndSource.FromHwnd(hwnd);
        source.AddHook(Hook);
        var mods = (ModifierKeys)(int)(Registry.GetValue(Settings, "Modifiers", 3) ?? 3);
        var saved = (Key)(int)(Registry.GetValue(Settings, "Key", (int)Key.N) ?? (int)Key.N);
        if (!ValidBinding(mods, saved) || !Register(mods, saved))
            ShowNotice("Shortcut unavailable. Choose another key combination.");
        ShowShortcut();
    }

    private nint Hook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && (int)wParam == activeHotkey && activeHotkey != 0)
        {
            handled = true;
            if (capturing) { capturing = false; ShowShortcut(); ShowNotice(""); }
            else ToggleRequested?.Invoke();
        }
        return 0;
    }

    private bool Register(ModifierKeys nextMods, Key nextKey)
    {
        if (source is null) return false;
        if (activeHotkey != 0 && nextMods == modifiers && nextKey == key) return true;
        int nextId = activeHotkey == 1 ? 2 : 1;
        if (!Native.RegisterHotKey(source.Handle, nextId, (uint)nextMods | 0x4000u, (uint)KeyInterop.VirtualKeyFromKey(nextKey))) return false;
        if (activeHotkey != 0) Native.UnregisterHotKey(source.Handle, activeHotkey);
        activeHotkey = nextId;
        modifiers = nextMods;
        key = nextKey;
        return true;
    }

    private static bool ValidBinding(ModifierKeys mods, Key bind)
    {
        return mods != ModifierKeys.None && ((int)mods & ~15) == 0 && Enum.IsDefined(bind)
            && KeyInterop.VirtualKeyFromKey(bind) > 0
            && bind is not (Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
                or Key.LWin or Key.RWin or Key.Escape or Key.Tab or Key.System);
    }

    private void ShortcutClick(object sender, RoutedEventArgs e)
    {
        capturing = true;
        ShortcutButton.Content = "Press shortcut";
        ShowNotice("Hold a modifier and press a key. Esc cancels.");
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        var pressed = e.Key == Key.System ? e.SystemKey : e.Key;
        if (pressed == Key.Escape)
        {
            if (capturing) { capturing = false; ShowShortcut(); ShowNotice(""); }
            else HidePanel();
            e.Handled = true;
            return;
        }
        if (!capturing) return;
        e.Handled = true;
        if (e.IsRepeat || !ValidBinding(Keyboard.Modifiers, pressed)) return;
        var success = Register(Keyboard.Modifiers, pressed);
        if (success)
        {
            Registry.SetValue(Settings, "Modifiers", (int)modifiers);
            Registry.SetValue(Settings, "Key", (int)key);
        }
        capturing = false;
        ShowShortcut();
        ShowNotice(success ? "" : "That shortcut is in use. Choose another combination.");
    }

    private void ShowShortcut()
    {
        ShortcutButton.Content = activeHotkey == 0 ? "Set shortcut" : FormatShortcut();
    }

    private string FormatShortcut()
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(new KeyConverter().ConvertToString(key) ?? key.ToString());
        return string.Join(" + ", parts);
    }

    internal void OpenAtCursor()
    {
        anchor = Forms.Cursor.Position;
        Show();
        UpdateLayout();
        Position();
        Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
        Activate();
        ShortcutButton.Focus();
    }

    private void Position()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        var scale = Native.GetDpiForWindow(hwnd) / 96.0;
        var width = (int)Math.Ceiling(ActualWidth * scale);
        var height = (int)Math.Ceiling(ActualHeight * scale);
        int margin = (int)Math.Ceiling(8 * scale);
        int left = Math.Clamp(anchor.X - width / 2, area.Left + margin, Math.Max(area.Left + margin, area.Right - width - margin));
        int top = Math.Clamp(anchor.Y - height - margin, area.Top + margin, Math.Max(area.Top + margin, area.Bottom - height - margin));
        Native.SetWindowPos(hwnd, 0, left, top, 0, 0, 0x0015);
    }

    private void HidePanel()
    {
        if (capturing) { capturing = false; ShowShortcut(); ShowNotice(""); }
        Hide();
    }

    internal void UpdateNetwork(Snapshot? next)
    {
        state = next;
        Cards.ItemsSource = TrayState.Cards(next);
        var list = (next?.Adapters ?? []).Where(a => a.CanPair).OrderBy(a => a.Name).ToArray();
        SavePair.IsEnabled = list.Length >= 2;
        var current = WiredChoice.ItemsSource as AdapterInfo[];
        if (current != null && current.Length == list.Length && current.Zip(list).All(p => p.First.Id == p.Second.Id && p.First.Name == p.Second.Name)) return;
        var wired = WiredChoice.SelectedValue as Guid? ?? next?.Ethernet;
        var usb = PhoneChoice.SelectedValue as Guid? ?? next?.Phone;
        WiredChoice.ItemsSource = list;
        PhoneChoice.ItemsSource = list;
        WiredChoice.SelectedValue = wired;
        PhoneChoice.SelectedValue = usb;
    }

    private void SetupClick(object sender, RoutedEventArgs e)
    {
        if (PairPanel.IsVisible) PairPanel.Visibility = Visibility.Collapsed;
        else OpenSettings();
    }

    internal void OpenSettings()
    {
        PairPanel.Visibility = Visibility.Visible;
        WiredChoice.SelectedValue = state?.Ethernet;
        PhoneChoice.SelectedValue = state?.Phone;
        WiredChoice.Focus();
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (WiredChoice.SelectedValue is not Guid wired || PhoneChoice.SelectedValue is not Guid usb || wired == usb)
        {
            ShowNotice("Choose two different adapters. Connect the phone and enable USB tethering to pair it.");
            return;
        }
        PairRequested?.Invoke(wired, usb);
    }

    internal void PairCompleted()
    {
        PairPanel.Visibility = Visibility.Collapsed;
        ShowNotice("Adapters paired.");
        ShortcutButton.Focus();
    }

    internal void ShowNotice(string message)
    {
        Notice.Text = message;
        Notice.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ClearNotice(string message)
    {
        if (Notice.Text == message) ShowNotice("");
    }

    private void ThemeChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!customTheme) Dispatcher.BeginInvoke(ApplyTheme);
    }

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        Registry.SetValue(Settings, "Dark", dark ? 0 : 1);
        customTheme = true;
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        bool selectedDark = customTheme ? Equals(Registry.GetValue(Settings, "Dark", 0), 1)
            : Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1), 0);
        ApplyPalette(selectedDark);
    }

    private void ApplyPalette(bool selectedDark)
    {
        dark = selectedDark;
        SetBrush("Panel", dark ? "#18211D" : "#FCFDFC");
        SetBrush("Ink", dark ? "#F0F5EF" : "#17221B");
        SetBrush("Subtle", dark ? "#B2C2B8" : "#52645A");
        SetBrush("Rule", dark ? "#495A50" : "#CBD5CD");
        SetBrush("Accent", dark ? "#6CD697" : "#197546");
        SetBrush("Hover", dark ? "#33493C" : "#E6F0E8");
        ThemeButton.Content = dark ? "\uE706" : "\uE708";
        string label = dark ? "Use light theme" : "Use dark theme";
        ThemeButton.ToolTip = label;
        AutomationProperties.SetName(ThemeButton, label);
    }

    private void SetBrush(string name, string hex) =>
        Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);

    internal void UpdateRelease()
    {
        var status = releases.Status;
        ReleaseButton.Content = status.Kind switch
        {
            ReleaseKind.Current => "Up to date",
            ReleaseKind.Available => $"Get v{status.Version}",
            ReleaseKind.Failed => "Check failed",
            _ => "Checking"
        };
        ReleaseButton.IsEnabled = status.Kind == ReleaseKind.Available && status.ReleasePage != null;
        ReleaseButton.ToolTip = status.Kind == ReleaseKind.Failed ? "Could not check GitHub for updates." : ReleaseButton.Content;
    }

    private void ReleaseClick(object sender, RoutedEventArgs e)
    {
        if (releases.Status is { Kind: ReleaseKind.Available, ReleasePage: { } page })
        {
            try { Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception ex) { ShowNotice(ex.Message); }
        }
    }

    private void ExitClick(object sender, RoutedEventArgs e)
    {
        Hide();
        ExitRequested?.Invoke();
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= ThemeChanged;
        if (source != null)
        {
            if (activeHotkey != 0) Native.UnregisterHotKey(source.Handle, activeHotkey);
            source.RemoveHook(Hook);
        }
    }
}
