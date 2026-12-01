using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>
/// Pair with HMS (server address, hospital code, pairing code), show the paired connector with
/// Re-pair, and the capture-only machines (Phase 0). Every save restarts the service.
/// </summary>
internal sealed class ConnectionTab : UserControl
{
    private readonly ConnectorPaths _paths;
    private readonly ConnectorSettingsStore _store;
    private ConnectorSettings _settings = new();
    private bool _hasKey;

    private readonly GroupBox _pairGroup = new() { Text = "Pair with HMS", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
    private readonly TextBox _server = new() { Width = 420, PlaceholderText = "https://api.example.com" };
    private readonly TextBox _hospital = new() { Width = 220, PlaceholderText = "hospital code" };
    private readonly TextBox _code = new() { Width = 140, PlaceholderText = "ABCD-EF12", CharacterCasing = CharacterCasing.Upper };
    private readonly Label _serverError = Ui.Message(Ui.ErrorColor);
    private readonly Label _hospitalError = Ui.Message(Ui.ErrorColor);
    private readonly Label _codeError = Ui.Message(Ui.ErrorColor);
    private readonly Button _pair = Ui.Button("Pair");

    private readonly GroupBox _pairedGroup = new() { Text = "Paired connector", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
    private readonly Label _pairedName = Ui.Value();
    private readonly Label _pairedId = Ui.Value();
    private readonly Label _pairedServer = Ui.Value();
    private readonly Label _pairedHospital = Ui.Value();
    private readonly Button _repair = Ui.Button("Re-pair…");

    private readonly GroupBox _captureGroup = new() { Text = "Capture-only mode (Phase 0)", Dock = DockStyle.Top, Height = 260, Padding = new Padding(8) };
    private readonly CheckBox _captureOnly = new() { Text = "Capture-only: save received messages to files in the capture folder and never send them to HMS", AutoSize = true, Dock = DockStyle.Top };
    private readonly DataGridView _machines = new() { Dock = DockStyle.Fill, AutoGenerateColumns = false, AllowUserToAddRows = true, RowHeadersWidth = 28 };
    private readonly BindingSource _rows = new();
    private readonly Button _saveCapture = Ui.Button("Save capture settings");
    private readonly Label _captureErrors = Ui.Message(Ui.ErrorColor);

    private readonly Label _result = Ui.Message();

    public ConnectionTab(ConnectorPaths paths, ConnectorSettingsStore store)
    {
        _paths = paths;
        _store = store;
        Dock = DockStyle.Fill;
        AutoScroll = true;
        Padding = new Padding(8);

        BuildPairGroup();
        BuildPairedGroup();
        BuildCaptureGroup();

        var resultPanel = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        resultPanel.Controls.Add(_result);
        // Dock=Top stacks in reverse order of adding.
        Controls.Add(_captureGroup);
        Controls.Add(resultPanel);
        Controls.Add(_pairedGroup);
        Controls.Add(_pairGroup);

        _pair.Click += async (_, _) => await PairAsync();
        _repair.Click += async (_, _) => await RepairAsync();
        _saveCapture.Click += async (_, _) => await SaveCaptureAsync();
        LoadState();
    }

    /// <summary>Raised after settings were saved (other tabs refresh their machine lists).</summary>
    public event Action? SettingsChanged;

    private void BuildPairGroup()
    {
        var grid = Ui.Grid(2);
        grid.Controls.Add(Ui.Caption("Server address"), 0, 0);
        grid.Controls.Add(_server, 1, 0);
        grid.Controls.Add(_serverError, 1, 1);
        grid.Controls.Add(Ui.Caption("Hospital code"), 0, 2);
        grid.Controls.Add(_hospital, 1, 2);
        grid.Controls.Add(_hospitalError, 1, 3);
        grid.Controls.Add(Ui.Caption("Pairing code"), 0, 4);
        grid.Controls.Add(_code, 1, 4);
        grid.Controls.Add(_codeError, 1, 5);
        var hint = Ui.Message(Ui.MutedColor);
        hint.Text = "Copy the three values from HMS → Lab Machine Integration → Add connector. The pairing code is valid for 15 minutes.";
        grid.Controls.Add(hint, 1, 6);
        grid.Controls.Add(_pair, 1, 7);
        _pairGroup.Controls.Add(grid);
        AcceptButtonFor(_code, _pair);
    }

    private void BuildPairedGroup()
    {
        var grid = Ui.Grid(2);
        grid.Controls.Add(Ui.Caption("Name"), 0, 0);
        grid.Controls.Add(_pairedName, 1, 0);
        grid.Controls.Add(Ui.Caption("Connector ID"), 0, 1);
        grid.Controls.Add(_pairedId, 1, 1);
        grid.Controls.Add(Ui.Caption("Server address"), 0, 2);
        grid.Controls.Add(_pairedServer, 1, 2);
        grid.Controls.Add(Ui.Caption("Hospital code"), 0, 3);
        grid.Controls.Add(_pairedHospital, 1, 3);
        grid.Controls.Add(_repair, 1, 4);
        _pairedGroup.Controls.Add(grid);
    }

    private void BuildCaptureGroup()
    {
        _machines.Columns.AddRange(
            TextColumn(nameof(CaptureMachineRow.Name), "Machine name", 140),
            ComboColumn(nameof(CaptureMachineRow.ConnectionType), "Connection", CaptureMachineRows.ConnectionTypes, 80),
            TextColumn(nameof(CaptureMachineRow.ListenPort), "LAN port", 70),
            TextColumn(nameof(CaptureMachineRow.AllowedPeerIP), "Allowed analyzer IP", 130),
            TextColumn(nameof(CaptureMachineRow.ComPort), "COM port", 70),
            TextColumn(nameof(CaptureMachineRow.BaudRate), "Baud", 60),
            TextColumn(nameof(CaptureMachineRow.DataBits), "Data bits", 60),
            ComboColumn(nameof(CaptureMachineRow.Parity), "Parity", CaptureMachineRows.Parities, 70),
            TextColumn(nameof(CaptureMachineRow.StopBits), "Stop bits", 60));
        _machines.DataSource = _rows;
        _machines.DataError += (_, e) => e.ThrowException = false;

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        bottom.Controls.Add(_captureErrors);
        bottom.Controls.Add(_saveCapture);
        _captureGroup.Controls.Add(_machines);
        _captureGroup.Controls.Add(bottom);
        _captureGroup.Controls.Add(_captureOnly);
    }

    private void LoadState()
    {
        Ui.Show(_result, null, SystemColors.ControlText);
        try
        {
            _settings = _store.Load();
        }
        catch (InvalidDataException ex)
        {
            _settings = new ConnectorSettings();
            Ui.Show(_result, ex.Message, Ui.ErrorColor);
        }

        try
        {
            _hasKey = !string.IsNullOrEmpty(_store.LoadKey());
        }
        catch (InvalidDataException ex)
        {
            _hasKey = false;
            Ui.Show(_result, ex.Message, Ui.ErrorColor);
        }

        var paired = _hasKey && _settings.LabConnectorID is not null;
        _pairGroup.Visible = !paired;
        _pairedGroup.Visible = paired;
        _server.Text = _settings.ServerAddress ?? string.Empty;
        _hospital.Text = _settings.HospitalCode ?? string.Empty;
        _code.Text = string.Empty;
        _pairedName.Text = _settings.ConnectorName ?? "—";
        _pairedId.Text = _settings.LabConnectorID?.ToString("D") ?? "—";
        _pairedServer.Text = _settings.ServerAddress ?? "—";
        _pairedHospital.Text = _settings.HospitalCode ?? "—";

        _captureOnly.Checked = _settings.CaptureOnly;
        _rows.DataSource = new System.ComponentModel.BindingList<CaptureMachineRow>(CaptureMachineRows.FromSettings(_settings.CaptureMachines)) { AllowNew = true };
        Ui.Show(_serverError, null, Ui.ErrorColor);
        Ui.Show(_hospitalError, null, Ui.ErrorColor);
        Ui.Show(_codeError, null, Ui.ErrorColor);
        Ui.Show(_captureErrors, null, Ui.ErrorColor);
    }

    private async Task PairAsync()
    {
        var input = PairingInput.Parse(_server.Text, _hospital.Text, _code.Text);
        _server.Text = input.ServerAddress;
        _hospital.Text = input.HospitalCode;
        Ui.Show(_serverError, input.ServerAddressError, Ui.ErrorColor);
        Ui.Show(_hospitalError, input.HospitalCodeError, Ui.ErrorColor);
        Ui.Show(_codeError, input.PairingCodeError, Ui.ErrorColor);
        if (!input.IsValid)
        {
            return;
        }

        SetBusy(true, "Pairing…");
        try
        {
            using var http = new HttpClient(LabCloudClient.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            var client = new LabCloudClient(http, () => _settings, () => null, ConnectorVersion.Current);
            var request = new PairRequest(input.PairingCode!, Environment.MachineName, Environment.OSVersion.VersionString, ConnectorVersion.Current);
            var result = await client.PairAsync(request, input.ServerAddress, input.HospitalCode);
            var message = PairOutcomeText.For(result, input.ServerAddress);
            if (!result.IsOk || result.Data is null)
            {
                Ui.Show(_result, message, Ui.ErrorColor);
                return;
            }

            var paired = _settings with
            {
                ServerAddress = input.ServerAddress,
                HospitalCode = input.HospitalCode,
                LabConnectorID = result.Data.LabConnectorID,
                ConnectorName = result.Data.ConnectorName,
            };
            _store.Save(paired);
            _store.SaveKey(result.Data.ConnectorKey);
            await RestartAndReportAsync(message);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Ui.Show(_result, $"Pairing succeeded in HMS but the settings could not be saved on this PC: {ex.Message}", Ui.ErrorColor);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async Task RepairAsync()
    {
        var answer = MessageBox.Show(
            this,
            "Re-pairing removes this connector's key from this PC. Results already received stay on this PC and are sent after the new pairing is approved.\n\nContinue?",
            "Re-pair Tapti Lab Connector",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
        {
            return;
        }

        SetBusy(true, "Removing the pairing…");
        try
        {
            _store.ClearKey();
            _store.Save(_settings with { LabConnectorID = null, ConnectorName = null });
            await RestartAndReportAsync("The pairing was removed. Create a new pairing code in HMS and pair again.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Ui.Show(_result, $"Could not remove the pairing: {ex.Message}", Ui.ErrorColor);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async Task SaveCaptureAsync()
    {
        _machines.EndEdit();
        _rows.EndEdit();
        var rows = _rows.List.Cast<CaptureMachineRow>().ToList();
        var errors = CaptureMachineRows.Validate(rows);
        if (_captureOnly.Checked && errors.Count == 0 && CaptureMachineRows.ToSettings(rows).Count == 0)
        {
            errors = ["Add at least one machine to capture from."];
        }
        Ui.Show(_captureErrors, errors.Count == 0 ? null : string.Join(Environment.NewLine, errors), Ui.ErrorColor);
        if (errors.Count > 0)
        {
            return;
        }

        SetBusy(true, "Saving…");
        try
        {
            _store.Save(_settings with { CaptureOnly = _captureOnly.Checked, CaptureMachines = CaptureMachineRows.ToSettings(rows) });
            await RestartAndReportAsync(_captureOnly.Checked
                ? $"Capture-only mode is on. Received messages are saved in {_paths.CaptureDirectory}."
                : "Capture settings saved. Capture-only mode is off.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Ui.Show(_result, $"Could not save the capture settings: {ex.Message}", Ui.ErrorColor);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async Task RestartAndReportAsync(string doneMessage)
    {
        Ui.Show(_result, "Restarting the connector service…", SystemColors.ControlText);
        var restartError = await ServiceControl.RestartAsync();
        LoadState();
        SettingsChanged?.Invoke();
        Ui.Show(_result,
            restartError is null ? doneMessage : $"{doneMessage}{Environment.NewLine}Settings were saved, but: {restartError}",
            restartError is null ? Ui.OkColor : Ui.ErrorColor);
    }

    private void SetBusy(bool busy, string? text)
    {
        UseWaitCursor = busy;
        foreach (var control in new Control[] { _pair, _repair, _saveCapture, _server, _hospital, _code, _captureOnly, _machines })
        {
            control.Enabled = !busy;
        }
        if (busy)
        {
            Ui.Show(_result, text, SystemColors.ControlText);
        }
    }

    private static void AcceptButtonFor(TextBox box, Button button) =>
        box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                button.PerformClick();
            }
        };

    private static DataGridViewTextBoxColumn TextColumn(string property, string header, int width) =>
        new() { DataPropertyName = property, HeaderText = header, Width = width };

    private static DataGridViewComboBoxColumn ComboColumn(string property, string header, string[] items, int width)
    {
        var column = new DataGridViewComboBoxColumn { DataPropertyName = property, HeaderText = header, Width = width, FlatStyle = FlatStyle.Flat };
        column.Items.AddRange(items.Cast<object>().ToArray());
        return column;
    }
}
