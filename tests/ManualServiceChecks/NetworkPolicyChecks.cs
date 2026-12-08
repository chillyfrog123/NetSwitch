using NetSwitch.Service;
using NetSwitch.Shared;

internal static class NetworkPolicyChecks
{
    internal static void Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "NetSwitch-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            Verify(Path.Combine(path, "network.json"));
            VerifyIndependentRecovery(Path.Combine(path, "recovery.json"));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    private static void Verify(string journal)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var network = new FakeNetwork(a, b, c, d);
        network.Enabled[d] = false; // Disabled by Windows/the user, not NetSwitch.
        var before = new Selection([new(a, "A"), new(b, "B"), new(c, "C")], a, false) { Guards = new()
        {
            [a] = GuardMode.InternetOnly, [b] = GuardMode.InternetOnly,
            [c] = GuardMode.AllTraffic, [d] = GuardMode.AllTraffic
        } };
        using (var policy = new NetworkPolicy(journal, network))
        {
            policy.Apply(before);
            Assert(network.Blocked.SetEquals([b, c, d]) && network.Lan.SetEquals([b]),
                "Only the selected internet guard should be suspended; full guards must not allow LAN.");
            Assert(!network.Enabled[c] && !network.Enabled[d] && network.AdminOperations.SequenceEqual([(c, false)]),
                "Full blocking must disable only adapters that were originally enabled.");

            var switched = before with { Active = b };
            policy.Apply(switched, preparing: true, switching: true);
            Assert(network.Blocked.SetEquals([a, b, c, d]) && network.Lan.SetEquals([a, b]),
                "Both internet guards must stay on during route verification, while retaining LAN.");
            foreach (ushort family in new[] { NetworkInterfaces.IPv4, NetworkInterfaces.IPv6 })
            {
                Assert(network.Settings[(b, family)].Metric == 1 && !network.Settings[(b, family)].IgnoreDefault,
                    "The alternate must have testable IPv4 and IPv6 routes before removing its block.");
                Assert(network.Settings[(a, family)].IgnoreDefault, "The guarded former active adapter must suppress default routes.");
            }
        }

        // Simulate process restart during route verification; operation is
        // rebuilt from the prior committed selection and disk journal.
        using (var recovered = new NetworkPolicy(journal, network))
        {
            recovered.Apply(before);
            Assert(network.Blocked.SetEquals([b, c, d]) && network.Lan.SetEquals([b]),
                "Recovery must restore the exact previous block and LAN exception set.");

            var guardOnly = before with { Guards = new(before.Guards) };
            guardOnly.Guards.Remove(b);
            guardOnly.Guards.Remove(c);
            recovered.Apply(guardOnly, preparing: true);
            Assert(!network.Blocked.Contains(a) && !network.Enabled[c],
                "Editing another adapter must not interrupt the selected adapter before commit.");
            Assert(network.Blocked.Contains(b) && network.Lan.Contains(b),
                "Editing a guard must leave the previous internet block and LAN permissions in force until commit.");

            var changed = before with { Active = b, Guards = new(before.Guards) };
            changed.Guards.Remove(c);
            recovered.Apply(changed, preparing: true, switching: true);
            Assert(!network.Enabled[c] && network.Blocked.Contains(c) && network.Lan.SetEquals([a, b]),
                "Do not remove the previous full block before commit.");
            recovered.Apply(changed);
            Assert(network.Enabled[c] && !network.Enabled[d],
                "Turning protection off must reopen only NetSwitch-owned adapter disables.");
            Assert(network.Blocked.SetEquals([a, d]) && network.Lan.SetEquals([a]),
                "After commit only the new selected internet guard is suspended.");

            network.FailNextWrite = true;
            try
            {
                recovered.Apply(before, preparing: true, switching: true);
                throw new InvalidOperationException("The simulated partial native write failure must throw.");
            }
            catch (IOException) { }
            recovered.Apply(changed); // Controller rollback/recovery path.
            Assert(network.Blocked.SetEquals([a, d]) && network.Lan.SetEquals([a]) && network.Enabled[c],
                "Recovery must undo partial native writes, including newly disabled adapters.");

            var internetInsteadOfFull = changed with { Guards = new(changed.Guards) };
            internetInsteadOfFull.Guards[c] = GuardMode.AllTraffic;
            recovered.Apply(internetInsteadOfFull);
            internetInsteadOfFull.Guards[c] = GuardMode.InternetOnly;
            network.BeforeEnable = id =>
                Assert(id != c || network.Blocked.Contains(c), "Install InternetOnly rules before re-enabling a fully blocked adapter.");
            recovered.Apply(internetInsteadOfFull, preparing: true);
            Assert(!network.Enabled[c], "Preparing a less restrictive mode must not re-enable the adapter.");
            recovered.Apply(internetInsteadOfFull);
            Assert(network.Enabled[c] && network.Blocked.Contains(c) && network.Lan.Contains(c),
                "Re-enabling into InternetOnly must preserve local access and keep the traffic guard.");
            recovered.Restore();
            Assert(network.Blocked.Count == 0 && network.Lan.Count == 0 &&
                network.Settings.Values.All(value => value.Agrees(FakeNetwork.Default)) && !network.Enabled[d],
                "Cleanup must restore owned metrics and rules without enabling a pre-disabled adapter.");
        }
    }

    private static void VerifyIndependentRecovery(string journal)
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var network = new FakeNetwork(a, b, c, d);
        var selected = new Selection([new(a, "A"), new(b, "B"), new(c, "C"), new(d, "D")], c, false);
        var guarded = selected with { Guards = new()
        {
            [a] = GuardMode.InternetOnly, [b] = GuardMode.AllTraffic, [d] = GuardMode.AllTraffic
        } };
        var released = selected with { Guards = new() { [a] = GuardMode.InternetOnly }, PendingGuardOff = [b, d], Pending = true };

        using (var policy = new NetworkPolicy(journal, network))
        {
            policy.Apply(selected);
            foreach (ushort family in new[] { NetworkInterfaces.IPv4, NetworkInterfaces.IPv6 })
            {
                Assert(network.Settings[(c, family)].Metric == 1, "The third selected adapter can be active.");
                Assert(network.Settings[(d, family)].Metric == 60000, "Route preference includes the fourth selection.");
            }

            var originalLuid = network.Luids[b];
            network.Luids[b] = network.Luids[a];
            ExpectNetworkFailure(() => policy.Apply(guarded));
            Assert(network.Enabled[b] && network.Enabled[d] && network.Blocked.Count == 0,
                "Ambiguous Windows interface identities must fail before applying any requested guard.");
            network.Luids[b] = originalLuid;

            policy.Apply(guarded);
            network.BeforeEnable = id =>
            {
                if (id == b) throw new IOException("Device B is restarting.");
            };
            ExpectNetworkFailure(() => policy.Apply(released));
            Assert(network.Enabled[d] && !network.Enabled[b] && network.Blocked.SetEquals([a]),
                "A failed enable on B must not strand D or clear the retained guard on A.");

            network.BeforeEnable = null;
            network.FailedLookup = a;
            ExpectNetworkFailure(() => policy.Apply(released));
            Assert(network.Enabled[b] && network.Blocked.SetEquals([a]),
                "The pending Off restores B before an unrelated guard fails identity lookup.");

            network.FailedLookup = null;
            policy.Apply(guarded);
            network.Enabled.Remove(b); // The disabled device was physically unplugged.
            policy.Apply(released);
            Assert(!network.Enabled.ContainsKey(b) && network.Enabled[d] && network.Blocked.SetEquals([a]),
                "Removing a missing adapter's filters must preserve other guards.");
            Assert(policy.DisabledAdapters.SequenceEqual([b]), "Only the missing adapter should still need enabling.");
        }

        // Reconnect after Off has been accepted and its controller marker cleared.
        network.Enabled[b] = false;
        using var restarted = new NetworkPolicy(journal, network);
        restarted.Apply(released with { Pending = false, PendingGuardOff = [] });
        Assert(network.Enabled[b] && restarted.DisabledAdapters.Count == 0,
            "Off must remember ownership across a restart and complete recovery when the adapter returns.");
        restarted.Apply(Selection.Empty);
        Assert(network.Blocked.Count == 0 && network.Settings.Values.All(value => value.Agrees(FakeNetwork.Default)),
            "Removing all selections and guards should restore the original settings on every adapter.");
    }

    private static void ExpectNetworkFailure(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("The simulated network failure must be reported for retry.");
    }

    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class FakeNetwork : INetworkOperations
    {
        internal static readonly InterfaceSettings Default = new(true, 25, false);
        internal Dictionary<Guid, ulong> Luids { get; }
        internal Guid? FailedLookup { get; set; }
        internal Dictionary<Guid, bool> Enabled { get; }
        internal Dictionary<(Guid, ushort), InterfaceSettings> Settings { get; } = [];
        internal HashSet<Guid> Blocked { get; private set; } = [];
        internal HashSet<Guid> Lan { get; private set; } = [];
        internal List<(Guid, bool)> AdminOperations { get; } = [];
        internal bool FailNextWrite { get; set; }
        internal Action<Guid>? BeforeEnable { get; set; }

        internal FakeNetwork(params Guid[] adapters)
        {
            Luids = adapters.Select((adapter, index) => (adapter, index)).ToDictionary(x => x.adapter, x => (ulong)x.index + 1);
            Enabled = adapters.ToDictionary(adapter => adapter, _ => true);
            foreach (var adapter in adapters)
                foreach (ushort family in new[] { NetworkInterfaces.IPv4, NetworkInterfaces.IPv6 })
                    Settings[(adapter, family)] = Default;
        }

        public ulong? Lookup(Guid adapter)
        {
            if (adapter == FailedLookup) throw new IOException("Adapter identity is temporarily unavailable.");
            return Enabled.ContainsKey(adapter) && Luids.TryGetValue(adapter, out ulong luid) ? luid : null;
        }
        public bool? IsEnabled(Guid adapter) => Enabled.TryGetValue(adapter, out bool enabled) ? enabled : null;

        public void SetEnabled(Guid adapter, bool enabled, Action? beforeChange = null, bool allowMissing = false)
        {
            if (!Enabled.TryGetValue(adapter, out var current))
            {
                if (allowMissing) return;
                throw new IOException("Adapter unavailable");
            }
            if (current == enabled) return;
            beforeChange?.Invoke();
            if (enabled) BeforeEnable?.Invoke(adapter);
            Enabled[adapter] = enabled;
            AdminOperations.Add((adapter, enabled));
        }

        public InterfaceSettings? Read(Guid adapter, ushort family) =>
            Enabled.GetValueOrDefault(adapter) ? Settings.GetValueOrDefault((adapter, family)) : null;

        public void Write(Guid adapter, ushort family, InterfaceSettings target)
        {
            Settings[(adapter, family)] = target;
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("Simulated failure after the OS changed a metric.");
            }
        }

        public void SetBlocks(Dictionary<Guid, ulong> targets, IEnumerable<Guid> tracked)
        {
            Assert(targets.Keys.All(adapter => tracked.Contains(adapter)), "Rules need durable undo keys.");
            Blocked = targets.Keys.ToHashSet();
        }

        public void ClearAdapterBlocks(Guid adapter) => Blocked.Remove(adapter);
        public void AllowLocal(Dictionary<Guid, ulong> adapters) => Lan = adapters.Keys.ToHashSet();
        public void RemoveFilters(IEnumerable<Guid> tracked) { Blocked.Clear(); Lan.Clear(); }
        public void Dispose() => Lan.Clear(); // Only dynamic filters disappear on shutdown.
    }
}
