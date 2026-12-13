namespace HarkDesktop;

public static class Program
{
    public const string Version = "0.6.2";

    [STAThread]
    public static void Main()
    {
        // Ek hi copy chale.
        using var mutex = new Mutex(true, "HarkDesktop-single-instance", out var isNew);
        var args = Environment.GetCommandLineArgs();
        Log.FilePath = Config.LogPath;
        if (args.Contains("--selftest"))
        {
            ApplicationConfiguration.Initialize();
            Environment.Exit(SelfTest.Run());
        }
        // Update ke baad: purani copy band hone tak ruko.
        if (!isNew && args.Contains("--after-update"))
        {
            try { isNew = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { isNew = true; }
        }
        if (!isNew) return;
        SelfUpdater.CleanupOld();

        ApplicationConfiguration.Initialize();
        var cfg = Config.Load();
        Log.Write($"HarkDesktop {Version} chalu ({cfg.Name})");
        Application.Run(new TrayApp(cfg));
    }
}
