namespace NetSwitch.Shared;

public enum GuardMode { Off, InternetOnly, AllTraffic }

public sealed record AdapterInfo(Guid Id, string Name, bool Connected, bool UsingV4, bool UsingV6, bool HasInternet)
{
    public bool CanPair { get; init; } = true;
    public bool IsPhysical { get; init; }
    public GuardMode Guard { get; init; }
}

public sealed record Snapshot(Guid Ethernet, Guid Phone, bool UsePhone, AdapterInfo[] Adapters, string? Error);
public sealed record Request(string Action, Guid Ethernet, Guid Phone)
{
    public Guid Adapter { get; init; }
    public GuardMode Guard { get; init; }
}

