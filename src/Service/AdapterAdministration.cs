using System.Collections;
using System.Runtime.InteropServices;

namespace NetSwitch.Service;

// Disabling the adapter, rather than filtering IP, also blocks non-IP frames.
internal static class AdapterAdministration
{
    private sealed record AdapterState(bool Enabled, ulong Luid);

    internal static bool? IsEnabled(Guid adapter) => UseAdapter(adapter)?.Enabled;

    internal static ulong? LookupLuid(Guid adapter) => UseAdapter(adapter) is { Luid: > 0 } known ? known.Luid : null;

    internal static void SetEnabled(Guid adapter, bool enabled, Action? beforeChange = null, bool allowMissing = false)
    {
        if (UseAdapter(adapter, enabled, beforeChange) is null && allowMissing) return;
        if (IsEnabled(adapter) != enabled)
            throw new IOException("Windows did not confirm the requested adapter state.");
    }

    private static AdapterState? UseAdapter(Guid adapter, bool? desired = null, Action? beforeChange = null)
    {
        object services = Marshal.BindToMoniker(@"winmgmts:\\.\root\StandardCimv2");
        object? selected = null;
        try
        {
            // Privileged operations target neither an editable name nor a recycled interface index.
            dynamic records = ((dynamic)services).ExecQuery(
                $"SELECT * FROM MSFT_NetAdapter WHERE InterfaceGuid='{adapter:B}' OR InterfaceGuid='{adapter:D}'");
            try
            {
                foreach (object row in (IEnumerable)records)
                {
                    bool retain = false;
                    try
                    {
                        if (!Guid.TryParse((string?)((dynamic)row).InterfaceGuid, out Guid found) || found != adapter) continue;
                        if (selected is not null) throw new IOException("Windows returned duplicate network adapters.");
                        selected = row;
                        retain = true;
                    }
                    finally { if (!retain) Marshal.ReleaseComObject(row); }
                }
            }
            finally { Marshal.ReleaseComObject(records); }
            if (selected is null) return null;

            dynamic item = selected;
            bool enabled = (int)item.InterfaceAdminStatus switch
            {
                1 => true,
                2 => false,
                _ => throw new IOException("Windows returned an unexpected adapter state.")
            };
            var result = new AdapterState(enabled, Convert.ToUInt64((object?)item.NetLuid));
            if (desired is bool target && target != enabled)
            {
                beforeChange?.Invoke();
                object output = item.ExecMethod_(target ? "Enable" : "Disable");
                try
                {
                    uint code = Convert.ToUInt32((object)((dynamic)output).ReturnValue);
                    if (code != 0) throw new IOException($"Windows could not change the adapter state (error {code}).");
                }
                finally { Marshal.ReleaseComObject(output); }
            }
            return result;
        }
        finally
        {
            if (selected is not null) Marshal.ReleaseComObject(selected);
            Marshal.ReleaseComObject(services);
        }
    }
}
