using System.Collections;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NetSwitch.Service;

internal static class AdapterAdministration
{
    private const string NetworkClass = "{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string AdapterNamespace = @"winmgmts:\\.\root\StandardCimv2";

    internal static ulong? LookupLuid(Guid adapter)
    {
        var row = FindAdapter(adapter);
        if (row is null) return null;
        try
        {
            ulong luid = Convert.ToUInt64(AdapterStatus.Property(row, "NetLuid"));
            return luid == 0 ? null : luid;
        }
        finally { Marshal.ReleaseComObject(row); }
    }

    internal static bool? IsEnabled(Guid adapter) => UseAdapter(adapter);

    internal static void SetEnabled(Guid adapter, bool enabled, Action? beforeChange = null, bool allowMissing = false)
    {
        bool? original = UseAdapter(adapter, enabled, beforeChange);
        if (original == enabled || (allowMissing && original is null)) return;
        if (original is null) throw new IOException("Windows could not find the requested adapter.");

        // Drivers can briefly disappear or continue to report the old state while restarting.
        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (IsEnabled(adapter) == enabled) return;
            Thread.Sleep(250);
        }
        throw new IOException("Windows did not confirm the requested adapter state.");
    }

    private static bool? UseAdapter(Guid adapter, bool? desired = null, Action? beforeChange = null)
    {
        object? row = FindAdapter(adapter);
        if (row is not null)
        {
            try
            {
                int status = Convert.ToInt32(AdapterStatus.Property(row, "InterfaceAdminStatus"));
                if (status is 1 or 2) return Change(row, status == 1, desired, beforeChange);
            }
            finally { Marshal.ReleaseComObject(row); }
        }

        // Some drivers withdraw the MSFT_NetAdapter instance on disable. The PnP device
        // still exists. Match its installed driver's NetCfgInstanceId to the journaled GUID.
        row = Find(@"winmgmts:\\.\root\CIMV2",
            $"SELECT * FROM Win32_PnPEntity WHERE ClassGuid='{NetworkClass}' AND Present=TRUE",
            device => HasInterfaceGuid((string?)AdapterStatus.Property(device, "DeviceID"), adapter));
        if (row is null) return null;
        try
        {
            bool enabled = AdapterStatus.Property(row, "ConfigManagerErrorCode") switch
            {
                null => throw new IOException("Windows did not report the adapter's device state."),
                var code => Convert.ToUInt32(code) switch
                {
                    0 => true,
                    22 => false, // CM_PROB_DISABLED
                    var problem => throw new IOException($"Windows reported device problem {problem} for the adapter.")
                }
            };
            return Change(row, enabled, desired, beforeChange);
        }
        finally { Marshal.ReleaseComObject(row); }
    }

    private static bool Change(object row, bool enabled, bool? desired, Action? beforeChange)
    {
        if (desired is bool target && target != enabled)
        {
            beforeChange?.Invoke();
            object output = ((dynamic)row).ExecMethod_(target ? "Enable" : "Disable");
            try
            {
                var value = AdapterStatus.Property(output, "ReturnValue")
                    ?? throw new IOException("Windows did not report an adapter operation result.");
                uint code = Convert.ToUInt32(value);
                if (code != 0) throw new IOException($"Windows could not change the adapter state (error {code}).");
            }
            finally { Marshal.ReleaseComObject(output); }
        }
        return enabled;
    }

    private static bool HasInterfaceGuid(string? deviceId, Guid adapter)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;
        using var device = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + deviceId);
        if (device?.GetValue("Driver") is not string driver ||
            !driver.StartsWith(NetworkClass + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        using var settings = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driver);
        return Guid.TryParse(settings?.GetValue("NetCfgInstanceId") as string, out var guid) && guid == adapter;
    }

    private static object? FindAdapter(Guid id) => Find(AdapterNamespace,
        $"SELECT * FROM MSFT_NetAdapter WHERE InterfaceGuid='{id:B}' OR InterfaceGuid='{id:D}'",
        row => Guid.TryParse((string?)AdapterStatus.Property(row, "InterfaceGuid"), out var found) && found == id);

    private static object? Find(string moniker, string query, Func<object, bool> matches)
    {
        object services = Marshal.BindToMoniker(moniker);
        object? selected = null;
        try
        {
            object records = ((dynamic)services).ExecQuery(query);
            try
            {
                foreach (object row in (IEnumerable)records)
                {
                    try
                    {
                        if (!matches(row)) continue;
                        if (selected is not null) throw new IOException("Windows returned duplicate network adapters.");
                        selected = row;
                    }
                    finally { if (!ReferenceEquals(selected, row)) Marshal.ReleaseComObject(row); }
                }
            }
            finally { Marshal.ReleaseComObject(records); }
            return selected;
        }
        catch
        {
            if (selected is not null) Marshal.ReleaseComObject(selected);
            throw;
        }
        finally { Marshal.ReleaseComObject(services); }
    }
}
