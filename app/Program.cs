namespace HarkDesktop;

public static class Program
{
    public const string Version = "0.2.0";

    [STAThread]
    public static void Main()
    {
        // Ek hi copy chale.
        using var mutex = new Mutex(true, "HarkDesktop-single-instance", out var isNew);
        if (!isNew) return;

        ApplicationConfiguration.Initialize();
        var cfg = Config.Load();
        Log.Write($"HarkDesktop {Version} chalu ({cfg.Name})");
        Application.Run(new TrayApp(cfg));
    }
}
