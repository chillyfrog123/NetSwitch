using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using NetSwitch.Shared;

namespace NetSwitch.Service;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args is ["--cleanup"])
        {
            try
            {
                using var exclusive = StateDirectory.OpenExclusive();
                using var policy = new NetworkPolicy();
                policy.Restore();
                SelectionStore.Clear();
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        if (args.Length != 0) return 2;
        using var host = new ManualService();
        ServiceBase.Run(host);
        return 0;
    }
}

internal sealed class ManualService : ServiceBase
{
    private readonly CancellationTokenSource stopping = new();
    private readonly System.Threading.Channels.Channel<bool> changes =
        System.Threading.Channels.Channel.CreateBounded<bool>(1);
    private FileStream? exclusive;
    private Task? work;

    internal ManualService() { ServiceName = "NetSwitch.Manual"; }

    protected override void OnStart(string[] args)
    {
        exclusive = StateDirectory.OpenExclusive();
        var controller = new SwitchController();
        var pipe = PipeHost.Create();
        NetworkChange.NetworkAddressChanged += OnAddressChange;
        work = Task.Run(async () =>
        {
            using (pipe)
            using (controller)
            {
                controller.Reconcile();
                var listening = PipeHost.Run(pipe, controller, stopping.Token);
                var maintenance = Maintain(controller, stopping.Token);
                await Task.WhenAny(listening, maintenance);
                stopping.Cancel();
                await Task.WhenAll(listening, maintenance);
            }
        });
        _ = work.ContinueWith(fault => Environment.FailFast("The NetSwitch service worker failed.", fault.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void OnAddressChange(object? sender, EventArgs args) => changes.Writer.TryWrite(true);

    private async Task Maintain(SwitchController controller, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var interval = CancellationTokenSource.CreateLinkedTokenSource(stop);
            interval.CancelAfter(TimeSpan.FromSeconds(30));
            try { await changes.Reader.ReadAsync(interval.Token); }
            catch (OperationCanceledException) when (interval.IsCancellationRequested) { }
            if (stop.IsCancellationRequested) break;
            await Task.Delay(1000, stop);
            while (changes.Reader.TryRead(out _)) { }
            controller.Reconcile();
        }
    }

    protected override void OnStop()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChange;
        stopping.Cancel();
        RequestAdditionalTime(60000);
        try { work?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        exclusive?.Dispose();
    }
}

internal static class PipeHost
{
    internal static NamedPipeServerStream Create()
    {
        const string registryKey = @"HKEY_LOCAL_MACHINE\Software\NetSwitch\Manual";
        var owner = Registry.GetValue(registryKey, "OwnerSid", null) as string;
        return NamedPipeServerStreamAcl.Create(Protocol.Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, Permissions(owner));
    }

    internal static PipeSecurity Permissions(string? owner)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(system);
        void Rule(SecurityIdentifier sid, PipeAccessRights rights, AccessControlType type) =>
            security.AddAccessRule(new PipeAccessRule(sid, rights, type));
        Rule(new(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny);
        Rule(system, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(new(WellKnownSidType.BuiltinAdministratorsSid, null), Protocol.ClientRights, AccessControlType.Allow);
        if (!string.IsNullOrWhiteSpace(owner))
            Rule(new(owner), Protocol.ClientRights, AccessControlType.Allow);
        return security;
    }

    internal static async Task Run(NamedPipeServerStream pipe, SwitchController controller, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(stop);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            try
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await Protocol.ReadAsync<Request>(pipe, Protocol.MaximumRequestBytes, deadline.Token);
                deadline.CancelAfter(Timeout.Infinite);
                var result = controller.Execute(request);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await Protocol.WriteAsync(pipe, result, deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or System.Text.Json.JsonException) { }
            finally { pipe.Disconnect(); }
        }
    }
}
