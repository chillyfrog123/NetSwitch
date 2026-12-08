using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetSwitch.Shared;
using NetSwitch.Tray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var releases = new ReleaseChecker();
        using var window = new Popout(releases);
        AdapterInfo[] adapters = [
            new(Guid.NewGuid(), "First", true, true, true, true) { IsPhysical = true },
            new(Guid.NewGuid(), "Second", true, false, false, true) { IsPhysical = true },
            new(Guid.NewGuid(), "Virtual", true, false, false, false)
        ];
        var state = new Snapshot(default, default, false, adapters, null)
        {
            SelectedAdapters = [adapters[0].Id, adapters[1].Id], ActiveAdapter = adapters[0].Id
        };
        window.UpdateNetwork(state);
        window.Show();
        try
        {
            window.OpenSettings();
            Guid[]? requested = null;
            window.SelectionRequested += ids => requested = ids;
            window.AdapterChoice.SelectedValue = adapters[2].Id;
            Click(window.AddButton);
            if (requested is null || !requested.SequenceEqual(adapters.Select(a => a.Id)))
                throw new Exception("Add did not request the third adapter.");
            window.UpdateNetwork(state with { SelectedAdapters = requested });
            window.CompleteSelectionChange();
            if (window.SelectedList.Items.Count != 3 || window.Cards.Items.Count != 3)
                throw new Exception("The third adapter did not appear in both views.");

            var guard = adapters[2] with { Connected = false, CanPair = false, Guard = GuardMode.AllTraffic };
            window.UpdateNetwork(state with { Adapters = [adapters[0], adapters[1], guard] });
            window.FilterChoice.SelectedItem = window.FilterChoice.Items.Cast<ComboBoxItem>()
                .Single(item => Equals(item.Content, "Physical"));
            int offRequests = 0;
            window.GuardRequested += (id, mode) =>
            {
                if (id == guard.Id && mode == GuardMode.Off) offRequests++;
            };
            GuardRow Guard() => window.GuardRows.Children.OfType<GuardRow>().Single(row => row.AdapterId == guard.Id);
            Click(Guard().OffChoice);
            window.UpdateNetwork(state with {
                Adapters = [guard with { Guard = GuardMode.Off, GuardRecoveryPending = true }], Error = "Recovery pending"
            });
            window.CompleteGuardChange();
            Click(Guard().OffChoice);
            if (offRequests != 2) throw new Exception("The blocked adapter could not be released and retried from settings.");
        }
        finally { window.Hide(); window.Close(); }
        Console.WriteLine("WPF Add, filtered offline recovery and Off retry passed.");
    }

    private static void Click(ButtonBase button)
    {
        button.UpdateLayout();
        if (!button.IsEnabled || !button.IsVisible) throw new Exception($"{button.Name} is unavailable.");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }
}
