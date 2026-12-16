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
    private readonly MdnsAdvertiser _mdns;
    private readonly PeerAgent _agent;
    private StatusForm? _status;

    public AgentContext()
    {
        _config = AgentConfig.Load();
        _store = PeerStore.Load();

        var autostart = new ToolStripMenuItem("Start at logon") { CheckOnClick = true, Checked = Autostart.IsEnabled };
        autostart.CheckedChanged += (_, _) => Autostart.Set(autostart.Checked);
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("MacBook Lock Agent") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Status and settings…", null, (_, _) => ShowStatus());
        menu.Items.Add("Pair with Mac…", null, (_, _) => Pair());
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "MacBook Lock Agent",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowStatus(); // codespell:ignore doubleclick

        _locker = new Locker(_log, Notify);
        _sessions = new SessionWatcher();
        _sessions.LockChanged += locked => _locker.SetLocked(locked);
        _mdns = new MdnsAdvertiser(_log);
        _agent = new PeerAgent(_config, _store, _locker, _log, Notify);
        _sessions.ActiveChanged += active => _agent.SetSessionActive(active);
        _agent.ListeningChanged += listening =>
        {
            if (listening)
            {
                _mdns.Register(Environment.MachineName, _config.Port, _config.AgentId);
            }
            else
            {
                _mdns.Unregister();
            }
        };
        SystemEvents.SessionEnding += (_, _) => _mdns.Unregister();

        _log.Info($"agent {PeerAgent.AgentVersion} started");
        if (Locker.IsLockDisabledByPolicy())
        {
            _log.Warn("Group Policy disables LockWorkStation (DisableLockWorkstation)");
            Notify("Locking is disabled", "Group Policy prevents this PC from locking. MacBook Lock cannot lock it.");
        }
        _agent.Reload();
        if (_store.Peers.Count == 0)
        {
            Notify("Not paired yet", "Right-click the shield icon and choose \"Pair with Mac…\".");
        }
    }

    private void Notify(string title, string text) => _tray.ShowBalloonTip(5_000, title, text, ToolTipIcon.Info);

    private void Pair()
    {
        using var dialog = new PairDialog();
        if (dialog.ShowDialog() != DialogResult.OK || dialog.Code is not { } code)
        {
            return;
        }
        _store.Add(code);
        Array.Clear(code.Key);
        _log.Info($"paired with Mac {code.SenderId}");
        _agent.Reload();
        MessageBox.Show(
            $"Paired. On the Mac, pick \"{Environment.MachineName}\" under Linked computers, "
            + $"or enter this PC's address with port {_config.Port}.\n\n"
            + "If nothing arrives, allow inbound UDP on that port in Windows Firewall (Private networks).",
            "MacBook Lock Agent", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ShowStatus()
    {
        if (_status is { IsDisposed: false })
        {
            _status.Activate();
            return;
        }
        _status = new StatusForm(_config, _store, _agent, () =>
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
            _agent.Dispose();
            _mdns.Dispose();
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
