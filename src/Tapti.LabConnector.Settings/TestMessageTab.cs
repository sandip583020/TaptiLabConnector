using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Simulator;

namespace Tapti.LabConnector.Settings;

/// <summary>Sends a sample analyzer message to a configured LAN machine on this PC (127.0.0.1) to check the setup.</summary>
internal sealed class TestMessageTab : UserControl
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    private readonly ConnectorPaths _paths;
    private readonly ConnectorSettingsStore _store;
    private readonly ComboBox _sample = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly Button _browse = Ui.Button("Browse…");
    private readonly ComboBox _target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly Label _note = Ui.Message(Ui.MutedColor);
    private readonly Button _send = Ui.Button("Send");
    private readonly Label _result = Ui.Message();

    public TestMessageTab(ConnectorPaths paths, ConnectorSettingsStore store)
    {
        _paths = paths;
        _store = store;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        var sampleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        sampleRow.Controls.Add(_sample);
        sampleRow.Controls.Add(_browse);

        var grid = Ui.Grid(2);
        grid.Controls.Add(Ui.Caption("Sample message"), 0, 0);
        grid.Controls.Add(sampleRow, 1, 0);
        grid.Controls.Add(Ui.Caption("Send to"), 0, 1);
        grid.Controls.Add(_target, 1, 1);
        grid.Controls.Add(_note, 1, 2);
        grid.Controls.Add(_send, 1, 3);
        grid.Controls.Add(_result, 1, 4);
        Controls.Add(grid);

        _sample.DisplayMember = nameof(SampleItem.Name);
        _target.DisplayMember = nameof(TestTarget.Display);
        _target.SelectedIndexChanged += (_, _) => Ui.Show(_note, (_target.SelectedItem as TestTarget)?.Note, Ui.MutedColor);
        _browse.Click += (_, _) => Browse();
        _send.Click += async (_, _) => await SendAsync();
        LoadSamples();
        RefreshTargets();
    }

    /// <summary>Re-reads the machines (after settings changed or when the tab is shown).</summary>
    public void RefreshTargets()
    {
        ConnectorSettings settings;
        try
        {
            settings = _store.Load();
        }
        catch (InvalidDataException ex)
        {
            Ui.Show(_result, ex.Message, Ui.ErrorColor);
            return;
        }

        var targets = TestTargets.From(settings, ReadSavedConfig());
        _target.Items.Clear();
        _target.Items.AddRange(targets.Cast<object>().ToArray());
        if (_target.Items.Count > 0)
        {
            _target.SelectedIndex = 0;
        }
        else
        {
            Ui.Show(_note,
                settings.CaptureOnly
                    ? "Add a LAN machine on the Connection tab (capture-only mode) to send a test message."
                    : "No LAN machine yet: assign a LAN machine to this connector in HMS; it appears here once the service received the configuration.",
                Ui.MutedColor);
        }
        _send.Enabled = _target.Items.Count > 0 && _sample.Items.Count > 0;
    }

    private CachedConfig? ReadSavedConfig()
    {
        try
        {
            return File.Exists(_paths.ConfigPath)
                ? JsonSerializer.Deserialize<CachedConfig>(File.ReadAllBytes(_paths.ConfigPath), CloudContracts.CloudJson)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void LoadSamples()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "samples");
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.astm").Order(StringComparer.OrdinalIgnoreCase))
            {
                _sample.Items.Add(new SampleItem(Path.GetFileName(file), file));
            }
        }
        if (_sample.Items.Count > 0)
        {
            _sample.SelectedIndex = 0;
        }
    }

    private void Browse()
    {
        using var dialog = new OpenFileDialog { Filter = "ASTM messages (*.astm)|*.astm|All files (*.*)|*.*", Title = "Choose a sample message" };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        var item = new SampleItem(Path.GetFileName(dialog.FileName), dialog.FileName);
        _sample.Items.Add(item);
        _sample.SelectedItem = item;
        _send.Enabled = _target.Items.Count > 0;
    }

    private async Task SendAsync()
    {
        if (_sample.SelectedItem is not SampleItem sample || _target.SelectedItem is not TestTarget target)
        {
            return;
        }

        _send.Enabled = false;
        UseWaitCursor = true;
        Ui.Show(_result, $"Sending {sample.Name} to {target.Display}…", SystemColors.ControlText);
        try
        {
            var records = SampleFile.ReadRecords(sample.Path);
            using var client = new TcpClient { NoDelay = true };
            using (var connect = new CancellationTokenSource(ConnectTimeout))
            {
                await client.ConnectAsync(IPAddress.Loopback, target.Port, connect.Token);
            }

            var result = await AnalyzerClient.SendAsync(client.GetStream(), records, new AnalyzerOptions(), CancellationToken.None);
            Ui.Show(_result, result.Outcome switch
            {
                SendOutcome.Sent => $"Sent {sample.Name}: {result.Message}. The Status tab shows the message count; the Live log shows it as received.",
                SendOutcome.ConnectionClosed when target.Note is not null => $"The connector closed the connection. {target.Note}",
                _ => $"Not sent: {result.Message}",
            }, result.Outcome == SendOutcome.Sent ? Ui.OkColor : Ui.ErrorColor);
        }
        catch (SocketException)
        {
            Ui.Show(_result, $"Nothing is listening on port {target.Port}. Check on the Status tab that the service is running and the machine is listed.", Ui.ErrorColor);
        }
        catch (OperationCanceledException)
        {
            Ui.Show(_result, $"No answer when connecting to port {target.Port} within 5 seconds.", Ui.ErrorColor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Ui.Show(_result, $"Could not send {sample.Name}: {ex.Message}", Ui.ErrorColor);
        }
        finally
        {
            UseWaitCursor = false;
            _send.Enabled = true;
        }
    }

    private sealed record SampleItem(string Name, string Path);
}
