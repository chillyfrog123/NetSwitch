using System.Windows;
using NetSwitch.IPC;

namespace NetSwitch.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var localization = new Localization();
        localization.Apply(localization.Settings.Language);
        bool simulation = e.Args.Contains("--simulation", StringComparer.OrdinalIgnoreCase);
        int index = Array.IndexOf(e.Args, "--pipe");
        string pipe = index >= 0 && index + 1 < e.Args.Length ? e.Args[index + 1] : simulation ? PipeNames.ForCurrentUser() : PipeNames.Default;
        try
        {
            var window = new MainWindow(new PipeClient(pipe, simulation), localization, simulation, pipe);
            MainWindow = window;
            window.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show(localization["StartupFailed"] + "\n" + error.Message, "NetSwitch", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
