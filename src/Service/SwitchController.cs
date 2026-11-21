using NetSwitch.Shared;

namespace NetSwitch.Service;

internal interface ISwitchPolicy : IDisposable
{
    void Apply(Guid ethernet, Guid phone, bool usePhone);
    void PreparePhone(Guid ethernet, Guid phone);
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
                if (request.Action == "status" && request.Ethernet == Guid.Empty && request.Phone == Guid.Empty)
                    return Status();

                Selection desired;
                switch (request.Action)
                {
                    case "pair" when request.Ethernet != Guid.Empty && request.Phone != Guid.Empty && request.Ethernet != request.Phone:
                        var adapters = readAdapters(selection, false);
                        var ethernet = Available(request.Ethernet, adapters, "Ethernet");
                        var phone = Available(request.Phone, adapters, "USB");
                        desired = new(ethernet.Id, ethernet.Name, phone.Id, phone.Name, false, false);
                        break;
                    case "toggle" when request.Ethernet == Guid.Empty && request.Phone == Guid.Empty:
                        if (selection is null) throw new InvalidOperationException("Pair Ethernet and USB first.");
                        if (selection.Pending) throw new InvalidOperationException("NetSwitch is recovering the previous switch.");
                        var target = selection.UsePhone ? selection.Ethernet : selection.Phone;
                        Available(target, readAdapters(selection, false), selection.UsePhone ? selection.EthernetName : selection.PhoneName);
                        desired = selection with { UsePhone = !selection.UsePhone };
                        break;
                    default:
                        throw new InvalidOperationException("Invalid NetSwitch request.");
                }

                // A restart at any point before the final commit must re-establish the phone block.
                var recovery = desired with { UsePhone = false, Pending = true };
                Persist(recovery);
                try
                {
                    if (desired.UsePhone) policy.PreparePhone(desired.Ethernet, desired.Phone);
                    else policy.Apply(desired.Ethernet, desired.Phone, false);
                    VerifyRoutes(desired);
                    Persist(desired);
                    if (desired.UsePhone) policy.Apply(desired.Ethernet, desired.Phone, true);
                    policyError = null;
                }
                catch (Exception changeError)
                {
                    if (selection != recovery)
                    {
                        // A failed disk write must never prevent the immediate attempt to block USB.
                        selection = recovery;
                        try { save(recovery); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    ReconcileCore();
                    return Status("Switch failed. " + changeError.Message + (policyError is null ? "" : " " + policyError));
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
        if (selection is null) return;
        try
        {
            var safe = selection with { UsePhone = !selection.Pending && selection.UsePhone, Pending = false };
            policy.Apply(safe.Ethernet, safe.Phone, safe.UsePhone);
            if (selection.Pending) Persist(safe);
            policyError = null;
        }
        catch (Exception ex) { policyError = "Network policy needs attention. " + ex.Message; }
    }

    private void Persist(Selection next)
    {
        save(next);
        selection = next;
    }

    // An adapter whose default route was suppressed can take a moment to publish it again.
    private void VerifyRoutes(Selection desired)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { readAdapters(desired, true); return; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(350); }
        }
    }

    public void Dispose() => policy.Dispose();

    private static AdapterInfo Available(Guid id, AdapterInfo[] adapters, string name)
    {
        var adapter = adapters.FirstOrDefault(a => a.Id == id && a.CanPair && a.Connected);
        return adapter ?? throw new InvalidOperationException($"{name} is unavailable. Connect it and try again.");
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
