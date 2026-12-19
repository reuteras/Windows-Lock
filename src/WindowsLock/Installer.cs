using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace WindowsLock;

/// <summary>
/// The downloaded exe installs itself: per user, no admin rights, no installer framework.
/// Run from anywhere else, it copies itself to %LOCALAPPDATA%\Programs\WindowsLock, starts
/// at logon from there, adds an entry under Settings → Apps, offers the firewall rule, and starts
/// the installed copy. Running a newer exe the same way updates it. <c>--uninstall</c> removes it.
/// An install of MacBook Lock Agent (0.4.x and older) is moved over, see <see cref="LegacyInstall"/>.
/// </summary>
internal static class Installer
{
    public const string ExitEventName = @"Local\WindowsLock.Exit";
    public const string MutexName = @"Local\WindowsLock";
    private const string Title = "Windows Lock";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WindowsLock";

    public static string InstallDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "WindowsLock");

    public static string InstalledPath { get; } = Path.Combine(InstallDirectory, "WindowsLock.exe");

    public static bool IsRunningInstalled =>
        Environment.ProcessPath is { } path
        && string.Equals(Path.GetFullPath(path), InstalledPath, StringComparison.OrdinalIgnoreCase);

    private static Version OwnVersion => typeof(Installer).Assembly.GetName().Version ?? new Version(0, 0);

    private static string DisplayVersion => PeerAgent.AgentVersion;

    // Install and update -------------------------------------------------------------------

    /// <summary>Installs or updates from the running exe, then starts the installed copy. False if nothing was installed.</summary>
    /// <param name="silent">From the update check, which already asked: no question, no downgrade, no pairing window.</param>
    public static bool Install(bool silent = false)
    {
        if (Environment.ProcessPath is not { } source)
        {
            return false;
        }
        var legacy = LegacyInstall.InstalledVersion();
        var installed = InstalledVersion() ?? legacy;
        if (silent && installed is { } current && current > OwnVersion)
        {
            MessageBox.Show($"A newer Windows Lock ({Format(current)}) is already installed.", Title,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        var prompt = installed switch
        {
            { } old when legacy is not null && InstalledVersion() is null =>
                $"Update MacBook Lock Agent {Format(old)} to Windows Lock {DisplayVersion}?\n\n"
                + $"The app has a new name and moves to {InstallDirectory}. The pairing with your Mac and the settings are kept.",
            null => $"Install Windows Lock {DisplayVersion} for {Environment.UserName}?\n\n"
                + $"It is installed in {InstallDirectory}, starts when you log on, and locks this PC when "
                + "MacBook Lock locks your Mac. No administrator rights are needed, except once for the firewall rule.",
            { } older when older < OwnVersion => $"Update Windows Lock from {Format(older)} to {DisplayVersion}?",
            { } same when same == OwnVersion => $"Windows Lock {DisplayVersion} is already installed. Install it again?",
            { } newer => $"A newer Windows Lock ({Format(newer)}) is installed. Replace it with the older {DisplayVersion}?",
        };
        var downgrade = installed is not null && installed > OwnVersion;
        if (!silent && MessageBox.Show(prompt, Title, MessageBoxButtons.YesNo, downgrade ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                downgrade ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1) != DialogResult.Yes)
        {
            return false;
        }

        if (!StopRunningAgent())
        {
            MessageBox.Show(
                "Windows Lock is running and did not stop. Right-click the padlock in the notification area, "
                + "choose Exit, and run this file again.",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        // Before anything is written to the new data folder, so the pairing and settings come along.
        var migrating = LegacyInstall.IsPresent;
        var autostart = installed is null || Autostart.IsEnabled || LegacyInstall.AutostartEnabled;
        List<string> moved = migrating ? LegacyInstall.MoveData() : [];
        var log = new AgentLog();
        try
        {
            CopyTo(source, InstalledPath);
            // A fresh install starts at logon. An update keeps the user's choice, pointing it at the new path.
            if (autostart)
            {
                Autostart.Set(true, InstalledPath);
            }
            Register();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Error($"install failed: {exception.Message}");
            MessageBox.Show($"Installing failed: {exception.Message}", Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        log.Info($"installed {DisplayVersion} to {InstalledPath}" + (installed is { } previous ? $" (was {Format(previous)})" : ""));
        if (migrating)
        {
            log.Info($"moved from MacBook Lock Agent: {(moved.Count == 0 ? "no files" : string.Join(", ", moved))}");
            LegacyInstall.Remove(log);
        }

        // §12: the firewall rule is scoped to the program, so it names the installed path. Offer it once.
        var config = AgentConfig.Load();
        if (legacy is not null && config.FirewallOffered)
        {
            // The old rule names the old program, which is gone: it no longer lets the Mac through.
            if (MessageBox.Show(
                    "The firewall rule for MacBook Lock Agent must be replaced, because the program has a new name and folder.\n\n"
                    + $"Replace it now? The new rule allows only Windows Lock, only on Private networks, on UDP port {config.Port}, "
                    + "and needs administrator rights once.\nYou can add it later from the tray menu.",
                    Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                Firewall.Run(Firewall.AddScript(config.Port, InstalledPath), log, wait: true);
            }
        }
        else if (!config.FirewallOffered)
        {
            config.FirewallOffered = true;
            config.Save();
            if (MessageBox.Show(
                    $"The Mac reaches this PC on UDP port {config.Port}. Windows Firewall blocks it unless a rule allows it.\n\n"
                    + "Add a rule now? It allows only Windows Lock, only on Private networks, and needs administrator rights once.\n"
                    + "You can add it later from the tray menu.",
                    Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                Firewall.Run(Firewall.AddScript(config.Port, InstalledPath), log, wait: true);
            }
        }

        Process.Start(new ProcessStartInfo(InstalledPath, silent ? "" : "--first-run")
        {
            UseShellExecute = false,
            WorkingDirectory = InstallDirectory,
        })?.Dispose();
        return true;
    }

    private static Version? InstalledVersion()
    {
        if (!File.Exists(InstalledPath))
        {
            return null;
        }
        var info = FileVersionInfo.GetVersionInfo(InstalledPath);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    private static string Format(Version version) => version.ToString(3);

    /// <summary>
    /// Writes the exe as a new file through a temporary name, so a failed copy never leaves half an exe behind.
    /// Retries briefly: the old exe stays locked for a moment after its process exits.
    /// </summary>
    private static void CopyTo(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".new";
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
        }
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, target, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < 20 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
    }

    /// <summary>Settings → Apps entry, per user (HKCU), so uninstalling needs no admin rights either.</summary>
    private static void Register()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", Title);
        key.SetValue("DisplayVersion", DisplayVersion);
        key.SetValue("Publisher", "reuteras");
        key.SetValue("DisplayIcon", $"\"{InstalledPath}\",0");
        key.SetValue("InstallLocation", InstallDirectory);
        key.SetValue("UninstallString", $"\"{InstalledPath}\" --uninstall");
        key.SetValue("URLInfoAbout", "https://github.com/reuteras/Windows-Lock");
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
        key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, new FileInfo(InstalledPath).Length / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Asks the agent in this session to exit (it watches <see cref="ExitEventName"/>) and waits up
    /// to 10 s for it. True when no agent runs in this session any more.
    /// </summary>
    private static bool StopRunningAgent()
    {
        if (!IsAgentRunning())
        {
            return true;
        }
        // An agent from before the rename (MacBook Lock Agent) watches its own event.
        foreach (var name in new[] { ExitEventName, LegacyInstall.ExitEventName })
        {
            if (EventWaitHandle.TryOpenExisting(name, out var exit))
            {
                using (exit)
                {
                    exit.Set();
                }
            }
        }
        for (var waited = 0; waited < 10_000; waited += 250)
        {
            Thread.Sleep(250);
            if (!IsAgentRunning())
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAgentRunning() => MutexExists(MutexName) || MutexExists(LegacyInstall.MutexName);

    internal static bool MutexExists(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var mutex))
        {
            return false;
        }
        mutex.Dispose();
        return true;
    }

    // Uninstall ----------------------------------------------------------------------------

    /// <summary>From the tray menu: hands over to <c>--uninstall</c> in a new process, which stops this agent.</summary>
    public static void StartUninstall()
    {
        if (!File.Exists(InstalledPath))
        {
            MessageBox.Show(
                $"Windows Lock is not installed in {InstallDirectory}. To remove this copy, choose Exit and delete the file.",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(InstalledPath, "--uninstall") { UseShellExecute = false })?.Dispose();
    }

    /// <summary>
    /// <c>--uninstall</c>, from Settings → Apps or the tray menu: stops the agent and removes start
    /// at logon, the Apps entry, the firewall rule, the settings and the pairing key, then the exe.
    /// </summary>
    public static void Uninstall()
    {
        if (MessageBox.Show(
                "Uninstall Windows Lock?\n\nThis PC stops locking when your Mac locks. The pairing with your Mac, "
                + "the settings and the firewall rule are removed (removing the rule asks for administrator rights).",
                Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }
        if (!StopRunningAgent())
        {
            MessageBox.Show(
                "Windows Lock is running and did not stop. Choose Exit in its tray menu and try again.",
                Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var log = new AgentLog();
        Autostart.Set(false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        // Also removes the rule of MacBook Lock Agent, if one was left.
        Firewall.Run(Firewall.RemoveScript(), log, wait: true);
        LegacyInstall.Remove(log, includingData: true);
        try
        {
            // Settings, the DPAPI-protected pairing key (§9.6) and the log.
            if (Directory.Exists(AgentPaths.Directory))
            {
                Directory.Delete(AgentPaths.Directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Could not remove {AgentPaths.Directory}: {exception.Message}", Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        var removed = IsRunningInstalled ? DeleteAfterExit(InstalledPath) : TryDelete(InstalledPath);
        MessageBox.Show(
            removed ? "Windows Lock was uninstalled." : $"Windows Lock was uninstalled. Delete {InstallDirectory} to finish.",
            Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A running exe cannot delete itself: a hidden cmd.exe waits a few seconds, until this process
    /// has exited, then deletes the exe and its folder if empty.
    /// </summary>
    private static bool DeleteAfterExit(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        // Inside double quotes cmd.exe still expands %VAR%; refuse paths it could misread.
        if (path.IndexOfAny(['"', '%', '^', '!']) >= 0)
        {
            return false;
        }
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Process.Start(new ProcessStartInfo(cmd, $"/d /c ping -n 4 127.0.0.1 >nul & del /f /q \"{path}\" & rmdir \"{directory}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        })?.Dispose();
        return true;
    }
}

/// <summary>Start at logon via HKCU\...\Run (§12). Per user, no admin rights.</summary>
internal static class Autostart
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WindowsLock";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    /// <summary>Turns start at logon on (for <paramref name="path"/>, default this exe) or off.</summary>
    public static void Set(bool enabled, string? path = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && (path ?? Environment.ProcessPath) is { } program)
        {
            key.SetValue(ValueName, $"\"{program}\"");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

/// <summary>
/// The inbound firewall rule (§12): UDP, one port, Private profile only, scoped to the program.
/// Changed through one elevated PowerShell call (a UAC prompt); the agent itself never runs elevated.
/// </summary>
internal static class Firewall
{
    private const string RuleName = "Windows Lock";

    // Single quotes in PowerShell: the only character to escape is the quote itself.
    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>The rule's name before the rename. Every script removes it too, since it names a program that is gone.</summary>
    private const string LegacyRuleName = "MacBook Lock Agent";

    public static string AddScript(int port, string program) =>
        RemoveScript() + "; "
        + $"New-NetFirewallRule -DisplayName {Quote(RuleName)} -Direction Inbound -Action Allow -Protocol UDP "
        + $"-LocalPort {port} -Profile Private -Program {Quote(program)} | Out-Null";

    public static string RemoveScript() =>
        $"Remove-NetFirewallRule -DisplayName {Quote(RuleName)} -ErrorAction SilentlyContinue; "
        + $"Remove-NetFirewallRule -DisplayName {Quote(LegacyRuleName)} -ErrorAction SilentlyContinue";

    /// <summary>From the tray: asynchronous, because the UI thread also handles the network and must never block.</summary>
    public static async Task AddRuleAsync(int port, AgentLog log)
    {
        if (Environment.ProcessPath is not { } program || Start(AddScript(port, program), log) is not { } process)
        {
            return;
        }
        using (process)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
            }
            Report(process, port, program, log);
        }
    }

    /// <summary>From the installer, where nothing else runs: waits up to 60 s.</summary>
    public static void Run(string script, AgentLog log, bool wait)
    {
        using var process = Start(script, log);
        if (wait && process is not null && process.WaitForExit(60_000) && process.ExitCode != 0)
        {
            log.Warn("changing the firewall rule failed");
            MessageBox.Show(
                "The firewall rule could not be changed. See the README for the command to run yourself.",
                RuleName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static Process? Start(string script, AgentLog log)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        try
        {
            return Process.Start(new ProcessStartInfo
            {
                FileName = powershell,
                // -EncodedCommand avoids every quoting problem with the path.
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand "
                    + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (Win32Exception exception)
        {
            // 1223: the user said no at the UAC prompt.
            log.Warn($"firewall rule not changed: {exception.Message}");
            return null;
        }
    }

    private static void Report(Process process, int port, string program, AgentLog log)
    {
        if (process.HasExited && process.ExitCode == 0)
        {
            log.Info($"firewall rule added: UDP {port}, Private profile, {program}");
            MessageBox.Show(
                $"Windows Firewall now allows UDP port {port} for this program on Private networks.",
                RuleName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            log.Warn("adding the firewall rule failed or timed out");
            MessageBox.Show(
                "The firewall rule could not be added. See the README for the command to run yourself.",
                RuleName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

/// <summary>
/// Versions up to 0.4.x were called MacBook Lock Agent and used other names for the program, its data
/// folder, start at logon, the Settings → Apps entry, the firewall rule and the signals between copies.
/// The installer moves the pairing and settings over and removes the rest (the firewall rule goes with
/// the next firewall change, which needs administrator rights). The DPAPI entropy of the pairing key is
/// unchanged, so the key decrypts as before.
/// </summary>
internal static class LegacyInstall
{
    public const string ExitEventName = @"Local\MacBookLockAgent.Exit";
    public const string MutexName = @"Local\MacBookLockAgent";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MacBookLockAgent";
    private const string RunValueName = "MacBookLockAgent";

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string ProgramDirectory => Path.Combine(LocalAppData, "Programs", "MacBookLockAgent");
    private static string ProgramPath => Path.Combine(ProgramDirectory, "MacBookLockAgent.exe");
    private static string DataDirectory => Path.Combine(LocalAppData, "MacBookLockAgent");

    /// <summary>Moved in this order: config.json last, so an interrupted move is finished by the next run.</summary>
    private static readonly string[] DataFiles = ["peer.json", "replay.json", "agent.log.1", "agent.log", "config.json"];

    /// <summary>Anything left of an old install: the program, its data or its Apps entry.</summary>
    public static bool IsPresent
    {
        get
        {
            if (File.Exists(ProgramPath) || Directory.Exists(DataDirectory))
            {
                return true;
            }
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key is not null;
        }
    }

    public static bool AutostartEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Autostart.RunKey);
            return key?.GetValue(RunValueName) is string;
        }
    }

    public static Version? InstalledVersion()
    {
        if (!File.Exists(ProgramPath))
        {
            return null;
        }
        var info = FileVersionInfo.GetVersionInfo(ProgramPath);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    /// <summary>
    /// Moves the settings, pairing, replay guard and log to the new data folder, unless it already has a
    /// configuration (moved last, so it marks a finished move, or a newer install of its own: then the old
    /// files are left where they are). File by file, because the old updater runs the new exe from the old
    /// folder's update subfolder.
    /// </summary>
    public static List<string> MoveData()
    {
        var moved = new List<string>();
        if (!Directory.Exists(DataDirectory) || File.Exists(AgentPaths.Config))
        {
            return moved;
        }
        Directory.CreateDirectory(AgentPaths.Directory);
        foreach (var name in DataFiles)
        {
            var source = Path.Combine(DataDirectory, name);
            var target = Path.Combine(AgentPaths.Directory, name);
            try
            {
                if (File.Exists(source) && !File.Exists(target))
                {
                    File.Move(source, target);
                    moved.Add(name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left in place: the old folder is only removed once it is empty, so nothing is lost.
            }
        }
        return moved;
    }

    /// <summary>
    /// Removes start at logon, the Apps entry, the old program and the old update downloads. The old data
    /// folder goes only when it is empty, or with <paramref name="includingData"/> (uninstall). Whatever is
    /// still in use is tried again by <see cref="RemoveLeftovers"/> when the agent starts.
    /// </summary>
    public static void Remove(AgentLog log, bool includingData = false)
    {
        try
        {
            using (var run = Registry.CurrentUser.OpenSubKey(Autostart.RunKey, writable: true))
            {
                run?.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.Warn($"could not remove the registry entries of MacBook Lock Agent: {exception.Message}");
        }
        RemoveFiles(log, includingData);
    }

    /// <summary>At agent start, after a delay: what the installer could not remove because it was still in use.</summary>
    public static void RemoveLeftovers(AgentLog log)
    {
        if (Installer.MutexExists(MutexName) || (!File.Exists(ProgramPath) && !Directory.Exists(DataDirectory)))
        {
            return;
        }
        RemoveFiles(log, includingData: false);
    }

    private static void RemoveFiles(AgentLog log, bool includingData)
    {
        try
        {
            foreach (var file in new[] { ProgramPath, ProgramPath + ".new" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            if (Directory.Exists(ProgramDirectory) && !Directory.EnumerateFileSystemEntries(ProgramDirectory).Any())
            {
                Directory.Delete(ProgramDirectory);
            }
            if (Directory.Exists(DataDirectory))
            {
                if (includingData)
                {
                    Directory.Delete(DataDirectory, recursive: true);
                }
                else
                {
                    var update = Path.Combine(DataDirectory, "update");
                    if (Directory.Exists(update))
                    {
                        Directory.Delete(update, recursive: true);
                    }
                    if (!Directory.EnumerateFileSystemEntries(DataDirectory).Any())
                    {
                        Directory.Delete(DataDirectory);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Info($"MacBook Lock Agent files still in use, removed later: {exception.Message}");
        }
    }
}
