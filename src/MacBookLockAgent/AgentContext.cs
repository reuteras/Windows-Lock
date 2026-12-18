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
    private readonly Updater _updater;
    private readonly EventWaitHandle _exitSignal;
    private readonly System.Windows.Forms.Timer _exitWatch = new() { Interval = 500 };
    private StatusForm? _status;
    private PairingForm? _pairing;

    /// <param name="firstRun">Started by the installer: open the pairing window right away.</param>
    public AgentContext(bool firstRun = false)
    {
        _config = AgentConfig.Load();
        _store = PeerStore.Load(_log);
        // The installer and the uninstaller ask this agent to exit through a named event in this session.
        _exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.ExitEventName);
        _exitWatch.Tick += (_, _) =>
        {
            if (_exitSignal.WaitOne(0))
            {
                _log.Info("asked to exit by the installer");
                ExitThread();
            }
        };
        _exitWatch.Start();

        var autostart = new ToolStripMenuItem("Start at logon") { CheckOnClick = true, Checked = Autostart.IsEnabled };
        autostart.CheckedChanged += (_, _) => Autostart.Set(autostart.Checked);
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem(Installer.ProductName) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Status and settings…", null, (_, _) => ShowStatus());
        // §10.1: the same pause lengths as MacBook Lock. Memory only; Lock Now from the Mac still locks.
        // Their handlers are connected below, once the agent exists.
        var pause = new ToolStripMenuItem("Pause locking");
        var pauseLengths = new (string Text, TimeSpan Length)[]
        {
            ("15 minutes", TimeSpan.FromMinutes(15)), ("1 hour", TimeSpan.FromHours(1)), ("4 hours", TimeSpan.FromHours(4)),
        };
        var pauseItems = pauseLengths.Select(p => new ToolStripMenuItem(p.Text) { Tag = p.Length }).ToArray();
        pause.DropDownItems.AddRange(pauseItems);
        var resume = new ToolStripMenuItem("Resume locking") { Visible = false };
        menu.Items.Add(pause);
        menu.Items.Add(resume);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Pair with Mac…", null, (_, _) => Pair());
        menu.Items.Add("Add firewall rule…", null, (_, _) => _ = Firewall.AddRuleAsync(_config.Port, _log));
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        // Their handlers are connected below, once the updater exists.
        var checkUpdates = new ToolStripMenuItem("Check for updates…");
        var updateAvailable = new ToolStripMenuItem("Update available…") { Visible = false };
        menu.Items.Add(checkUpdates);
        menu.Items.Add(updateAvailable);
        menu.Items.Add("Uninstall…", null, (_, _) => Installer.StartUninstall());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Small,
            Text = Installer.ProductName,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowStatus(); // codespell:ignore doubleclick

        _locker = new Locker(_log, Notify);
        _sessions = new SessionWatcher();
        _sessions.LockChanged += locked => _locker.SetLocked(locked);
        _agent = new PeerAgent(_config, _store, _locker, _log, Notify);
        foreach (var item in pauseItems)
        {
            var length = (TimeSpan)item.Tag!;
            item.Click += (_, _) => _agent.Pause(length);
        }
        resume.Click += (_, _) => _agent.Resume();
        _updater = new Updater(_config, _log);
        checkUpdates.Click += (_, _) => _ = _updater.CheckAsync(userInitiated: true);
        updateAvailable.Click += (_, _) => _updater.OfferAvailable();
        menu.Opening += (_, _) =>
        {
            updateAvailable.Visible = _updater.Available is not null;
            updateAvailable.Text = _updater.Available is { } release
                ? $"Update available: {release.Version.ToString(3)}…"
                : "Update available…";
            var until = _agent.PausedUntil;
            pause.Visible = until is null;
            resume.Visible = until is not null;
            resume.Text = until is { } end ? $"Resume locking (paused until {end.ToLocalTime():HH:mm})" : "Resume locking";
        };
        _agent.PauseChanged += () => _tray.Text = _agent.PausedUntil is { } until
            ? $"{Installer.ProductName}: paused until {until.ToLocalTime():HH:mm}"
            : Installer.ProductName;
        _sessions.ActiveChanged += active => _agent.SetSessionActive(active);

        _log.Info($"agent {PeerAgent.AgentVersion} started");
        if (Locker.IsLockDisabledByPolicy())
        {
            _log.Warn("Group Policy disables LockWorkStation (DisableLockWorkstation)");
            Notify("Locking is disabled", "Group Policy prevents this PC from locking. MacBook Lock cannot lock it.");
        }
        _agent.Reload();
        _ = CheckForUpdatesSoonAsync();
        if (!_agent.IsPaired)
        {
            if (firstRun)
            {
                Pair();
            }
            else
            {
                Notify("Not paired yet", "Right-click the padlock icon and choose \"Pair with Mac…\".");
            }
        }
    }

    /// <summary>The daily update check (if on), a little after start so it never delays logon.</summary>
    private async Task CheckForUpdatesSoonAsync()
    {
        await Task.Delay(TimeSpan.FromMinutes(2));
        await _updater.CheckIfDueAsync();
    }

    private void Notify(string title, string text) => Notify(title, text, ToolTipIcon.Info);

    /// <summary>A tray notification; Windows 10 and 11 show it as a system notification.</summary>
    private void Notify(string title, string text, ToolTipIcon icon) => _tray.ShowBalloonTip(10_000, title, text, icon);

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
                Installer.ProductName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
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
        _status = new StatusForm(_config, _agent, _updater, () =>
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
            _exitWatch.Dispose();
            _updater.Dispose();
            _exitSignal.Dispose();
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
