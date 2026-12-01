using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>
/// Follows today's connector log or message trace (both written masked by the service), with
/// auto-scroll and pause.
/// </summary>
internal sealed class LiveLogTab : UserControl
{
    private const int MaxShownChars = 400_000;

    private readonly ConnectorPaths _paths;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly ComboBox _source = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly CheckBox _pause = new() { Text = "Pause", AutoSize = true, Margin = new Padding(12, 6, 3, 3) };
    private readonly Button _clear = Ui.Button("Clear");
    private readonly Label _file = Ui.Message(Ui.MutedColor);
    private readonly TextBox _text = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        Font = new Font(FontFamily.GenericMonospace, 9f),
        BackColor = SystemColors.Window,
    };
    private LogTail _tail = new();

    public LiveLogTab(ConnectorPaths paths)
    {
        _paths = paths;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        _source.Items.AddRange(["Connector log", "Received messages (trace)"]);
        _source.SelectedIndex = 0;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        bar.Controls.Add(Ui.Caption("Show"));
        bar.Controls.Add(_source);
        bar.Controls.Add(_pause);
        bar.Controls.Add(_clear);
        var fileRow = new Panel { Dock = DockStyle.Top, AutoSize = true };
        fileRow.Controls.Add(_file);

        Controls.Add(_text);
        Controls.Add(fileRow);
        Controls.Add(bar);

        _source.SelectedIndexChanged += (_, _) => Restart();
        _clear.Click += (_, _) => _text.Clear();
        _timer.Tick += (_, _) => ReadMore();
        VisibleChanged += (_, _) =>
        {
            _timer.Enabled = Visible;
            if (Visible)
            {
                ReadMore();
            }
        };
    }

    private string CurrentFile() => _source.SelectedIndex == 1
        ? LiveLogFiles.MessageTrace(_paths, DateTime.Now)
        : LiveLogFiles.ConnectorLog(_paths, DateTime.Now);

    private void Restart()
    {
        _tail = new LogTail();
        _text.Clear();
        ReadMore();
    }

    private void ReadMore()
    {
        if (_pause.Checked)
        {
            return;
        }

        var path = CurrentFile();
        _file.Text = File.Exists(path) ? path : $"{path} (nothing written today yet)";
        string added;
        try
        {
            added = _tail.ReadNew(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _file.Text = $"Cannot read {path}: {ex.Message}";
            return;
        }
        if (added.Length == 0)
        {
            return;
        }

        if (_text.TextLength + added.Length > MaxShownChars)
        {
            var keep = _text.Text[Math.Max(0, _text.TextLength - MaxShownChars / 2)..];
            _text.Text = keep;
        }
        _text.AppendText(added.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", Environment.NewLine, StringComparison.Ordinal));
        _text.SelectionStart = _text.TextLength;
        _text.ScrollToCaret();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
