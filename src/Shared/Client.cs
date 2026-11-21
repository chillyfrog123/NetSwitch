using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security;
using System.Security.Principal;
using System.Text.Json;

namespace NetSwitch.Shared;

public sealed record AdapterInfo(Guid Id, string Name, bool Connected, bool UsingV4, bool UsingV6, bool HasInternet)
{
    public bool CanPair { get; init; } = true;
}

public sealed record Snapshot(Guid Ethernet, Guid Phone, bool UsePhone, AdapterInfo[] Adapters, string? Error);
public sealed record Request(string Action, Guid Ethernet, Guid Phone);

public static class Protocol
{
    public const string Name = "NetSwitch.Manual.v1";
    public const PipeAccessRights ClientRights = PipeAccessRights.ReadData | PipeAccessRights.WriteData |
        PipeAccessRights.ReadAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        var size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, payload.Length);
        await stream.WriteAsync(size, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int maximum, CancellationToken token)
    {
        var size = new byte[4];
        await stream.ReadExactlyAsync(size, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length <= 0 || length > maximum) throw new InvalidDataException("Invalid service message length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Empty service message.");
    }
}

public static class Client
{
    public static async Task<Snapshot> SendAsync(string action, Guid ethernet = default, Guid phone = default)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var pipe = new NamedPipeClientStream(".", Protocol.Name, Protocol.ClientRights, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(2500, deadline.Token).ConfigureAwait(false);
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner?.IsWellKnown(WellKnownSidType.LocalSystemSid) != true)
            throw new SecurityException("The NetSwitch service identity could not be verified.");
        await Protocol.WriteAsync(pipe, new Request(action, ethernet, phone), deadline.Token).ConfigureAwait(false);
        return await Protocol.ReadAsync<Snapshot>(pipe, 512 * 1024, deadline.Token).ConfigureAwait(false);
    }
}
