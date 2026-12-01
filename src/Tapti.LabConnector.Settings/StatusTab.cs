using System.Text.Json;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>Reads <c>status.json</c> every 5 s: service, mode, HMS link, queue, problems and machines.</summary>
internal sealed class StatusTab : UserControl
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly ConnectorPaths _paths;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = (int)RefreshInterval.TotalMilliseconds };
    private readonly Label _service = Ui.Value();
    private readonly Button _start = Ui.Button("Start service");
    private readonly Label _mode = Ui.Value();
    private readonly Label _hms = Ui.Value();
    private readonly Label _queue = Ui.Value();
    private readonly Label _error = Ui.Message(Ui.ErrorColor);
    private readonly Label _unreadable = Ui.Message(Ui.ErrorColor);
    private readonly Label _action = Ui.Message();
    private readonly Label _update = Ui.Message();
    private readonly DataGridView _machines = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
    };

    public StatusTab(ConnectorPaths paths)
    {
        _paths = paths;
        Dock = DockStyle.Fill;
        Padding = new Padding(8);

        var grid = Ui.Grid(2);
        var serviceRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        serviceRow.Controls.Add(_service);
        serviceRow.Controls.Add(_start);
        grid.Controls.Add(Ui.Caption("Service"), 0, 0);
        grid.Controls.Add(serviceRow, 1, 0);
        grid.Controls.Add(Ui.Caption("Mode"), 0, 1);
        grid.Controls.Add(_mode, 1, 1);
        grid.Controls.Add(Ui.Caption("HMS"), 0, 2);
        grid.Controls.Add(_hms, 1, 2);
        grid.Controls.Add(Ui.Caption("Queue"), 0, 3);
        grid.Controls.Add(_queue, 1, 3);
        grid.Controls.Add(Ui.Caption("Problem"), 0, 4);
        grid.Controls.Add(_error, 1, 4);
        grid.Controls.Add(_unreadable, 1, 5);
        grid.Controls.Add(_action, 1, 6);
        grid.Controls.Add(Ui.Caption("Updates"), 0, 7);
        grid.Controls.Add(_update, 1, 7);

        _machines.Columns.Add("Dot", string.Empty);
        _machines.Columns.Add("Machine", "Machine");
        _machines.Columns.Add("Connection", "Connection");
        _machines.Columns.Add("State", "State");
        _machines.Columns.Add("Peer", "Analyzer IP");
        _machines.Columns.Add("Last", "Last message");
        _machines.Columns.Add("Today", "Today");
        _machines.Columns.Add("Problem", "Problem");
        _machines.Columns["Dot"]!.FillWeight = 12;
        _machines.Columns["Today"]!.FillWeight = 40;
        _machines.Columns["Problem"]!.FillWeight = 200;

        var machinesGroup = new GroupBox { Text = "Machines", Dock = DockStyle.Fill, Padding = new Padding(8) };
        machinesGroup.Controls.Add(_machines);
        Controls.Add(machinesGroup);
        Controls.Add(grid);

        _start.Click += async (_, _) => await StartServiceAsync();
        _timer.Tick += (_, _) => RefreshStatus();
        VisibleChanged += (_, _) =>
        {
            _timer.Enabled = Visible;
            if (Visible)
            {
                RefreshStatus();
            }
        };
    }

    private void RefreshStatus()
    {
        ConnectorStatus? status;
        try
        {
            status = StatusFile.Read(_paths);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Being replaced at this moment; the next tick reads the new copy.
            return;
        }

        var view = StatusView.From(status, DateTime.Now);
        _service.Text = view.ServiceText;
        _service.ForeColor = view.IsServiceRunning ? Ui.OkColor : Ui.ErrorColor;
        _start.Visible = !view.IsServiceRunning;
        _mode.Text = view.ModeText;
        _hms.Text = view.HmsText;
        _queue.Text = view.QueueText;
        Ui.Show(_error, view.ErrorText ?? (view.IsServiceRunning ? "None" : null), view.ErrorText is null ? Ui.MutedColor : Ui.ErrorColor);
        Ui.Show(_unreadable, view.UnreadableText, Ui.ErrorColor);
        // Read from the updater's own file: fresh even while the service is stopped.
        var (updateText, updateProblem) = UpdateStatusView.Describe(UpdateStatusFile.TryRead(_paths));
        Ui.Show(_update, updateText, updateProblem ? Ui.ErrorColor : Ui.MutedColor);

        _machines.Rows.Clear();
        foreach (var machine in view.Machines)
        {
            var index = _machines.Rows.Add("●", machine.Name, machine.ConnectionText, machine.ConnectedText, machine.PeerIP, machine.LastMessageText, machine.TodayText, machine.ProblemText ?? "—");
            _machines.Rows[index].Cells[0].Style.ForeColor = machine.ProblemText is not null ? Ui.ErrorColor : machine.IsConnected ? Ui.OkColor : Ui.MutedColor;
            _machines.Rows[index].Cells["Problem"].Style.ForeColor = machine.ProblemText is null ? Ui.MutedColor : Ui.ErrorColor;
            _machines.Rows[index].Cells["Problem"].ToolTipText = machine.ProblemText ?? string.Empty;
        }
    }

    private async Task StartServiceAsync()
    {
        _start.Enabled = false;
        Ui.Show(_action, "Starting the connector service…", SystemColors.ControlText);
        try
        {
            var error = await ServiceControl.StartAsync();
            Ui.Show(_action, error ?? "Service started. The status updates within 10 seconds.", error is null ? Ui.OkColor : Ui.ErrorColor);
        }
        finally
        {
            _start.Enabled = true;
            RefreshStatus();
        }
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
