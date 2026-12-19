namespace WindowsLock;

internal static class Program
{
    /// <summary>
    /// Arguments: none (tray agent, or install when run from outside the install folder),
    /// <c>--uninstall</c> (from Settings → Apps or the tray menu), <c>--update</c> (install without asking,
    /// started by the update check), <c>--first-run</c> (set by the
    /// installer: open the pairing window), <c>--run</c> (run in place without installing, for development).
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Contains("--uninstall"))
        {
            Installer.Uninstall();
            return 0;
        }
        if (!Installer.IsRunningInstalled && !args.Contains("--run"))
        {
            // --update: started by the installed agent's update check, which already asked the user.
            return Installer.Install(silent: args.Contains("--update")) ? 0 : 1;
        }
        // One agent per user session. "Local\" scopes the mutex to the session, so fast user
        // switching can run one agent per logged-on user (§12).
        using var single = new Mutex(initiallyOwned: true, Installer.MutexName, out var created);
        if (!created)
        {
            return 0;
        }
        // What the installer could not remove of MacBook Lock Agent (0.4.x) because it was still in use,
        // for example the old updater's download that started the install. Later, once that has exited.
        if (Installer.IsRunningInstalled)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                LegacyInstall.RemoveLeftovers(new AgentLog());
            });
        }
        using var context = new AgentContext(firstRun: args.Contains("--first-run"));
        Application.Run(context);
        return 0;
    }
}
