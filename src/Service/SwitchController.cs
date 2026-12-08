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
                bool noList = request.SelectedAdapters is null;
                if (request.Action == "status" && emptyPair && noList && noGuardPayload) return Status();

                var previous = selection ?? Selection.Empty;
                // Off is a local recovery action with no dependency on adapter discovery or route verification.
                if (request.Action == "guard" && emptyPair && noList && request.Adapter != Guid.Empty && request.Guard == GuardMode.Off)
                {
                    if (previous.Guards.ContainsKey(request.Adapter))
                    {
                        var unguarded = new Dictionary<Guid, GuardMode>(previous.Guards);
                        unguarded.Remove(request.Adapter);
                        var releasing = new HashSet<Guid>(previous.PendingGuardOff) { request.Adapter };
                        Persist(previous with { Guards = unguarded, PendingGuardOff = releasing, Pending = true });
                    }
                    if (selection?.Pending == true || policyError is not null) ReconcileCore();
                    return Status();
                }

                if (previous.Pending) throw new InvalidOperationException("NetSwitch is recovering the previous configuration. You can still turn Data Guard off.");
                Selection desired;
                switch (request.Action)
                {
                    case "select" when emptyPair && noGuardPayload && request.SelectedAdapters is { } ids:
                        if (ids.SequenceEqual(previous.SelectedAdapters.Select(a => a.Id))) return Status();
                        desired = Select(previous, ids);
                        break;
                    case "pair" when noList && noGuardPayload && request.Ethernet != Guid.Empty && request.Phone != Guid.Empty:
                        desired = Select(previous, [request.Ethernet, request.Phone], activateFirst: true);
                        break;
                    case "activate" when emptyPair && noList && request.Adapter != Guid.Empty && request.Guard == GuardMode.Off:
                        if (!previous.SelectedAdapters.Any(a => a.Id == request.Adapter))
                            throw new InvalidOperationException("Choose this adapter in settings first.");
                        if (request.Adapter == previous.Active) return Status();
                        RequireActivatable(request.Adapter, readAdapters(previous, false), previous);
                        desired = previous with { Active = request.Adapter };
                        break;
                    case "toggle" when emptyPair && noList && noGuardPayload:
                        var available = readAdapters(previous, false).Where(a => CanActivate(a, previous)).Select(a => a.Id).ToHashSet();
                        var selected = previous.SelectedAdapters;
                        var start = Array.FindIndex(selected, a => a.Id == previous.Active) + 1;
                        var target = selected.Skip(start).Concat(selected.Take(start))
                            .FirstOrDefault(a => a.Id != previous.Active && available.Contains(a.Id));
                        if (target is null) throw new InvalidOperationException("No other selected adapter is available to activate.");
                        desired = previous with { Active = target.Id };
                        break;
                    case "guard" when emptyPair && noList && request.Adapter != Guid.Empty && Enum.IsDefined(request.Guard):
                        if (previous.Guards.GetValueOrDefault(request.Adapter) == request.Guard) return Status();
                        var current = readAdapters(previous, false);
                        var adapter = Available(request.Adapter, current);
                        if (request.Guard == GuardMode.AllTraffic || adapter.Id != previous.Active)
                            CheckGuardFallback(adapter, current, previous, request.Guard);
                        var guards = new Dictionary<Guid, GuardMode>(previous.Guards) { [request.Adapter] = request.Guard };
                        desired = previous with { Guards = guards };
                        break;
                    default:
                        throw new InvalidOperationException("Invalid NetSwitch request.");
                }

                bool verify = desired.Active != Guid.Empty && (desired.Active != previous.Active || request.Action == "pair");
                // Leave the last confirmed configuration on disk until the candidate is verified.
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
            if (selection is { Pending: true }) Persist(selection with { Pending = false, PendingGuardOff = [] });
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

    private Selection Select(Selection previous, Guid[] ids, bool activateFirst = false)
    {
        if (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new InvalidOperationException("Choose distinct adapters.");

        var current = readAdapters(previous, false);
        var known = current.Where(a => a.CanPair).ToDictionary(a => a.Id);
        var saved = previous.SelectedAdapters.ToDictionary(a => a.Id);
        var selected = ids.Select(id => known.TryGetValue(id, out var adapter)
                ? new SavedAdapter(id, adapter.Name)
                : saved.GetValueOrDefault(id) ?? throw new InvalidOperationException("The selected adapter is not available in Windows."))
            .ToArray();

        Guid active;
        if (activateFirst)
        {
            RequireActivatable(ids[0], current, previous);
            active = ids[0];
        }
        else if (ids.Contains(previous.Active))
            active = previous.Active;
        else
            active = ids.FirstOrDefault(id => known.TryGetValue(id, out var a) && CanActivate(a, previous));
        // Removing the final active selection can resume a paused internet-only block.
        if (active == Guid.Empty && previous.Guards.GetValueOrDefault(previous.Active) == GuardMode.InternetOnly &&
            current.FirstOrDefault(a => a.Id == previous.Active) is { } losingPreference)
            CheckGuardFallback(losingPreference, current, previous, GuardMode.InternetOnly);
        return previous with { SelectedAdapters = selected, Active = active };
    }

    private static AdapterInfo Available(Guid id, AdapterInfo[] adapters) =>
        adapters.FirstOrDefault(a => a.Id == id && a.CanPair)
            ?? throw new InvalidOperationException("The selected adapter is not available in Windows.");

    private static bool CanActivate(AdapterInfo adapter, Selection previous) =>
        adapter.CanPair && adapter.Connected && previous.Guards.GetValueOrDefault(adapter.Id) != GuardMode.AllTraffic;

    private static void RequireActivatable(Guid id, AdapterInfo[] adapters, Selection previous)
    {
        var adapter = Available(id, adapters);
        if (previous.Guards.GetValueOrDefault(id) == GuardMode.AllTraffic)
            throw new InvalidOperationException($"{adapter.Name} has a full block. Remove it in adapter settings first.");
        if (!adapter.Connected) throw new InvalidOperationException($"{adapter.Name} is disconnected.");
    }

    private static void CheckGuardFallback(AdapterInfo adapter, AdapterInfo[] current, Selection previous, GuardMode mode)
    {
        if (!adapter.Connected) return;
        bool carriesInternet = adapter.UsingV4 || adapter.UsingV6 || adapter.HasInternet;
        if (!carriesInternet && mode != GuardMode.AllTraffic) return;

        bool usableFallback = current.Any(other => other.Id != adapter.Id && other.Connected &&
            (!carriesInternet || other.HasInternet) &&
            (previous.Guards.GetValueOrDefault(other.Id) == GuardMode.Off ||
            (previous.Guards[other.Id] == GuardMode.InternetOnly && previous.Active == other.Id)));
        if (!usableFallback)
            throw new InvalidOperationException(carriesInternet
                ? "This adapter is your only known internet connection. Connect another adapter or turn its Data Guard off before blocking this one."
                : "This is your last connected adapter. Connect another adapter or turn its Data Guard off before blocking this one.");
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

        var saved = selection ?? Selection.Empty;
        var rows = adapters.ToDictionary(a => a.Id);
        var selected = saved.SelectedAdapters.ToDictionary(a => a.Id);
        // Keep the Off control reachable even when Windows stops reporting this adapter.
        foreach (var id in selected.Keys.Concat(saved.Guards.Keys).Concat(saved.PendingGuardOff))
            if (!rows.ContainsKey(id))
                rows[id] = new(id, selected.GetValueOrDefault(id)?.Name ?? id.ToString(), false, false, false, false) { CanPair = false };
        adapters = rows.Values.Select(a => a with
        {
            Guard = saved.Guards.GetValueOrDefault(a.Id),
            GuardRecoveryPending = saved.PendingGuardOff.Contains(a.Id)
        }).ToArray();

        var ids = saved.SelectedAdapters.Select(a => a.Id).ToArray();
        // Keep status usable for a tray from a two-slot release during an upgrade.
        var first = ids.FirstOrDefault();
        var second = ids.Skip(1).FirstOrDefault();
        if (saved.Active != Guid.Empty && saved.Active != first && saved.Active != second)
            (first, second) = (saved.Active, first);
        return new(first, second, second != Guid.Empty && second == saved.Active, adapters, error ?? policyError)
            { SelectedAdapters = ids, ActiveAdapter = saved.Active };
    }
}
