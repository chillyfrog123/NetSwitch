using NetSwitch.Shared;

namespace NetSwitch.Service;

internal interface ISwitchPolicy : IDisposable
{
    void Apply(Selection? selection, bool preparing = false, bool switching = false);
}

internal sealed class SwitchController : IDisposable
{
    private readonly ISwitchPolicy policy;
    private readonly Func<Selection?, bool, AdapterInfo[]> readAdapters;
    private readonly Action<Selection> save;
    private readonly object gate = new();
    private Selection? selection;
    private string? policyError;

    internal SwitchController() : this(SelectionStore.Load(), new NetworkPolicy(), AdapterStatus.Read, SelectionStore.Save) { }

    internal SwitchController(Selection? selection, ISwitchPolicy policy,
        Func<Selection?, bool, AdapterInfo[]> readAdapters, Action<Selection> save)
    {
        this.selection = selection;
        this.policy = policy;
        this.readAdapters = readAdapters;
        this.save = save;
    }

    internal Snapshot Execute(Request request)
    {
        lock (gate)
        {
            try
            {
                bool emptyPair = request.Ethernet == Guid.Empty && request.Phone == Guid.Empty;
                bool noGuardPayload = request.Adapter == Guid.Empty && request.Guard == GuardMode.Off;
                if (request.Action == "status" && emptyPair && noGuardPayload) return Status();

                var previous = selection ?? Selection.Empty;
                // Explicit Off is a recovery action, even while rollback is stuck.
                // Persist that intent first so a failure or reboot cannot reapply this guard.
                if (request.Action == "guard" && emptyPair && request.Adapter != Guid.Empty && request.Guard == GuardMode.Off)
                {
                    if (!previous.Pending && !previous.Guards.ContainsKey(request.Adapter) && policyError is null)
                        return Status();
                    var unguarded = new Dictionary<Guid, GuardMode>(previous.Guards);
                    unguarded.Remove(request.Adapter);
                    Persist(previous with { Guards = unguarded, Pending = true });
                    ReconcileCore();
                    return Status();
                }

                if (previous.Pending) throw new InvalidOperationException("NetSwitch is recovering the previous configuration. You can still turn Data Guard off.");
                Selection desired;
                bool verify;
                switch (request.Action)
                {
                    case "pair" when noGuardPayload && request.Ethernet != Guid.Empty && request.Phone != Guid.Empty
                        && request.Ethernet != request.Phone:
                        var adapters = readAdapters(previous, false);
                        var first = Available(request.Ethernet, adapters, previous, mustBeActivatable: true);
                        var second = Available(request.Phone, adapters, previous, mustBeActivatable: false);
                        desired = new(first.Id, first.Name, second.Id, second.Name, false, false) { Guards = previous.Guards };
                        verify = true;
                        break;
                    case "toggle" when emptyPair && noGuardPayload:
                        if (previous.Active == Guid.Empty) throw new InvalidOperationException("Choose two adapters first.");
                        var target = previous.UsePhone ? previous.Ethernet : previous.Phone;
                        Available(target, readAdapters(previous, false), previous, mustBeActivatable: true);
                        desired = previous with { UsePhone = !previous.UsePhone };
                        verify = true;
                        break;
                    case "guard" when emptyPair && request.Adapter != Guid.Empty && Enum.IsDefined(request.Guard):
                        if (previous.Guards.GetValueOrDefault(request.Adapter) == request.Guard) return Status();
                        var guards = new Dictionary<Guid, GuardMode>(previous.Guards);
                        var current = readAdapters(previous, false);
                        var adapter = Available(request.Adapter, current, previous, mustBeActivatable: false);
                        if (request.Guard == GuardMode.InternetOnly && adapter.Id != previous.Active &&
                            (adapter.UsingV4 || adapter.UsingV6) &&
                            !current.Any(other => other.Id != adapter.Id && other.Connected && other.HasInternet))
                            throw new InvalidOperationException("This adapter carries your only known internet connection. Select it as active or connect another adapter before blocking it.");
                        guards[request.Adapter] = request.Guard;
                        desired = previous with { Guards = guards };
                        verify = false;
                        break;
                    default:
                        throw new InvalidOperationException("Invalid NetSwitch request.");
                }

                // Keep the last confirmed state on disk throughout preparation. Any process exit
                // before the final commit reconciles back to this exact pair, active slot and guard map.
                Persist(previous with { Pending = true });
                try
                {
                    policy.Apply(desired, preparing: true, switching: verify);
                    if (verify) VerifyRoutes(desired);
                    Persist(desired);
                    policy.Apply(desired);
                    policyError = null;
                }
                catch (Exception changeError)
                {
                    if (selection?.Pending == false)
                    {
                        // Undo policy immediately even if the first rollback marker cannot be written.
                        selection = previous with { Pending = true };
                        try { save(selection); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    ReconcileCore();
                    return Status("Change failed. " + changeError.Message + (policyError is null ? "" : " " + policyError));
                }
                return Status();
            }
            catch (Exception ex) { return Status(ex.Message); }
        }
    }

    internal void Reconcile()
    {
        lock (gate) ReconcileCore();
    }

    private void ReconcileCore()
    {
        try
        {
            policy.Apply(selection);
            if (selection is { Pending: true }) Persist(selection with { Pending = false });
            policyError = null;
        }
        catch (Exception ex) { policyError = "Network policy needs attention. " + ex.Message; }
    }

    private void Persist(Selection next)
    {
        save(next);
        selection = next;
    }

    private void VerifyRoutes(Selection desired)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { readAdapters(desired, true); return; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(350); }
        }
    }

    public void Dispose() => policy.Dispose();

    private static AdapterInfo Available(Guid id, AdapterInfo[] adapters, Selection previous, bool mustBeActivatable)
    {
        var adapter = adapters.FirstOrDefault(a => a.Id == id && a.CanPair)
            ?? throw new InvalidOperationException("The selected adapter is not available in Windows.");
        if (mustBeActivatable && previous.Guards.GetValueOrDefault(id) == GuardMode.AllTraffic)
            throw new InvalidOperationException($"{adapter.Name} has a full block. Remove it in adapter settings first.");
        if (mustBeActivatable && !adapter.Connected)
            throw new InvalidOperationException($"{adapter.Name} is disconnected.");
        return adapter;
    }

    private Snapshot Status(string? error = null)
    {
        AdapterInfo[] adapters;
        try { adapters = readAdapters(selection, false); }
        catch (Exception ex)
        {
            adapters = [];
            error = (error is null ? "" : error + " ") + "Windows adapter status is unavailable. " + ex.Message;
        }
        return new(selection?.Ethernet ?? Guid.Empty, selection?.Phone ?? Guid.Empty,
            selection?.UsePhone ?? false, adapters, error ?? policyError);
    }
}
