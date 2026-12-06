using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetSwitch.Tray;

internal static class ServiceStartup
{
    private const string Name = "NetSwitch.Manual";
    private const uint QueryStatus = 4;
    private const uint StartAccess = 16;
    private const int Stopped = 1;

    internal static string? TryStart(bool allowElevation) =>
        Ensure(allowElevation, ReadStatus, StartDirectly, StartWithWindowsApproval);

    internal static string? Ensure(bool allowElevation, Func<int> state, Action start, Action elevate)
    {
        try
        {
            if (state() != Stopped) return null;
            try { start(); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1056) { }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                if (!allowElevation) return "The NetSwitch service is stopped. Open NetSwitch from Start to approve starting it.";
                elevate();
            }
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1060)
        { return "The NetSwitch service is not installed. Run the NetSwitch MSI to install it."; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { return "Starting the NetSwitch service was cancelled."; }
        catch (Win32Exception ex)
        { return $"Could not start the NetSwitch service: {ex.Message}"; }
        catch (InvalidOperationException ex)
        { return $"Could not start the NetSwitch service: {ex.Message}"; }
    }

    private static int ReadStatus() => WithService(QueryStatus, service =>
    {
        if (!QueryServiceStatus(service, out var status)) throw new Win32Exception();
        return checked((int)status.CurrentState);
    });

    private static void StartDirectly() => WithService(StartAccess, service =>
    {
        if (!StartService(service, 0, 0)) throw new Win32Exception();
        return 0;
    });

    private static void StartWithWindowsApproval()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            Arguments = $"start {Name}", Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException("Windows did not launch the service starter.");
        if (process.WaitForExit(15000) && process.ExitCode != 0 && ReadStatus() == Stopped)
            throw new Win32Exception(process.ExitCode);
    }

    private static T WithService<T>(uint access, Func<nint, T> action)
    {
        var manager = OpenSCManager(null, null, 1);
        if (manager == 0) throw new Win32Exception();
        try
        {
            var service = OpenService(manager, Name, access);
            if (service == 0) throw new Win32Exception();
            try { return action(service); }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machineName, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(nint service, out ServiceStatus status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartService(nint service, uint count, nint arguments);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint service);
}
