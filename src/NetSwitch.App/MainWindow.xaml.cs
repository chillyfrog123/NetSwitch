using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NetSwitch.Core;
using NetSwitch.IPC;
using NetSwitch.App.Updates;
using Forms = System.Windows.Forms;

namespace NetSwitch.App;

public partial class MainWindow : Window
{
    private readonly PipeClient _client;
    private readonly Localization _l;
    private readonly bool _simulation;
    private readonly string _pipe;
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _requests = new(1);
    private readonly CancellationTokenSource _stop = new();
    private ServiceStatus? _status;
    private bool _quit;
    private bool _updating;
    private bool _hiddenTip;
    private bool _syncFields;
    private bool _fieldsDirty;
    private readonly TrafficTracker _traffic = new();
    private readonly GitHubReleaseSource _releaseSource = new();
    private readonly UpdateCoordinator _updates;
    private readonly DispatcherTimer _updateTimer;
    private bool _updateSettingsReady;
    private bool _checkingUpdate;
    private StableRelease? _availableUpdate;
    private string? _updateStatusKey;

    public MainWindow(PipeClient client, Localization localization, bool simulation, string pipe)
    {
        _client = client;
        _l = localization;
        _simulation = simulation;
        _pipe = pipe;
        _updates = new(_releaseSource, _l.Settings, _l.Save, AppVersion.Current);
        InitializeComponent();
        AutomaticUpdates.IsChecked = _l.Settings.AutomaticUpdateChecks;
        _updateSettingsReady = true;
        RefreshUpdateLabels();
        LanguagePicker.ItemsSource = _l.Languages;
        LanguagePicker.SelectedValue = _l.Settings.Language;
        ModeText.Text = _l["Connecting"];
        ConnectionText.Text = _l["Connection"] + ": " + _pipe;
        ControllerSid.Text = WindowsIdentity.GetCurrent().User?.Value;
        _tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "NetSwitch", Visible = true };
        _tray.MouseClick += async (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) await SendCommandAsync(new("cycle-favorites"));
        };
        _tray.DoubleClick += (_, _) => OpenWindow();
        BuildTray();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync(manual: false);
        Loaded += async (_, _) =>
        {
            await RefreshAsync();
            _timer.Start();
            _updateTimer.Start();
            await CheckForUpdatesAsync(manual: false);
        };
    }

    private async Task RefreshAsync()
    {
        if (!_requests.Wait(0)) return;
        try { await ReceiveAsync(new("status"), false); }
        finally { _requests.Release(); }
    }

    private async Task SendCommandAsync(ServiceRequest request)
    {
        if (!_requests.Wait(0)) { ErrorText.Text = _l["Busy"]; return; }
        try { await ReceiveAsync(request, true); }
        finally { _requests.Release(); }
    }

    private async Task ReceiveAsync(ServiceRequest request, bool userAction)
    {
        try
        {
            ServiceResponse response = await _client.SendAsync(request, _stop.Token);
            if (!response.Success)
            {
                string key = "Error." + response.Error;
                ErrorText.Text = _l[key] == key ? _l["OperationFailed"] + ": " + response.Error : _l[key];
                if (userAction) NotifyError(ErrorText.Text);
                return;
            }
            ErrorText.Text = "";
            if (response.Status is not null) ShowStatus(response.Status);
            else
            {
                var status = await _client.SendAsync(new("status"), _stop.Token);
                if (status.Success && status.Status is not null) ShowStatus(status.Status);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            ModeText.Text = _l["Disconnected"];
            ErrorText.Text = _l["ConnectionFailed"] + " " + error.Message;
            if (userAction) NotifyError(ErrorText.Text);
        }
    }

    private void ShowStatus(ServiceStatus status, bool sampleTraffic = true)
    {
        _status = status;
        if (sampleTraffic) _traffic.Observe(status.Adapters, Stopwatch.GetTimestamp());
        _updating = true;
        try
        {
            ModeText.Text = _l[status.Simulation ? "Simulation" : "Live"];
            WarningText.Text = status.Warning ?? "";
            Guid? selected = (ProfileList.SelectedItem as NetworkProfile)?.Id;
            var profiles = status.Profiles.OrderByDescending(x => x.IsFavorite).ThenBy(x => x.Name).ToArray();
            ProfileList.ItemsSource = profiles;
            ProfileList.SelectedItem = profiles.FirstOrDefault(x => x.Id == selected);
            if (ProfileList.SelectedItem is null && profiles.Length > 0)
            {
                ProfileList.SelectedItem = profiles.FirstOrDefault(x => x.Id == status.LastSelectedProfileId) ?? profiles[0];
                if (string.IsNullOrWhiteSpace(ProfileEditor.Text)) SetEditor((NetworkProfile)ProfileList.SelectedItem);
            }
            var active = profiles.FirstOrDefault(x => x.Id == status.LastSelectedProfileId);
            ActiveProfileText.Text = _l["Active"] + ": " + (active?.Name ?? _l["None"]);
            AdapterGrid.ItemsSource = status.Adapters.Select(a => new
            {
                a.Name, Link = _l[a.IsUp ? "Up" : "Down"], Addresses = string.Join(", ", a.Addresses),
                Enrolled = _l[status.EnrolledAdapterIds.Contains(a.Id) ? "Yes" : "No"]
            });
            string AdapterName(Guid id) => status.Adapters.FirstOrDefault(a => a.Id == id)?.Name ?? id.ToString();
            HealthGrid.ItemsSource = status.Health.OrderBy(x => AdapterName(x.AdapterId)).ThenBy(x => x.Family).Select(h => new
            {
                Adapter = AdapterName(h.AdapterId), Family = h.Family.ToString(), Reachability = _l[h.Reachable ? "Healthy" : "Failed"],
                Dns = _l[h.DnsHealthy ? "Healthy" : "Failed"], Latency = h.LatencyMs is double latency ? latency.ToString("0.0") + " ms" : "—",
                Detail = h.Error ?? ""
            });
            RouteText.Text = status.Routes.Count == 0 ? _l["NoRoutes"] : string.Join("\n", status.Routes.Select(r => $"{r.Family}: {AdapterName(r.AdapterId)} · {r.Reason}"));
            var enrollment = (EnrollmentAdapter.SelectedItem as AdapterInfo)?.Id;
            EnrollmentAdapter.ItemsSource = status.Adapters;
            EnrollmentAdapter.SelectedItem = status.Adapters.FirstOrDefault(a => a.Id == enrollment) ?? status.Adapters.FirstOrDefault();
            Guid? trafficAdapter = (TrafficAdapter.SelectedItem as AdapterInfo)?.Id;
            TrafficAdapter.ItemsSource = status.Adapters;
            TrafficAdapter.SelectedItem = status.Adapters.FirstOrDefault(a => a.Id == trafficAdapter) ?? status.Adapters.FirstOrDefault();
            _syncFields = true;
            var preferred = PreferredAdapterField.SelectedValue;
            PreferredAdapterField.ItemsSource = status.Adapters;
            PreferredAdapterField.SelectedValue = preferred;
            _syncFields = false;
            UpdateTraffic();
            HistoryGrid.ItemsSource = status.History.OrderByDescending(x => x.Timestamp).Take(120).Select(h => new
            {
                Time = h.Timestamp.ToLocalTime().ToString("HH:mm:ss"), Adapter = AdapterName(h.AdapterId), Received = FormatBytes(h.ReceivedBytes),
                Sent = FormatBytes(h.SentBytes), Latency = h.LatencyMs?.ToString("0.0") + (h.LatencyMs is null ? "—" : " ms"),
                IPv4 = _l[h.IPv4Healthy ? "Healthy" : "Failed"], IPv6 = _l[h.IPv6Healthy ? "Healthy" : "Failed"]
            });
            BuildTray();
        }
        finally { _updating = false; }
    }

    private static string FormatBytes(double value) => value >= 1024d * 1024 * 1024 ? $"{value / (1024d * 1024 * 1024):0.00} GB" : value >= 1024 * 1024 ? $"{value / (1024d * 1024):0.0} MB" : value >= 1024 ? $"{value / 1024d:0.0} KB" : $"{value:0} B";
    private void SetEditor(NetworkProfile profile)
    {
        ProfileEditor.Text = JsonSerializer.Serialize(profile, ProtocolJson.Options);
        SyncNativeFields(profile);
    }
    private void SyncNativeFields(NetworkProfile profile)
    {
        _syncFields = true;
        try
        {
            ProfileNameField.Text = profile.Name;
            FavoriteField.IsChecked = profile.IsFavorite;
            PreferredAdapterField.ItemsSource = _status?.Adapters ?? [];
            PreferredAdapterField.SelectedValue = profile.PreferredAdapterId;
            _fieldsDirty = false;
        }
        finally { _syncFields = false; }
    }
    private void NativeFieldsChanged(object sender, RoutedEventArgs e) { if (!_syncFields) _fieldsDirty = true; }
    private void EditorLostFocus(object sender, RoutedEventArgs e)
    {
        try { SyncNativeFields(ParseEditor()); }
        catch (JsonException) { }
    }
    private async void ApplyFieldsClick(object sender, RoutedEventArgs e) => await WithProfileAsync(p => { SetEditor(p); return Task.CompletedTask; });
    private void TrafficAdapterChanged(object sender, SelectionChangedEventArgs e) { if (!_updating) UpdateTraffic(); }
    private void UpdateTraffic()
    {
        if (_status is null || TrafficAdapter.SelectedItem is not AdapterInfo adapter) return;
        var reading = _traffic.Read(adapter.Id);
        ReceiveRateText.Text = reading.ReceivedBytesPerSecond is double rx ? FormatBytes(rx) + "/s" : "—";
        SendRateText.Text = reading.SentBytesPerSecond is double tx ? FormatBytes(tx) + "/s" : "—";
        TotalUsageText.Text = _l["Received"] + ": " + FormatBytes(Math.Max(0, adapter.ReceivedBytes)) + "\n" + _l["Sent"] + ": " + FormatBytes(Math.Max(0, adapter.SentBytes));
        TrafficChart.ShowPoints(reading.Points);
        TrafficWindowText.Text = reading.Points.Count == 0 ? _l["WaitingRate"] : string.Format(_l["GraphWindow"], reading.Points.Count);
        string Uptime(IpFamily family)
        {
            var (healthy, total) = TrafficTracker.ObservedUptime(_status.History, adapter.Id, family);
            return total == 0 ? _l["NoSamples"] : $"{100d * healthy / total:0.0}% · " + string.Format(_l["SampleFraction"], healthy, total);
        }
        UptimeText.Text = "IPv4: " + Uptime(IpFamily.IPv4) + "\nIPv6: " + Uptime(IpFamily.IPv6);
    }
    private void ProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && ProfileList.SelectedItem is NetworkProfile profile) SetEditor(profile);
    }
    private NetworkProfile ParseEditor() => JsonSerializer.Deserialize<NetworkProfile>(ProfileEditor.Text, ProtocolJson.Options) ?? throw new JsonException(_l["InvalidProfile"]);
    private NetworkProfile ReadEditor()
    {
        var profile = ParseEditor();
        if (!_fieldsDirty) return profile;
        var updated = profile with { Name = ProfileNameField.Text, IsFavorite = FavoriteField.IsChecked == true,
            PreferredAdapterId = PreferredAdapterField.SelectedValue is Guid preferred ? preferred : profile.PreferredAdapterId };
        SetEditor(updated);
        return updated;
    }
    private async Task WithProfileAsync(Func<NetworkProfile, Task> action)
    {
        try { await action(ReadEditor()); }
        catch (Exception error) when (error is JsonException or ArgumentException or IOException) { ErrorText.Text = _l["InvalidProfile"] + " " + error.Message; }
    }
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void CycleClick(object sender, RoutedEventArgs e) => await SendCommandAsync(new("cycle-favorites"));
    private async void SelectClick(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is NetworkProfile profile) await SendCommandAsync(new("select-profile", Id: profile.Id));
    }
    private async void SaveClick(object sender, RoutedEventArgs e) => await WithProfileAsync(p => SendCommandAsync(new("save-profile", Profile: p)));
    private async void FavoriteClick(object sender, RoutedEventArgs e) => await WithProfileAsync(p => { SetEditor(p with { IsFavorite = !p.IsFavorite }); return Task.CompletedTask; });
    private async void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is NetworkProfile profile && MessageBox.Show(this, _l["DeleteConfirm"] + "\n" + profile.Name, "NetSwitch", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await SendCommandAsync(new("delete-profile", Id: profile.Id));
    }
    private void NewClick(object sender, RoutedEventArgs e)
    {
        if (_status is null || _status.Adapters.Count == 0) { ErrorText.Text = _l["NoAdapters"]; return; }
        var unchanged = new IpConfiguration(AddressMode.Unchanged, [], []);
        SetEditor(new(Guid.NewGuid(), _l["NewProfile"], true, _status.Adapters[0].Id,
            _status.Adapters.Select(a => new AdapterConfiguration(a.Id, unchanged, unchanged, InternetCandidate: false)).ToArray(), RequireInternet: false));
    }
    private void ImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = _l["JsonFilter"] };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (new FileInfo(dialog.FileName).Length > JsonFrame.MaximumBytes) throw new InvalidDataException(_l["InvalidProfile"]);
            var profile = JsonSerializer.Deserialize<NetworkProfile>(File.ReadAllText(dialog.FileName), ProtocolJson.Options) ?? throw new JsonException();
            SetEditor(profile);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { ErrorText.Text = _l["InvalidProfile"] + " " + error.Message; }
    }
    private async void ExportClick(object sender, RoutedEventArgs e) => await WithProfileAsync(profile =>
    {
        var dialog = new SaveFileDialog { Filter = _l["JsonFilter"], FileName = "profile.json" };
        if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(profile, ProtocolJson.Options));
        return Task.CompletedTask;
    });
    private bool CanAdminister()
    {
        bool elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        if (_simulation || elevated) return true;
        ErrorText.Text = _l["ElevationRequired"];
        return false;
    }
    private async Task EnrollmentAsync(bool enabled)
    {
        if (CanAdminister() && EnrollmentAdapter.SelectedItem is AdapterInfo adapter)
        {
            if (MessageBox.Show(this, _l[enabled ? "EnrollConfirm" : "UnenrollConfirm"] + "\n" + adapter.Name,
                "NetSwitch", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                await SendCommandAsync(new("enroll-adapter", Id: adapter.Id, Enabled: enabled));
        }
    }
    private async void EnrollClick(object sender, RoutedEventArgs e) => await EnrollmentAsync(true);
    private async void UnenrollClick(object sender, RoutedEventArgs e) => await EnrollmentAsync(false);
    private void MySidClick(object sender, RoutedEventArgs e) => ControllerSid.Text = WindowsIdentity.GetCurrent().User?.Value;
    private async Task AuthorizeAsync(bool enabled)
    {
        if (!CanAdminister()) return;
        try { _ = new SecurityIdentifier(ControllerSid.Text); }
        catch (ArgumentException) { ErrorText.Text = _l["InvalidSid"]; return; }
        if (MessageBox.Show(this, _l[enabled ? "AuthorizeConfirm" : "RevokeConfirm"] + "\n" + ControllerSid.Text,
            "NetSwitch", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            await SendCommandAsync(new("authorize-controller", Enabled: enabled, Text: ControllerSid.Text));
    }
    private async void AuthorizeClick(object sender, RoutedEventArgs e) => await AuthorizeAsync(true);
    private async void RevokeClick(object sender, RoutedEventArgs e) => await AuthorizeAsync(false);
    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguagePicker.SelectedValue is not string language) return;
        _l.Apply(language);
        try { _l.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ErrorText.Text = _l["SettingsFailed"] + " " + error.Message; }
        if (_tray is not null) BuildTray();
        if (_status is not null) ShowStatus(_status, sampleTraffic: false);
        ConnectionText.Text = _l["Connection"] + ": " + _pipe;
        RefreshUpdateLabels();
    }
    private void RefreshUpdateLabels()
    {
        CurrentVersionText.Text = string.Format(_l["CurrentVersion"], AppVersion.Current);
        if (_updateStatusKey is not null)
            UpdateStatusText.Text = _updateStatusKey == "Update.Available" && _availableUpdate is not null
                ? string.Format(_l[_updateStatusKey], _availableUpdate.Version) : _l[_updateStatusKey];
    }
    private async void AutomaticUpdatesChanged(object sender, RoutedEventArgs e)
    {
        if (!_updateSettingsReady) return;
        bool enabled = AutomaticUpdates.IsChecked == true;
        try
        {
            _updates.SetAutomaticChecks(enabled);
            _updateStatusKey = enabled ? "Update.Enabled" : "Update.Disabled";
            RefreshUpdateLabels();
            if (enabled) await CheckForUpdatesAsync(manual: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UpdateStatusText.Text = _l["Update.SettingsFailed"] + " " + error.Message;
        }
    }
    private async void CheckUpdatesClick(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdate || _stop.IsCancellationRequested) return;
        _checkingUpdate = true;
        CheckUpdatesButton.IsEnabled = false;
        if (manual) { _updateStatusKey = "Update.Checking"; RefreshUpdateLabels(); }
        try
        {
            var result = await _updates.CheckAsync(manual, _stop.Token);
            if (_stop.IsCancellationRequested) return;
            if (result.Release is not null)
            {
                _availableUpdate = result.Release;
                OpenUpdateButton.Visibility = Visibility.Visible;
            }
            if (manual || result.Status == UpdateStatus.Available)
            {
                _updateStatusKey = "Update." + result.Status;
                RefreshUpdateLabels();
            }
            if (result.ShouldPrompt && _availableUpdate is not null && (manual || _l.Settings.AutomaticUpdateChecks))
            {
                // The prompt asks only to open a verified GitHub web page. Nothing is downloaded here.
                var answer = MessageBox.Show(this, string.Format(_l["UpdatePrompt"], _availableUpdate.Version, AppVersion.Current),
                    _l["UpdatePromptTitle"], MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (answer == MessageBoxResult.Yes) OpenReleasePage(_availableUpdate.Page);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (manual) UpdateStatusText.Text = _l["Update.SettingsFailed"] + " " + error.Message;
        }
        finally
        {
            _checkingUpdate = false;
            CheckUpdatesButton.IsEnabled = true;
        }
    }
    private void OpenUpdateClick(object sender, RoutedEventArgs e) => OpenReleasePage(_availableUpdate?.Page ?? GitHubReleaseSource.LatestPage);
    private void OpenReleasesClick(object sender, RoutedEventArgs e) => OpenReleasePage(GitHubReleaseSource.LatestPage);
    private void OpenReleasePage(Uri page)
    {
        if (!GitHubReleaseSource.IsTrustedReleasePage(page)) { UpdateStatusText.Text = _l["Update.InvalidResponse"]; return; }
        try { Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            UpdateStatusText.Text = _l["Update.BrowserFailed"] + " " + error.Message;
        }
    }
    private void BuildTray()
    {
        var previous = _tray.ContextMenuStrip;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_l["Open"], null, (_, _) => OpenWindow());
        menu.Items.Add(_l["CycleFavorites"], null, async (_, _) => await SendCommandAsync(new("cycle-favorites")));
        menu.Items.Add(new Forms.ToolStripSeparator());
        if (_status is not null)
            foreach (var profile in _status.Profiles.OrderBy(p => p.Name))
            {
                var item = new Forms.ToolStripMenuItem((profile.IsFavorite ? "★ " : "") + profile.Name) { Checked = profile.Id == _status.LastSelectedProfileId };
                item.Click += async (_, _) => await SendCommandAsync(new("select-profile", Id: profile.Id));
                menu.Items.Add(item);
            }
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_l["Quit"], null, (_, _) => Quit());
        _tray.ContextMenuStrip = menu;
        previous?.Dispose();
    }
    private void NotifyError(string message)
    {
        _tray.BalloonTipTitle = "NetSwitch";
        _tray.BalloonTipText = message.Length > 240 ? message[..240] : message;
        _tray.BalloonTipIcon = Forms.ToolTipIcon.Warning;
        _tray.ShowBalloonTip(4000);
    }
    private void OpenWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_quit) return;
        e.Cancel = true;
        Hide();
        if (!_hiddenTip) { _hiddenTip = true; _tray.ShowBalloonTip(3000, "NetSwitch", _l["TrayHidden"], Forms.ToolTipIcon.Info); }
    }
    private void QuitClick(object sender, RoutedEventArgs e) => Quit();
    private void Quit()
    {
        _quit = true;
        _timer.Stop();
        _updateTimer.Stop();
        _stop.Cancel();
        _releaseSource.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        Application.Current.Shutdown();
    }
}
