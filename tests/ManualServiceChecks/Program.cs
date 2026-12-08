using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using NetSwitch.Service;
using NetSwitch.Shared;

if (args is ["--adapter-read-only"])
{
    var adapters = AdapterStatus.Read(null);
    Console.WriteLine($"Read-only adapter scan: {adapters.Length} total, {adapters.Count(adapter => adapter.IsPhysical)} physical.");
    return;
}

if (args is ["--native-guard-ci"])
{
    NativeGuardChecks.Run();
    return;
}

NetworkPolicyChecks.Run();
if (args is ["--policy-only"])
{
    Console.WriteLine("Simulated native adapter policy and its write-ahead recovery journal passed.");
    return;
}

NetworkChecks.Run();

(int Family, int Index, long Cost)[] routes = [(2, 11, 20), (2, 11, 20), (2, 12, 30), (23, 12, 10)];
int Never(int _) => throw new Exception("Unexpected tiebreaker");
Require(AdapterStatus.Best(2, routes, Never) == 11 && AdapterStatus.Best(23, routes, Never) == 12, "split default route");
Require(AdapterStatus.Best(2, [], Never) == 0, "no default route");
routes = [..routes, (2, 12, 20)];
Require(AdapterStatus.Best(2, routes, _ => 12) == 12 && AdapterStatus.Best(2, routes, _ => 77) == 0, "equal-cost route lookup");

var ethernet = Guid.NewGuid();
var phone = Guid.NewGuid();
var moreAdapters = Enumerable.Range(1, 40)
    .Select(index => new AdapterInfo(Guid.NewGuid(), $"Adapter {index}", true, false, false, true)).ToArray();
using var controller = new SwitchController(null, new RecordingPolicy(),
    (_, _) => [new(ethernet, "Wired", true, true, false, true), new(phone, "Secondary", true, false, true, true), ..moreAdapters], _ => {});
Require(controller.Execute(new("pair", ethernet, phone)).Error is null, "pair before pipe round-trip");

var owner = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
var permissions = PipeHost.Permissions(owner.Value);
Require(permissions.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier sid &&
    sid.IsWellKnown(WellKnownSidType.LocalSystemSid), "pipe owned by LocalSystem");
var rules = permissions.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToArray();
Require(rules.Length == 4 && permissions.AreAccessRulesProtected, "protected pipe DACL");
Require(rules.Any(rule => rule.AccessControlType == AccessControlType.Deny &&
    ((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.NetworkSid)), "deny network access");
foreach (var clientSid in new[] { owner, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
    Require(rules.Any(rule => rule.IdentityReference.Equals(clientSid) && rule.AccessControlType == AccessControlType.Allow &&
        rule.PipeAccessRights == Protocol.ClientRights), "owner/admin client rights");
Require((Protocol.ClientRights & PipeAccessRights.CreateNewInstance) == 0, "no server creation right");

var name = "NetSwitch.Check." + Guid.NewGuid().ToString("N");
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
var listening = PipeHost.Run(server, controller, stop.Token);
async Task<NamedPipeClientStream> Connect()
{
    var stream = new NamedPipeClientStream(".", name, Protocol.ClientRights, PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification, HandleInheritability.None);
    await stream.ConnectAsync(2500, stop.Token);
    return stream;
}
using (var bad = await Connect())
{
    await bad.WriteAsync(BitConverter.GetBytes(Protocol.MaximumRequestBytes + 1), stop.Token);
    var buffer = new byte[1];
    Require(await bad.ReadAsync(buffer, stop.Token) == 0, "oversized request disconnected");
}
using (var client = await Connect())
{
    await Protocol.WriteAsync(client, new Request("status", default, default), stop.Token);
    var response = await Protocol.ReadAsync<Snapshot>(client, Protocol.MaximumSnapshotBytes, stop.Token);
    Require(response.Ethernet == ethernet && response.Phone == phone && response.SelectedAdapters.SequenceEqual([ethernet, phone]) &&
        response.Adapters[0].UsingV4 && response.Adapters[1].UsingV6 && response.Error == null, "pipe status round-trip");
}
using (var client = await Connect())
{
    Guid[] ids = [ethernet, phone, ..moreAdapters.Select(adapter => adapter.Id)];
    await Protocol.WriteAsync(client, new Request("select", default, default) { SelectedAdapters = ids }, stop.Token);
    var response = await Protocol.ReadAsync<Snapshot>(client, Protocol.MaximumSnapshotBytes, stop.Token);
    Require(response.Error is null && response.SelectedAdapters.SequenceEqual(ids) && response.ActiveAdapter == ethernet,
        "selection larger than the old pipe buffer round-trips with its active adapter and order");
}
stop.Cancel();
try { await listening; }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
Console.WriteLine("Route, controller integration, pipe framing and authorization checks passed.");

static void Require(bool value, string message)
{
    if (!value) throw new Exception(message);
}

sealed class RecordingPolicy : ISwitchPolicy
{
    public void Apply(Selection? state, bool preparing = false, bool switching = false) { }
    public void Dispose() { }
}
