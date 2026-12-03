using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private SettingsWindow? settingsWindow;
    private string shortcutNotice = "";
    private AdapterFilter filter;
    private AdapterInfo[] visibleAdapters = [];
    private readonly Dictionary<Guid, GuardRow> guardRows = new();
    private Guid? draftPrimary;
    private Guid? draftAlternate;
    private bool updatingChoices;
    private bool guardPending;
    private bool pairPending;
    private System.Drawing.Point anchor;

    internal event Action? ToggleRequested;
    internal event Action<Guid, Guid>? PairRequested;
    internal event Action<Guid, GuardMode>? GuardRequested;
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
        Deactivated += (_, _) =>
        {
            if (!WiredChoice.IsDropDownOpen && !PhoneChoice.IsDropDownOpen && !FilterChoice.IsDropDownOpen) HidePanel();
        };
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
            SetShortcutNotice("Shortcut unavailable. Choose another key combination.");
        ShowShortcut();
    }

    private nint Hook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && (int)wParam == activeHotkey && activeHotkey != 0)
        {
            handled = true;
            if (capturing) { capturing = false; ShowShortcut(); SetShortcutNotice(""); }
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

    private void BeginShortcutCapture()
    {
        capturing = true;
        settingsWindow?.SetShortcut("Press shortcut…");
        SetShortcutNotice("Hold a modifier and press a key. Esc cancels.");
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        var pressed = e.Key == Key.System ? e.SystemKey : e.Key;
        if (pressed == Key.Escape)
        {
            if (capturing) { capturing = false; ShowShortcut(); SetShortcutNotice(""); }
            else if (sender is SettingsWindow current) current.Close();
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
        SetShortcutNotice(success ? "" : "That shortcut is in use. Choose another combination.");
    }

    private void ShowShortcut()
    {
        settingsWindow?.SetShortcut(activeHotkey == 0 ? "Set shortcut" : FormatShortcut());
    }

    private void SetShortcutNotice(string message)
    {
        shortcutNotice = message;
        settingsWindow?.SetShortcutNotice(message);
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
        SetConfigurationView(false, animate: false);
        Show();
        UpdateLayout();
        Position();
        Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
        Activate();
        (SwitchButton.IsEnabled ? SwitchButton : SetupButton).Focus();
    }

    private void Position()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        var scale = Native.GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1;
        GuardScroll.MaxHeight = Math.Clamp(area.Height / scale - 390, 95, 270);
        var width = (int)Math.Ceiling(ActualWidth * scale);
        var height = (int)Math.Ceiling(ActualHeight * scale);
        int margin = (int)Math.Ceiling(8 * scale);
        int left = Math.Clamp(anchor.X - width / 2, area.Left + margin, Math.Max(area.Left + margin, area.Right - width - margin));
        int top = Math.Clamp(anchor.Y - height - margin, area.Top + margin, Math.Max(area.Top + margin, area.Bottom - height - margin));
        Native.SetWindowPos(hwnd, 0, left, top, 0, 0, 0x0015);
    }

    private void HidePanel()
    {
        if (capturing) { capturing = false; ShowShortcut(); SetShortcutNotice(""); }
        Hide();
    }

    internal void UpdateNetwork(Snapshot? next)
    {
        var previous = state;
        state = next;
        Cards.ItemsSource = TrayState.Cards(next);
        SwitchButton.IsEnabled = TrayState.CanToggle(next);
        if (previous is null || previous.Ethernet != next?.Ethernet || previous.Phone != next?.Phone)
        {
            draftPrimary = next?.Ethernet;
            draftAlternate = next?.Phone;
        }
        RefreshAdapters();
    }

    private void RefreshAdapters()
    {
        var list = TrayState.Filter(state, filter);
        var pairable = list.Where(a => a.CanPair).ToArray();
        if (!SameChoices(pairable, WiredChoice.ItemsSource as AdapterInfo[]))
        {
            updatingChoices = true;
            WiredChoice.ItemsSource = pairable;
            PhoneChoice.ItemsSource = pairable;
            WiredChoice.SelectedValue = draftPrimary;
            PhoneChoice.SelectedValue = draftAlternate;
            updatingChoices = false;
        }
        visibleAdapters = list;
        RefreshPairButtons();
        RefreshGuardRows();
    }

    private static bool SameChoices(AdapterInfo[] next, AdapterInfo[]? current) =>
        current is not null && next.Length == current.Length && next.Zip(current).All(p => p.First.Id == p.Second.Id && p.First.Name == p.Second.Name);

    private void RefreshPairButtons()
    {
        SavePair.IsEnabled = !pairPending && WiredChoice.SelectedValue is Guid primary
            && PhoneChoice.SelectedValue is Guid alternate && TrayState.CanPair(state, primary, alternate);
        FilterNotice.Text = (draftPrimary is Guid a && a != Guid.Empty && WiredChoice.SelectedValue is null)
            || (draftAlternate is Guid b && b != Guid.Empty && PhoneChoice.SelectedValue is null)
            ? "A selected adapter is hidden. Use All adapters."
            : "Adapter 1 must be connected and not fully blocked.";
    }

    private void RefreshGuardRows()
    {
        // Don't rebuild an unchanged list during status polling: keep keyboard focus and the user's scroll position.
        var ids = visibleAdapters.Select(a => a.Id).ToArray();
        if (!GuardRows.Children.Cast<GuardRow>().Select(row => row.AdapterId).SequenceEqual(ids))
        {
            GuardRows.Children.Clear();
            foreach (var id in guardRows.Keys.Except(ids).ToArray()) guardRows.Remove(id);
            foreach (var adapter in visibleAdapters)
            {
                if (!guardRows.TryGetValue(adapter.Id, out var item))
                {
                    item = new GuardRow(adapter, TrayState.Selected(state) == adapter.Id);
                    item.ChangeRequested += GuardChange;
                    guardRows.Add(adapter.Id, item);
                }
                GuardRows.Children.Add(item);
            }
        }
        var active = TrayState.Selected(state);
        foreach (var adapter in visibleAdapters)
            guardRows[adapter.Id].Update(adapter, active == adapter.Id);
        EmptyGuardList.Visibility = visibleAdapters.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FilterChoice is null || WiredChoice is null || GuardRows is null || FilterChoice.SelectedIndex < 0) return;
        filter = (AdapterFilter)FilterChoice.SelectedIndex;
        RefreshAdapters();
    }

    private void AdapterChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingChoices || WiredChoice is null || PhoneChoice is null || SavePair is null) return;
        if (ReferenceEquals(sender, WiredChoice)) draftPrimary = WiredChoice.SelectedValue as Guid?;
        if (ReferenceEquals(sender, PhoneChoice)) draftAlternate = PhoneChoice.SelectedValue as Guid?;
        RefreshPairButtons();
    }

    private void GuardChange(Guid adapter, GuardMode mode)
    {
        if (guardPending || GuardRequested is null) return;
        guardPending = true;
        ShowNotice("Applying Data Guard…");
        GuardRequested.Invoke(adapter, mode);
    }

    internal void CompleteGuardChange() => guardPending = false;

    private void SwitchClick(object sender, RoutedEventArgs e) => ToggleRequested?.Invoke();

    private void SetupClick(object sender, RoutedEventArgs e)
    {
        if (PairPanel.Visibility == Visibility.Visible) OpenAdvancedSettings();
        else OpenSettings();
    }

    private void BackClick(object sender, RoutedEventArgs e)
    {
        SetConfigurationView(false);
        SetupButton.Focus();
    }

    internal void OpenSettings()
    {
        draftPrimary = state?.Ethernet;
        draftAlternate = state?.Phone;
        updatingChoices = true;
        WiredChoice.SelectedValue = draftPrimary;
        PhoneChoice.SelectedValue = draftAlternate;
        updatingChoices = false;
        SetConfigurationView(true);
        RefreshPairButtons();
        SetupButton.Focus();
    }

    private void SetConfigurationView(bool configure, bool animate = true)
    {
        PairPanel.Visibility = configure ? Visibility.Visible : Visibility.Collapsed;
        QuickPanel.Visibility = configure ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Visibility = configure ? Visibility.Visible : Visibility.Collapsed;
        PanelTitle.Text = configure ? "Configure adapters" : "Quick switch";
        string tooltip = configure ? "Open NetSwitch settings" : "Configure adapters";
        SetupButton.ToolTip = tooltip;
        AutomationProperties.SetName(SetupButton, tooltip);
        bool movement = animate && SystemParameters.ClientAreaAnimation;
        StyleGear(configure, movement);
        if (movement)
        {
            (configure ? PairPanel : QuickPanel).BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
            if (configure)
                BackButton.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(165)) { FillBehavior = FillBehavior.Stop });
        }
    }

    private void StyleGear(bool configure, bool animate)
    {
        var brush = (SolidColorBrush)Resources[configure ? "Alert" : "Ink"];
        var from = GearBrush.Color;
        GearBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        GearBrush.Color = brush.Color;
        var fromAngle = GearRotation.Angle;
        double toAngle = configure ? 90 : 0;
        GearRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        GearRotation.Angle = toAngle;
        if (!animate) return;
        var duration = TimeSpan.FromMilliseconds(195);
        GearBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(from, brush.Color, duration)
            { FillBehavior = FillBehavior.Stop });
        GearRotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(fromAngle, toAngle, duration)
            { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void OpenAdvancedSettings()
    {
        if (settingsWindow is null)
        {
            var window = new SettingsWindow(Resources);
            settingsWindow = window;
            window.ThemeRequested += ToggleTheme;
            window.ShortcutRequested += BeginShortcutCapture;
            window.ExitRequested += Exit;
            window.PreviewKeyDown += KeyPressed;
            window.Closed += (_, _) =>
            {
                if (capturing) { capturing = false; SetShortcutNotice(""); }
                settingsWindow = null;
            };
            window.UpdateTheme(dark);
            window.SetShortcutNotice(shortcutNotice);
            ShowShortcut();
            window.Show();
        }
        settingsWindow?.Activate();
        HidePanel();
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (WiredChoice.SelectedValue is not Guid primary || PhoneChoice.SelectedValue is not Guid alternate ||
            !TrayState.CanPair(state, primary, alternate) || PairRequested is null) return;
        pairPending = true;
        RefreshPairButtons();
        PairRequested.Invoke(primary, alternate);
    }

    internal void CompletePairChange()
    {
        pairPending = false;
        RefreshPairButtons();
    }

    internal void PairCompleted()
    {
        SetConfigurationView(false);
        ShowNotice("Adapters paired.");
        (SwitchButton.IsEnabled ? SwitchButton : SetupButton).Focus();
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

    private void ToggleTheme()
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
        SetBrush("Alert", dark ? "#FF9D9F" : "#A73741");
        StyleGear(PairPanel.Visibility == Visibility.Visible, false);
        settingsWindow?.UpdateTheme(dark);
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
            _ => "Checking…"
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

    private void Exit()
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
