using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NetSwitch.IPC;

public sealed class PipeClient
{
    private readonly string _name;
    private readonly bool _simulation;
    // CreateFile requires ReadAttributes even for explicitly requested pipe data access.
    // Keep individual rights so clients never receive CreateNewInstance.
    internal const PipeAccessRights ClientRights = PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes |
        PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;

    public PipeClient(string pipeName = PipeNames.Default, bool simulation = false)
    {
        PipeNames.Validate(pipeName);
        _name = pipeName;
        _simulation = simulation;
        if (simulation && pipeName == PipeNames.Default) throw new ArgumentException("Simulation requires a separate pipe name.");
    }

    public async Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var pipe = new NamedPipeClientStream(".", _name, ClientRights, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(2500, timeout.Token).ConfigureAwait(false);
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        var expectedOwner = _simulation ? WindowsIdentity.GetCurrent().User : new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (owner is null || expectedOwner is null || !owner.Equals(expectedOwner)) throw new SecurityException("The pipe server identity could not be verified.");
        await JsonFrame.WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
        return await JsonFrame.ReadAsync<ServiceResponse>(pipe, timeout.Token).ConfigureAwait(false);
    }
}

public sealed class PipeServer
{
    private readonly string _name;
    private readonly bool _simulation;
    private readonly Func<string, bool> _isController;
    private readonly string _ownerSid = WindowsIdentity.GetCurrent().User!.Value;
    public event Action<Exception>? ConnectionError;

    public PipeServer(string pipeName, bool simulation = false, Func<string, bool>? isController = null)
    {
        PipeNames.Validate(pipeName);
        if (simulation && pipeName == PipeNames.Default) throw new ArgumentException("Simulation requires a separate pipe name.");
        _name = pipeName;
        _simulation = simulation;
        _isController = isController ?? (_ => false);
    }

    public async Task RunAsync(Func<ServiceRequest, ClientIdentity, CancellationToken, Task<ServiceResponse>> dispatch,
        CancellationToken cancellationToken)
    {
        var active = new ConcurrentDictionary<int, Task>();
        using var capacity = new SemaphoreSlim(8);
        int sequence = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await capacity.WaitAsync(cancellationToken).ConfigureAwait(false);
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = CreatePipe();
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    var connected = pipe;
                    pipe = null;
                    int id = Interlocked.Increment(ref sequence);
                    active[id] = ServeAsync(connected, dispatch, cancellationToken);
                    _ = active[id].ContinueWith(_ => { active.TryRemove(id, out var ignored); capacity.Release(); },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                catch
                {
                    pipe?.Dispose();
                    capacity.Release();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(active.Values).ConfigureAwait(false); }
    }

    private NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var currentUser = WindowsIdentity.GetCurrent().User!;
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(_simulation ? currentUser : system);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(_simulation ? currentUser : system,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        if (!_simulation)
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeClient.ClientRights, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 4096, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe,
        Func<ServiceRequest, ClientIdentity, CancellationToken, Task<ServiceResponse>> dispatch,
        CancellationToken cancellationToken)
    {
        using (pipe)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var request = await JsonFrame.ReadAsync<ServiceRequest>(pipe, timeout.Token).ConfigureAwait(false);
                ClientIdentity? client = null;
                pipe.RunAsClient(() =>
                {
                    using var identity = WindowsIdentity.GetCurrent(true) ?? throw new SecurityException("Missing client token.");
                    string sid = identity.User?.Value ?? throw new SecurityException("Missing client SID.");
                    bool local = identity.IsAuthenticated && identity.Groups?.Any(g => g.Value == "S-1-5-2") != true;
                    bool admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                    bool ownSimulation = _simulation && sid == _ownerSid;
                    client = new ClientIdentity(sid, admin || ownSimulation, ownSimulation || _isController(sid), local);
                });
                var response = client is not null && CommandAuthorization.IsAllowed(request.Command, client)
                    ? await dispatch(request, client, timeout.Token).ConfigureAwait(false)
                    : new ServiceResponse(false, "access-denied");
                await JsonFrame.WriteAsync(pipe, response, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                ConnectionError?.Invoke(error);
            }
        }
    }
}
