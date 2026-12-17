using SpotifyDucker.Services;

namespace SpotifyDucker;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], WatchdogService.WatchdogArg, StringComparison.OrdinalIgnoreCase))
        {
            return WatchdogService.RunWatchdog(args);
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
