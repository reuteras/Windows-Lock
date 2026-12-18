using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MacBookLockAgent;

/// <summary>
/// "Pair with Mac…" (§9.2): shows what to type on the Mac, then the comparison code with
/// "Codes match" / "Codes differ", then the result. Closing it ends the attempt.
/// </summary>
internal sealed class PairingForm : Form
{
    private readonly PeerAgent _agent;
    private readonly Label _instructions = new() { Dock = DockStyle.Top, Height = 150, Padding = new Padding(12) };
    private readonly Label _code = new()
    {
        Dock = DockStyle.Top,
        Height = 90,
        TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font(FontFamily.GenericMonospace, 36, FontStyle.Bold),
    };
    private readonly Label _status = new() { Dock = DockStyle.Fill, Padding = new Padding(12) };
    private readonly Button _match = new() { Text = "Codes match", AutoSize = true, Visible = false };
    private readonly Button _differ = new() { Text = "Codes differ", AutoSize = true, Visible = false };
    private readonly Button _close = new() { Text = "Cancel", AutoSize = true };

    public PairingForm(PeerAgent agent, int port)
    {
        _agent = agent;
        Text = "Pair with Mac";
        Icon = AppIcon.Window;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 380);
        TopMost = true;

        var addresses = LocalIPv4Addresses();
        _instructions.Text =
            "On the Mac: MacBook Lock → Settings → Windows PC → Pair…, and type this PC's name or address:\n\n"
            + $"    {Environment.MachineName}\n"
            + (addresses.Count > 0 ? $"    {string.Join("   ", addresses)}\n" : "")
            + $"    UDP port {port}\n\n"
            + "Both screens then show a 6-digit code. Pair only if the two codes are the same.";

        _match.Click += (_, _) => _agent.ConfirmCode();
        _differ.Click += (_, _) => _agent.RejectCode();
        // A modeless window: DialogResult on a button closes only dialogs shown with ShowDialog.
        _close.Click += (_, _) => Close();
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 44,
            Padding = new Padding(6),
        };
        buttons.Controls.Add(_close);
        buttons.Controls.Add(_differ);
        buttons.Controls.Add(_match);

        Controls.Add(_status);
        Controls.Add(_code);
        Controls.Add(_instructions);
        Controls.Add(buttons);
        CancelButton = _close;

        _agent.PairingChanged += Render;
        FormClosed += (_, _) =>
        {
            _agent.PairingChanged -= Render;
            _agent.EndPairing();
        };
        _agent.StartPairing();
        Render();
    }

    private void Render()
    {
        if (IsDisposed || _agent.Pairing is not { } pairing)
        {
            return;
        }
        var remaining = $"{pairing.RemainingMs / 1000 / 60}:{pairing.RemainingMs / 1000 % 60:00}";
        _code.Text = pairing.Code ?? "";
        _match.Visible = _differ.Visible = pairing.Phase == PairingPhase.CompareCodes;
        _close.Text = pairing.Phase is PairingPhase.Paired or PairingPhase.Failed ? "Close" : "Cancel";
        _status.ForeColor = pairing.Phase == PairingPhase.Failed ? Color.Firebrick : SystemColors.ControlText;
        _status.Text = pairing.Phase switch
        {
            PairingPhase.WaitingForMac => $"Waiting for the Mac… ({remaining} left)",
            PairingPhase.CompareCodes =>
                $"Check that the Mac shows exactly this code. If it does, click Codes match here and on the Mac. ({remaining} left)",
            PairingPhase.WaitingForConfirm => $"Waiting for you to confirm on the Mac… ({remaining} left)",
            _ => pairing.Message ?? "",
        };
        if (pairing.Phase != PairingPhase.CompareCodes && pairing.Phase != PairingPhase.WaitingForConfirm)
        {
            _code.Text = "";
        }
    }

    private static List<string> LocalIPv4Addresses()
    {
        var addresses = new List<string>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                addresses.AddRange(adapter.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString()));
            }
        }
        catch (NetworkInformationException)
        {
        }
        return addresses;
    }
}

/// <summary>Status (paired Mac, counters, PC lock state) and the settings of §10.1: port and clock-skew window.</summary>
internal sealed class StatusForm : Form
{
    private readonly AgentConfig _config;
    private readonly PeerAgent _agent;
    private readonly Action _saved;
    private readonly TextBox _status = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1_000 };

    public StatusForm(AgentConfig config, PeerAgent agent, Updater updater, Action saved)
    {
        _config = config;
        _agent = agent;
        _saved = saved;
        Text = Installer.ProductName;
        Icon = AppIcon.Window;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 460);
        _status.Font = new Font(FontFamily.GenericMonospace, 9);

        var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = config.Port, Width = 90 };
        var skew = new NumericUpDown { Minimum = 5, Maximum = 300, Value = config.SkewWindowSeconds, Width = 70 };
        var save = new Button { Text = "Save settings", AutoSize = true };
        save.Click += (_, _) =>
        {
            var portChanged = _config.Port != (int)port.Value;
            _config.Port = (int)port.Value;
            _config.SkewWindowSeconds = (int)skew.Value;
            _saved();
            RefreshStatus();
            if (portChanged)
            {
                MessageBox.Show(
                    this, "Use the same port on the Mac, and add the firewall rule again for the new port.",
                    Installer.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        var updates = new CheckBox
        {
            Text = "Check for new versions once a day",
            Checked = config.CheckForUpdates,
            AutoSize = true,
            Padding = new Padding(0, 4, 0, 0),
        };
        updates.CheckedChanged += (_, _) =>
        {
            _config.CheckForUpdates = updates.Checked;
            _config.Save();
        };
        var checkNow = new Button { Text = "Check now", AutoSize = true };
        checkNow.Click += (_, _) => _ = updater.CheckAsync(userInitiated: true);
        var remove = new Button { Text = "Remove Mac", AutoSize = true };
        remove.Click += (_, _) => RemoveMac();

        var settings = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.TopDown,
            AutoSize = true,
            Padding = new Padding(8),
            WrapContents = false,
        };
        settings.Controls.Add(new Label
        {
            Text = "This PC locks when MacBook Lock locks the Mac (walking away, or Lock Now). To stop it for a while, use Pause locking in the tray menu.",
            AutoSize = true,
            MaximumSize = new Size(600, 0),
        });
        settings.Controls.Add(Row(
            new Label { Text = "UDP port", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, port,
            new Label { Text = "Clock skew (s)", AutoSize = true, Padding = new Padding(12, 6, 0, 0) }, skew,
            save));
        settings.Controls.Add(Row(updates, checkNow));
        settings.Controls.Add(remove);

        Controls.Add(_status);
        Controls.Add(settings);

        _refresh.Tick += (_, _) => RefreshStatus();
        _refresh.Start();
        RefreshStatus();
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        row.Controls.AddRange(controls);
        return row;
    }

    private void RefreshStatus()
    {
        var text = _agent.Describe().ReplaceLineEndings("\r\n");
        if (_status.Text != text)
        {
            _status.Text = text;
        }
    }

    private void RemoveMac()
    {
        if (!_agent.IsPaired)
        {
            return;
        }
        var answer = MessageBox.Show(
            this, "Remove the paired Mac? Its key is deleted and this PC stops listening until you pair again.",
            "Remove Mac", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer == DialogResult.Yes)
        {
            _agent.Unpair();
            RefreshStatus();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refresh.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>"A new version is available": version, release notes and Install and restart / Later / Skip this version.</summary>
internal sealed class UpdateForm : Form
{
    public UpdateForm(PeerLink.UpdateRelease release, string currentVersion)
    {
        Text = "Windows-Lock update";
        Icon = AppIcon.Window;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 400);
        MinimizeBox = false;

        var heading = new Label
        {
            Text = $"Windows-Lock {release.Version.ToString(3)} is available. You have {currentVersion}.",
            Dock = DockStyle.Top,
            Height = 40,
            Padding = new Padding(12, 12, 12, 0),
            Font = new Font(Font, FontStyle.Bold),
        };
        var notes = new TextBox
        {
            Text = release.Notes.ReplaceLineEndings("\r\n"),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
        };
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 4, 12, 4) };
        body.Controls.Add(notes);

        var install = new Button { Text = "Install and restart", AutoSize = true };
        var later = new Button { Text = "Later", AutoSize = true };
        var skip = new Button { Text = "Skip this version", AutoSize = true };
        install.Click += (_, _) =>
        {
            Install?.Invoke();
            Close();
        };
        later.Click += (_, _) => Close();
        skip.Click += (_, _) =>
        {
            Skip?.Invoke();
            Close();
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 44, Padding = new Padding(6) };
        buttons.Controls.Add(install);
        buttons.Controls.Add(later);
        buttons.Controls.Add(skip);

        Controls.Add(body);
        Controls.Add(heading);
        Controls.Add(buttons);
        AcceptButton = install;
        CancelButton = later;
    }

    public event Action? Install;

    public event Action? Skip;
}
