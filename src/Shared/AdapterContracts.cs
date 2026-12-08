namespace NetSwitch.Shared;

public enum GuardMode { Off, InternetOnly, AllTraffic }

public sealed record AdapterInfo(Guid Id, string Name, bool Connected, bool UsingV4, bool UsingV6, bool HasInternet)
{
    public bool CanPair { get; init; } = true;
    public bool IsPhysical { get; init; }
    public GuardMode Guard { get; init; }
    public bool GuardRecoveryPending { get; init; }
}

// The original fields keep the local pipe readable during a tray/service upgrade.
public sealed record Snapshot(Guid Ethernet, Guid Phone, bool UsePhone, AdapterInfo[] Adapters, string? Error)
{
    public Guid[] SelectedAdapters { get; init; } =
        Ethernet != Guid.Empty && Phone != Guid.Empty ? [Ethernet, Phone] : [];
    public Guid ActiveAdapter { get; init; } = UsePhone ? Phone : Ethernet;
}
public sealed record Request(string Action, Guid Ethernet, Guid Phone)
{
    public Guid[]? SelectedAdapters { get; init; }
    public Guid Adapter { get; init; }
    public GuardMode Guard { get; init; }
}
