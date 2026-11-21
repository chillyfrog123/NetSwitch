using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using NetSwitch.Service;
using NetSwitch.Shared;

NetworkChecks.Run();

(int Family, int Index, long Cost)[] routes = [(2, 11, 20), (2, 11, 20), (2, 12, 30), (23, 12, 10)];
int Never(int _) => throw new Exception("Unexpected tiebreaker");
Require(AdapterStatus.Best(2, routes, Never) == 11 && AdapterStatus.Best(23, routes, Never) == 12, "split default route");
Require(AdapterStatus.Best(2, [], Never) == 0, "no default route");
routes = [..routes, (2, 12, 20)];
Require(AdapterStatus.Best(2, routes, _ => 12) == 12 && AdapterStatus.Best(2, routes, _ => 77) == 0, "equal-cost route lookup");

var ethernet = Guid.NewGuid();
var phone = Guid.NewGuid();
var policy = new RecordingPolicy();
bool connected = true;
Selection? saved = null;
bool rejectRecoveryWrite = false;
AdapterInfo[] Adapters(Selection? current, bool verify)
{
    if (verify)
        Require(!policy.PhonePermitted, "route verification occurs while USB remains blocked");
    return [new(ethernet, "Wired", true, true, false, true), new(phone, "USB", connected, false, true, connected)];
}
void Save(Selection state)
{
    if (rejectRecoveryWrite && state.Pending && saved?.UsePhone == true)
        throw new IOException("Simulated disk failure");
    saved = state;
}
using var controller = new SwitchController(null, policy, Adapters, Save);
var toggle = new Request("toggle", default, default);
Snapshot Apply(Request request) => controller.Execute(request);
Require(Apply(toggle).Error != null && saved is null, "toggle before pairing");
Require(Apply(new("pair", ethernet, ethernet)).Error != null && saved is null, "same adapter");
Require(Apply(new("pair", ethernet, phone)).Error == null && saved is { UsePhone: false, Pending: false }, "pair");
connected = false;
Require(Apply(toggle).Error != null && saved!.UsePhone == false && !policy.PhonePermitted, "target unavailable");
connected = true;
Require(Apply(toggle).UsePhone && policy.PhonePermitted, "select USB");
Require(!Apply(toggle).UsePhone && !policy.PhonePermitted, "select wired");
policy.FailOpening = true;
rejectRecoveryWrite = true;
Require(Apply(toggle).Error != null && saved is { UsePhone: false, Pending: false } && !policy.PhonePermitted,
    "post-commit failure blocks USB even if rollback's first disk write fails");
policy.FailOpening = false;
rejectRecoveryWrite = false;
var workers = Enumerable.Range(0, 10).Select(_ => Task.Run(() => Apply(toggle))).ToArray();
Require((await Task.WhenAll(workers)).All(response => response.Error == null) &&
    saved!.UsePhone == false && !policy.PhonePermitted, "simultaneous toggles are serialized");
using (var recovering = new SwitchController(saved! with { UsePhone = true, Pending = true }, policy, Adapters, Save))
{
    recovering.Reconcile();
    Require(saved is { UsePhone: false, Pending: false } && !policy.PhonePermitted, "interrupted switch at startup");
}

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
    await bad.WriteAsync(BitConverter.GetBytes(1025), stop.Token);
    var buffer = new byte[1];
    Require(await bad.ReadAsync(buffer, stop.Token) == 0, "oversized request disconnected");
}
using (var client = await Connect())
{
    await Protocol.WriteAsync(client, new Request("status", default, default), stop.Token);
    var response = await Protocol.ReadAsync<Snapshot>(client, 512 * 1024, stop.Token);
    Require(response.Ethernet == ethernet && response.Phone == phone && response.Adapters.Length == 2 &&
        response.Adapters[0].UsingV4 && response.Adapters[1].UsingV6 && response.Error == null, "pipe status round-trip");
}
stop.Cancel();
try { await listening; }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
Console.WriteLine("Controller, pipe framing, authorization rules and recovery checks passed.");

static void Require(bool value, string message)
{
    if (!value) throw new Exception(message);
}

sealed class RecordingPolicy : ISwitchPolicy
{
    internal bool PhonePermitted;
    internal bool FailOpening;
    public void Apply(Guid ethernet, Guid phone, bool usePhone)
    {
        PhonePermitted = usePhone;
        if (usePhone && FailOpening) throw new IOException("Simulated policy error");
    }
    public void PreparePhone(Guid ethernet, Guid phone) => PhonePermitted = false;
    public void Dispose() { }
}
