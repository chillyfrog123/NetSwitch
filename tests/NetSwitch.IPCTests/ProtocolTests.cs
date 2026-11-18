using System.Buffers.Binary;
using System.Text.Json;
using System.Security;
using System.Security.Principal;
using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using NetSwitch.IPC;
using Xunit;

namespace NetSwitch.IPCTests;

public sealed class ProtocolTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(JsonFrame.MaximumBytes + 1)]
    public async Task Invalid_lengths_are_rejected_before_payload_allocation(int length)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        await Assert.ThrowsAsync<InvalidDataException>(() => JsonFrame.ReadAsync<ServiceRequest>(new MemoryStream(header)));
    }

    [Fact]
    public async Task Truncated_and_malformed_frames_are_rejected()
    {
        await Assert.ThrowsAsync<EndOfStreamException>(() => JsonFrame.ReadAsync<ServiceRequest>(new MemoryStream([5, 0, 0, 0, 123])));
        await Assert.ThrowsAsync<JsonException>(() => JsonFrame.ReadAsync<ServiceRequest>(new MemoryStream([1, 0, 0, 0, 123])));
        await Assert.ThrowsAsync<InvalidDataException>(() => JsonFrame.ReadAsync<ServiceRequest>(new MemoryStream([4, 0, 0, 0, 110, 117, 108, 108])));
    }

    [Fact]
    public async Task Roundtrip_retains_unicode_and_identifiers()
    {
        var request = new ServiceRequest("status", Id: Guid.NewGuid(), Text: "Zażółć gęślą");
        using var stream = new MemoryStream();
        await JsonFrame.WriteAsync(stream, request);
        stream.Position = 0;
        Assert.Equal(request, await JsonFrame.ReadAsync<ServiceRequest>(stream));
    }

    [Fact]
    public async Task Oversize_writes_do_not_emit_a_partial_frame()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => JsonFrame.WriteAsync(stream, new ServiceRequest("status", Text: new string('x', JsonFrame.MaximumBytes))));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public void Authorization_keeps_inspection_controller_and_elevated_admin_separate()
    {
        var viewer = new ClientIdentity("viewer", false, false);
        var controller = viewer with { IsController = true };
        var admin = viewer with { IsAdministrator = true };
        Assert.True(CommandAuthorization.IsAllowed("status", viewer));
        Assert.False(CommandAuthorization.IsAllowed("select-profile", viewer));
        Assert.True(CommandAuthorization.IsAllowed("select-profile", controller));
        Assert.False(CommandAuthorization.IsAllowed("enroll-adapter", controller));
        Assert.True(CommandAuthorization.IsAllowed("enroll-adapter", admin));
        Assert.False(CommandAuthorization.IsAllowed("status", admin with { IsLocal = false }));
        Assert.False(CommandAuthorization.IsAllowed("unknown", admin));
    }

    [Fact]
    public void Remote_pipe_names_and_default_simulation_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new PipeClient(@"\\remote\pipe\x"));
        Assert.Throws<ArgumentException>(() => new PipeServer(PipeNames.Default, simulation: true));
    }

    [Fact]
    public async Task Local_simulation_authenticates_peer_and_cancels_cleanly()
    {
        string name = "NetSwitch.Test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new PipeServer(name, simulation: true);
        Task running = server.RunAsync((request, identity, _) =>
            Task.FromResult(new ServiceResponse(identity.IsLocal && request.Command == "status", identity.Sid)), stop.Token);
        var client = new PipeClient(name, simulation: true);
        ServiceResponse response = await client.SendAsync(new ServiceRequest("status"), stop.Token);
        Assert.True(response.Success);
        Assert.StartsWith("S-1-", response.Error);
        ServiceResponse denied = await client.SendAsync(new ServiceRequest("save-profile"), stop.Token);
        Assert.False(denied.Success); // Dispatch rejects the non-status command even when simulation authorizes it.
        stop.Cancel();
        await running;
    }

    [Fact]
    public async Task Live_client_rejects_a_user_owned_service_impersonator_before_sending_request()
    {
        if (WindowsIdentity.GetCurrent().IsSystem) return;
        string name = "NetSwitch.Forged." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new PipeServer(name, simulation: true);
        int requests = 0;
        Task running = server.RunAsync((_, _, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new ServiceResponse(true));
        }, stop.Token);
        var liveClient = new PipeClient(name);
        await Assert.ThrowsAsync<SecurityException>(() => liveClient.SendAsync(new("status"), stop.Token));
        stop.Cancel();
        await running;
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task Ordinary_client_connects_using_only_the_production_authenticated_users_grant()
    {
        // Unlike simulation's owner FullControl rule, this ACL exercises the installed service's
        // client grant. The owner receives only implicit READ_CONTROL/WRITE_DAC, not ReadAttributes.
        // A user-owned test pipe allows this regression to run without a LocalSystem helper.
        var field = typeof(PipeClient).GetField("ClientRights", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        var rights = (PipeAccessRights)field.GetRawConstantValue()!;
        Assert.Equal((PipeAccessRights)0, rights & PipeAccessRights.CreateNewInstance);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(WindowsIdentity.GetCurrent().User!);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            rights, AccessControlType.Allow));
        string name = "NetSwitch.ClientGrant." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
        Task serving = EchoStatusAsync(server, stop.Token);
        try
        {
            var response = await new PipeClient(name, simulation: true).SendAsync(new("status"), stop.Token);
            Assert.True(response.Success);
            await serving;
        }
        finally
        {
            stop.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }

        static async Task EchoStatusAsync(NamedPipeServerStream pipe, CancellationToken token)
        {
            await pipe.WaitForConnectionAsync(token);
            var request = await JsonFrame.ReadAsync<ServiceRequest>(pipe, token);
            Assert.Equal("status", request.Command);
            await JsonFrame.WriteAsync(pipe, new ServiceResponse(true), token);
        }
    }
}
