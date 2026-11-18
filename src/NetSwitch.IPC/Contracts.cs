using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetSwitch.Core;

namespace NetSwitch.IPC;

public sealed record ServiceRequest(string Command, NetworkProfile? Profile = null, Guid? Id = null,
    bool? Enabled = null, string? Text = null);
public sealed record ServiceResponse(bool Success, string? Error = null, ServiceStatus? Status = null);
public sealed record ServiceStatus(bool Simulation, IReadOnlyList<AdapterInfo> Adapters,
    IReadOnlyList<NetworkProfile> Profiles, IReadOnlyList<Guid> EnrolledAdapterIds,
    Guid? LastSelectedProfileId, IReadOnlyList<HealthSample> Health, IReadOnlyList<RouteSelection> Routes,
    IReadOnlyList<HistoryPoint> History, string? Warning = null);
public sealed record ClientIdentity(string Sid, bool IsAdministrator, bool IsController, bool IsLocal = true);

public static class PipeNames
{
    public const string Default = "NetSwitch.Control.v1";
    public static string ForCurrentUser() => "NetSwitch.Simulation." + WindowsIdentity.GetCurrent().User!.Value;
    public static void Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 160 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_'))
            throw new ArgumentException("Pipe name must be a local alphanumeric name.", nameof(name));
    }
}

public static class ProtocolJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 32,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

public static class CommandAuthorization
{
    public static bool IsAllowed(string? command, ClientIdentity identity) => identity.IsLocal && command switch
    {
        "status" => true,
        "enroll-adapter" or "authorize-controller" => identity.IsAdministrator,
        "save-profile" or "delete-profile" or "select-profile" or "cycle-favorites" => identity.IsAdministrator || identity.IsController,
        _ => false
    };
}
