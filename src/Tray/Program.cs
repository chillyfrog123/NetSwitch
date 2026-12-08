using System.Windows;
using System.Windows.Threading;
using NetSwitch.Shared;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace NetSwitch.Tray;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var instance = new Mutex(true, @"Local\NetSwitch.Manual.Tray", out bool first);
        bool interactive = !args.Contains("--autostart", StringComparer.Ordinal);
        if (!first)
        {
            if (interactive) _ = ServiceStartup.TryStart(allowElevation: true);
            return;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var tray = new TrayHost(app);
        app.Startup += (_, _) => tray.Start(interactive);
        app.Run();
    }
}

internal sealed class TrayHost : IDisposable
{
    private readonly Application app;
    private readonly ReleaseChecker releases = new();
    private readonly Forms.NotifyIcon icon = new();
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly SemaphoreSlim gate = new(1);
    private readonly Popout window;
    private readonly Dictionary<string, Drawing.Icon> icons = new();
    private Snapshot? state;
    private bool firstStatus = true;
    private string? lastStatusError;
    private bool disposed;

    internal TrayHost(Application app)
    {
        this.app = app;
        window = new Popout(releases);
        window.ToggleRequested += async () => await QuickSwitch();
        window.ActivateRequested += async id => await Request("activate", adapter: id);
        window.SelectionRequested += async ids => await Request("select", selectedAdapters: ids);
        window.GuardRequested += async (a, mode) => await Request("guard", adapter: a, guard: mode);
        window.ExitRequested += app.Shutdown;
        icon.MouseClick += async (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) await QuickSwitch();
            else if (e.Button == Forms.MouseButtons.Right) window.OpenAtCursor();
        };
        poll.Tick += async (_, _) => await Request("status");
        releases.Changed += ReleaseChanged;
    }

    internal void Start(bool interactive)
    {
        window.InitializeHotkey();
        icon.Text = "NetSwitch · Reading network status";
        SetIcon("unknown");
        icon.Visible = true;
        releases.Start();
        window.UpdateRelease();
        _ = StartAndReadStatus(interactive);
    }

    private async Task StartAndReadStatus(bool interactive)
    {
        var issue = await Task.Run(() => ServiceStartup.TryStart(interactive));
        if (disposed) return;
        poll.Start();
        await Request("status");
        if (!disposed && issue is not null && lastStatusError is not null) Report(issue, interactive, true);
    }

    private void ReleaseChanged(object? sender, EventArgs e)
    {
        if (!disposed) app.Dispatcher.BeginInvoke(window.UpdateRelease);
    }

    private async Task QuickSwitch()
    {
        if (TrayState.CanToggle(state)) await Request("toggle");
        else
        {
            window.OpenAtCursor();
            window.OpenSettings();
        }
    }

    private async Task Request(string operation, Guid adapter = default, GuardMode guard = GuardMode.Off,
        Guid[]? selectedAdapters = null)
    {
        if (operation == "status")
        {
            if (!gate.Wait(0)) return;
        }
        else await gate.WaitAsync();
        try
        {
            if (disposed) return;
            var next = await Client.SendAsync(operation, adapter: adapter, guard: guard, selectedAdapters: selectedAdapters);
            if (disposed) return;
            state = next;
            var route = TrayState.RouteText(next);
            var selected = next.Adapters.FirstOrDefault(a => a.Id == next.ActiveAdapter);
            var offline = selected?.Connected == false || (selected is null && next.ActiveAdapter != Guid.Empty);
            SetIcon(offline ? "disconnected" : selected is null ? "unknown" : "connected");
            if (next.Error != null && next.Adapters.Length == 0)
            {
                SetIcon("unknown");
                SetTooltip("Windows adapter status unavailable");
            }
            else SetTooltip(route + (offline ? "\nSelected adapter disconnected" : ""));
            window.UpdateNetwork(next);
            if (next.Error is null && lastStatusError is not null)
            {
                window.ClearNotice(lastStatusError);
                lastStatusError = null;
            }
            if (!string.IsNullOrEmpty(next.Error))
                Report(next.Error, operation != "status", operation == "status" || next.Adapters.Length == 0);
            else if (operation != "status") window.ShowNotice("");
            if (operation == "status" && firstStatus && next.SelectedAdapters.Length == 0 && next.Error == null)
            {
                window.OpenAtCursor();
                window.OpenSettings();
            }
            if (operation == "status" && next.Error == null) firstStatus = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (disposed) return;
            state = null;
            window.UpdateNetwork(null);
            SetIcon("unknown");
            SetTooltip("NetSwitch service unavailable");
            Report("Could not reach the NetSwitch service. " + ex.Message, operation != "status", true);
        }
        finally
        {
            if (!disposed)
            {
                if (operation == "select") window.CompleteSelectionChange();
                if (operation == "guard") window.CompleteGuardChange();
            }
            gate.Release();
        }
    }

    private void Report(string message, bool notify, bool clearOnRecovery)
    {
        if (clearOnRecovery) lastStatusError = message;
        window.ShowNotice(message);
        if (notify && !window.IsVisible)
            icon.ShowBalloonTip(4000, "NetSwitch", message, Forms.ToolTipIcon.Warning);
    }

    private void SetTooltip(string message) => icon.Text = message.Length <= 127 ? message : message[..126] + "…";

    private void SetIcon(string mode)
    {
        if (!icons.TryGetValue(mode, out var cached))
        {
            using var bitmap = new Drawing.Bitmap(32, 32);
            using var g = Drawing.Graphics.FromImage(bitmap);
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var color = mode switch { "connected" => "#146F49", "disconnected" => "#995B13", _ => "#58645F" };
            using var brush = new Drawing.SolidBrush(Drawing.ColorTranslator.FromHtml(color));
            using var pen = new Drawing.Pen(Drawing.Color.White, 2.6f) { LineJoin = Drawing.Drawing2D.LineJoin.Round };
            g.FillEllipse(brush, 1, 1, 30, 30);
            if (mode == "disconnected")
            {
                g.DrawLine(pen, 10, 10, 22, 22);
                g.DrawLine(pen, 22, 10, 10, 22);
            }
            else
            {
                g.DrawLines(pen, new Drawing.Point[] {new(7, 12), new(23, 12), new(18, 7) });
                g.DrawLines(pen, new Drawing.Point[] {new(25, 20), new(9, 20), new(14, 25) });
            }
            var handle = bitmap.GetHicon();
            using (var wrapper = Drawing.Icon.FromHandle(handle))
                cached = (Drawing.Icon)wrapper.Clone();
            Native.DestroyIcon(handle);
            icons[mode] = cached;
        }
        icon.Icon = cached;
    }

    public void Dispose()
    {
        disposed = true;
        poll.Stop();
        releases.Changed -= ReleaseChanged;
        releases.Dispose();
        window.Dispose();
        icon.Dispose();
        foreach (var image in icons.Values) image.Dispose();
    }
}
