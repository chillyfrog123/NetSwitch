using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using NetSwitch.Shared;

namespace NetSwitch.Tray;

public partial class GuardRow : UserControl
{
    internal Guid AdapterId { get; }
    private GuardMode confirmed;
    private bool recoveryPending;
    internal event Action<Guid, GuardMode>? ChangeRequested;

    internal GuardRow(AdapterInfo adapter, bool selected)
    {
        InitializeComponent();
        AdapterId = adapter.Id;
        OffChoice.GroupName = InternetChoice.GroupName = AllChoice.GroupName = "guard-" + AdapterId;
        Update(adapter, selected);
    }

    internal void Update(AdapterInfo adapter, bool selected)
    {
        AdapterName.Text = adapter.Name;
        AutomationProperties.SetName(this, $"Data Guard for {adapter.Name}");
        recoveryPending = adapter.GuardRecoveryPending;
        InternetChoice.IsEnabled = AllChoice.IsEnabled = adapter.CanPair && !recoveryPending;
        Detail.Text = recoveryPending ? "Restoring adapter · choose Off to retry" : adapter.Guard switch
        {
            GuardMode.AllTraffic => "All traffic blocked",
            GuardMode.InternetOnly when selected => "Internet block paused while selected",
            GuardMode.InternetOnly => "Internet blocked · LAN allowed",
            _ => adapter.Connected ? "Connected · no block" : "Disconnected · no block"
        };
        bool changed = confirmed != adapter.Guard;
        confirmed = adapter.Guard;
        UpdateStops(changed);
    }

    private void UpdateStops(bool animate)
    {
        OffChoice.IsChecked = confirmed == GuardMode.Off;
        InternetChoice.IsChecked = confirmed == GuardMode.InternetOnly;
        AllChoice.IsChecked = confirmed == GuardMode.AllTraffic;
        Thumb.SetResourceReference(Border.BorderBrushProperty, confirmed switch
        {
            GuardMode.AllTraffic => "Alert",
            GuardMode.InternetOnly => "Accent",
            _ => "Rule"
        });
        double x = Track.ActualWidth * ((int)confirmed / 3.0);
        double start = ThumbOffset.X;
        ThumbOffset.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
        ThumbOffset.X = x;
        if (animate && SystemParameters.ClientAreaAnimation)
            ThumbOffset.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
                new DoubleAnimation(start, x, TimeSpan.FromMilliseconds(165)) { FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void TrackSizeChanged(object sender, SizeChangedEventArgs e) => UpdateStops(false);
    private void OffClick(object sender, RoutedEventArgs e) => Request(GuardMode.Off);
    private void InternetClick(object sender, RoutedEventArgs e) => Request(GuardMode.InternetOnly);
    private void AllClick(object sender, RoutedEventArgs e) => Request(GuardMode.AllTraffic);

    private void Request(GuardMode desired)
    {
        // The highlight shows the service-confirmed mode, not a queued or failed action.
        UpdateStops(false);
        if (desired != confirmed || (desired == GuardMode.Off && recoveryPending)) ChangeRequested?.Invoke(AdapterId, desired);
    }
}
