using System.ComponentModel;
using PeerLink;

namespace MacBookLockAgent;

/// <summary>"Pair with Mac…": paste the mbl1: string shown on the Mac (§9.2).</summary>
internal sealed class PairDialog : Form
{
    private readonly TextBox _input = new()
    {
        Multiline = true,
        Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 10),
        AcceptsReturn = false,
    };

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public PairingCode? Code { get; private set; }

    public PairDialog()
    {
        Text = "Pair with Mac";
        Icon = AppIcon.Window;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 220);

        var help = new Label
        {
            Text = "On the Mac: Settings → Linked computers → Add Windows PC. "
                + "Copy the pairing string (it starts with mbl1:) and paste it here.",
            Dock = DockStyle.Top,
            Height = 48,
            Padding = new Padding(8),
        };
        var ok = new Button { Text = "Pair", DialogResult = DialogResult.None, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) => Accept();
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 40,
            Padding = new Padding(4),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 8, 0) };
        body.Controls.Add(_input);

        Controls.Add(body);
        Controls.Add(buttons);
        Controls.Add(help);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private void Accept()
    {
        if (PairingCode.TryParse(_input.Text, out var code, out var error))
        {
            Code = code;
            _input.Clear();
            DialogResult = DialogResult.OK;
            return;
        }
        var message = error switch
        {
            PairingCode.DecodeError.MissingPrefix => "The string must start with mbl1:",
            PairingCode.DecodeError.BadLength => "The string is too short or too long. Copy all of it.",
            PairingCode.DecodeError.BadCharacter => "The string contains characters that cannot be in a pairing string.",
            PairingCode.DecodeError.ChecksumMismatch => "The string has a typo (checksum mismatch). Copy it again.",
            _ => "The pairing string is not valid.",
        };
        MessageBox.Show(this, message, "Pair with Mac", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}

/// <summary>Status (peers, counters, PC lock state) and the policy settings of §10.1.</summary>
internal sealed class StatusForm : Form
{
    private readonly AgentConfig _config;
    private readonly PeerStore _store;
    private readonly PeerAgent _agent;
    private readonly Action _saved;
    private readonly TextBox _status = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly ComboBox _peers = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1_000 };

    public StatusForm(AgentConfig config, PeerStore store, PeerAgent agent, Action saved)
    {
        _config = config;
        _store = store;
        _agent = agent;
        _saved = saved;
        Text = "MacBook Lock Agent";
        Icon = AppIcon.Window;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 560);
        _status.Font = new Font(FontFamily.GenericMonospace, 9);

        var away = new CheckBox { Text = "Lock when the Mac reports away", Checked = config.LockOnAway, AutoSize = true };
        var macLocked = new CheckBox { Text = "Lock when the Mac's screen locks", Checked = config.LockOnMacLocked, AutoSize = true };
        var sleeping = new CheckBox { Text = "Lock when the Mac goes to sleep", Checked = config.LockOnSleeping, AutoSize = true };
        var timeout = new CheckBox { Text = "Lock when the Mac goes silent (fail closed) after", Checked = config.LockOnTimeout, AutoSize = true };
        var timeoutSeconds = new NumericUpDown { Minimum = 10, Maximum = 600, Value = config.TimeoutSeconds, Width = 70 };
        var respect = new CheckBox { Text = "Ignore away while the Mac's detection is disabled", Checked = config.RespectDisabled, AutoSize = true };
        var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = config.Port, Width = 90 };
        var save = new Button { Text = "Save settings", AutoSize = true };
        save.Click += (_, _) =>
        {
            _config.LockOnAway = away.Checked;
            _config.LockOnMacLocked = macLocked.Checked;
            _config.LockOnSleeping = sleeping.Checked;
            _config.LockOnTimeout = timeout.Checked;
            _config.TimeoutSeconds = (int)timeoutSeconds.Value;
            _config.RespectDisabled = respect.Checked;
            _config.Port = (int)port.Value;
            _saved();
            RefreshStatus();
        };
        var remove = new Button { Text = "Remove Mac", AutoSize = true };
        remove.Click += (_, _) => RemoveSelected();

        var settings = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.TopDown,
            AutoSize = true,
            Padding = new Padding(8),
            WrapContents = false,
        };
        settings.Controls.Add(away);
        settings.Controls.Add(macLocked);
        settings.Controls.Add(sleeping);
        settings.Controls.Add(Row(timeout, timeoutSeconds, new Label { Text = "seconds", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }));
        settings.Controls.Add(respect);
        settings.Controls.Add(Row(new Label { Text = "UDP port", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, port, save));
        settings.Controls.Add(Row(_peers, remove));

        Controls.Add(_status);
        Controls.Add(settings);

        _refresh.Tick += (_, _) => RefreshStatus();
        _refresh.Start();
        RefreshStatus();
        ReloadPeers();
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

    private void ReloadPeers()
    {
        _peers.Items.Clear();
        foreach (var peer in _store.Peers)
        {
            _peers.Items.Add(new PeerItem(peer));
        }
        if (_peers.Items.Count > 0)
        {
            _peers.SelectedIndex = 0;
        }
    }

    private void RemoveSelected()
    {
        if (_peers.SelectedItem is not PeerItem item)
        {
            return;
        }
        var answer = MessageBox.Show(
            this, $"Remove {item}? This PC will ignore it until you pair again.", "Remove Mac",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes)
        {
            return;
        }
        _store.Remove(item.Peer.SenderId);
        _saved();
        ReloadPeers();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refresh.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record PeerItem(StoredPeer Peer)
    {
        public override string ToString() => $"{Peer.Name ?? "Mac"} ({Peer.SenderId.ToString("D")[..8]})";
    }
}
