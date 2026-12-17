using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace MacBookLockAgent;

/// <summary>The tray icon, its menu, and the wiring between the agent's parts.</summary>
internal sealed class AgentContext : ApplicationContext
{
    private readonly AgentLog _log = new();
    private readonly AgentConfig _config;
    private readonly PeerStore _store;
    private readonly NotifyIcon _tray;
    private readonly Locker _locker;
    private readonly SessionWatcher _sessions;
    private readonly PeerAgent _agent;
    private StatusForm? _status;
    private PairingForm? _pairing;

    public AgentContext()
    {
        _config = AgentConfig.Load();
        _store = PeerStore.Load(_log);
        // §12: start at logon is on by default; the tray menu turns it off.
        if (_config.IsNew)
        {
            Autostart.Set(true);
        }

        var autostart = new ToolStripMenuItem("Start at logon") { CheckOnClick = true, Checked = Autostart.IsEnabled };
        autostart.CheckedChanged += (_, _) => Autostart.Set(autostart.Checked);
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("MacBook Lock Agent") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Status and settings…", null, (_, _) => ShowStatus());
        menu.Items.Add("Pair with Mac…", null, (_, _) => Pair());
        menu.Items.Add("Add firewall rule…", null, (_, _) => _ = Firewall.AddRuleAsync(_config.Port, _log));
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Small,
            Text = "MacBook Lock Agent",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowStatus(); // codespell:ignore doubleclick

        _locker = new Locker(_log, Notify);
        _sessions = new SessionWatcher();
        _sessions.LockChanged += locked => _locker.SetLocked(locked);
        _agent = new PeerAgent(_config, _store, _locker, _log, Notify);
        _sessions.ActiveChanged += active => _agent.SetSessionActive(active);

        _log.Info($"agent {PeerAgent.AgentVersion} started");
        if (Locker.IsLockDisabledByPolicy())
        {
            _log.Warn("Group Policy disables LockWorkStation (DisableLockWorkstation)");
            Notify("Locking is disabled", "Group Policy prevents this PC from locking. MacBook Lock cannot lock it.");
        }
        _agent.Reload();
        if (!_agent.IsPaired)
        {
            Notify("Not paired yet", "Right-click the padlock icon and choose \"Pair with Mac…\".");
        }
    }

    private void Notify(string title, string text) => _tray.ShowBalloonTip(5_000, title, text, ToolTipIcon.Info);

    private void Pair()
    {
        if (_pairing is { IsDisposed: false })
        {
            _pairing.Activate();
            return;
        }
        // §12: offer the firewall rule once, before the first pairing needs it.
        if (!_config.FirewallOffered)
        {
            _config.FirewallOffered = true;
            _config.Save();
            var answer = MessageBox.Show(
                "The Mac reaches this PC on UDP port " + _config.Port + ". Windows Firewall blocks it unless a rule allows it.\n\n"
                + "Add a rule now? It allows only this program, only on Private networks, and needs administrator rights once.\n"
                + "You can add it later from the tray menu.",
                "MacBook Lock Agent", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer == DialogResult.Yes)
            {
                _ = Firewall.AddRuleAsync(_config.Port, _log);
            }
        }
        _pairing = new PairingForm(_agent, _config.Port);
        _pairing.Show();
    }

    private void ShowStatus()
    {
        if (_status is { IsDisposed: false })
        {
            _status.Activate();
            return;
        }
        _status = new StatusForm(_config, _agent, () =>
        {
            _config.Save();
            _agent.Reload();
        });
        _status.Show();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pairing?.Dispose();
            _agent.Dispose();
            _sessions.Dispose();
            _locker.Dispose();
            _status?.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _log.Info("agent stopped");
        }
        base.Dispose(disposing);
    }
}

/// <summary>Start at logon via HKCU\...\Run (§12). Per user, no admin rights.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MacBookLockAgent";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } path)
        {
            key.SetValue(ValueName, $"\"{path}\"");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

/// <summary>
/// The inbound firewall rule (§12): UDP, one port, Private profile only, scoped to this program.
/// Added through one elevated PowerShell call (a UAC prompt); the agent itself never runs elevated.
/// </summary>
internal static class Firewall
{
    private const string RuleName = "MacBook Lock Agent";

    /// <summary>
    /// Asynchronous: the UI thread also handles the network, so it must never block on the
    /// elevated process (a lock request could wait behind it).
    /// </summary>
    public static async Task AddRuleAsync(int port, AgentLog log)
    {
        if (Environment.ProcessPath is not { } program)
        {
            return;
        }
        // Single quotes in PowerShell: the only character to escape is the quote itself.
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var script =
            $"Remove-NetFirewallRule -DisplayName {Quote(RuleName)} -ErrorAction SilentlyContinue; "
            + $"New-NetFirewallRule -DisplayName {Quote(RuleName)} -Direction Inbound -Action Allow -Protocol UDP "
            + $"-LocalPort {port} -Profile Private -Program {Quote(program)} | Out-Null";
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = powershell,
                // -EncodedCommand avoids every quoting problem with the path.
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand "
                    + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null)
            {
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
            }
            if (process.HasExited && process.ExitCode == 0)
            {
                log.Info($"firewall rule added: UDP {port}, Private profile, {program}");
                MessageBox.Show(
                    $"Windows Firewall now allows UDP port {port} for this program on Private networks.",
                    "MacBook Lock Agent", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                log.Warn("adding the firewall rule failed or timed out");
                MessageBox.Show(
                    "The firewall rule could not be added. See the README for the command to run yourself.",
                    "MacBook Lock Agent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Win32Exception exception)
        {
            // 1223: the user said no at the UAC prompt.
            log.Warn($"firewall rule not added: {exception.Message}");
        }
    }
}
