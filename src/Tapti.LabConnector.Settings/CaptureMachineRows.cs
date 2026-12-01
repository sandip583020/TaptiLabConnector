using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>One editable row of the capture-only machine grid (text cells, validated on save).</summary>
public sealed class CaptureMachineRow
{
    public string? Name { get; set; }

    /// <summary><c>Lan</c> or <c>Serial</c>.</summary>
    public string? ConnectionType { get; set; } = "Lan";

    public string? ListenPort { get; set; }

    public string? AllowedPeerIP { get; set; }

    public string? ComPort { get; set; }

    public string? BaudRate { get; set; }

    public string? DataBits { get; set; }

    public string? Parity { get; set; }

    public string? StopBits { get; set; }

    internal bool IsBlank =>
        string.IsNullOrWhiteSpace(Name) && string.IsNullOrWhiteSpace(ListenPort) && string.IsNullOrWhiteSpace(AllowedPeerIP) &&
        string.IsNullOrWhiteSpace(ComPort) && string.IsNullOrWhiteSpace(BaudRate) && string.IsNullOrWhiteSpace(DataBits) &&
        string.IsNullOrWhiteSpace(Parity) && string.IsNullOrWhiteSpace(StopBits);
}

/// <summary>Converts and validates the capture-only machine grid (same rules the service applies).</summary>
public static class CaptureMachineRows
{
    public static readonly string[] ConnectionTypes = ["Lan", "Serial"];
    public static readonly string[] Parities = ["None", "Even", "Odd", "Mark", "Space"];

    public static List<CaptureMachineRow> FromSettings(IEnumerable<CaptureMachine> machines) =>
        machines.Select(m => new CaptureMachineRow
        {
            Name = m.Name,
            ConnectionType = m.ConnectionType,
            ListenPort = Text(m.ListenPort),
            AllowedPeerIP = m.AllowedPeerIP,
            ComPort = m.ComPort,
            BaudRate = Text(m.BaudRate),
            DataBits = Text(m.DataBits),
            Parity = m.Parity,
            StopBits = Text(m.StopBits),
        }).ToList();

    /// <summary>Only call after <see cref="Validate"/> returned no errors; blank rows are dropped.</summary>
    public static List<CaptureMachine> ToSettings(IEnumerable<CaptureMachineRow> rows) =>
        rows.Where(r => !r.IsBlank).Select(r =>
        {
            var isLan = IsLan(r);
            return new CaptureMachine
            {
                Name = r.Name!.Trim(),
                ConnectionType = isLan ? "Lan" : "Serial",
                ListenPort = isLan ? Number(r.ListenPort) : null,
                AllowedPeerIP = isLan ? Blank(r.AllowedPeerIP) : null,
                ComPort = isLan ? null : Blank(r.ComPort)?.ToUpperInvariant(),
                BaudRate = isLan ? null : Number(r.BaudRate),
                DataBits = isLan ? null : Number(r.DataBits),
                Parity = isLan ? null : Blank(r.Parity),
                StopBits = isLan ? null : Number(r.StopBits),
            };
        }).ToList();

    public static IReadOnlyList<string> Validate(IReadOnlyList<CaptureMachineRow> rows)
    {
        var errors = new List<string>();
        var ports = new Dictionary<int, string>();
        var comPorts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.IsBlank)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.Name))
            {
                errors.Add($"Row {i + 1}: enter the machine name");
                continue;
            }
            var name = row.Name.Trim();

            if (IsLan(row))
            {
                if (Number(row.ListenPort) is not { } port || port is < 1024 or > 65535)
                {
                    errors.Add($"{name}: the LAN port must be a number from 1024 to 65535");
                    continue;
                }
                if (ports.TryGetValue(port, out var other))
                {
                    errors.Add($"{name}: port {port} is already used by {other}");
                    continue;
                }
                ports[port] = name;
                if (Blank(row.AllowedPeerIP) is not { } ip)
                {
                    errors.Add($"{name}: enter the analyzer PC's IP address — without it any computer on the network could send results");
                }
                else if (!IPAddress.TryParse(ip, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork || parsed.ToString() != ip)
                {
                    errors.Add($"{name}: allowed analyzer IP \"{ip}\" must be an IPv4 address such as 192.168.1.20");
                }
            }
            else if (string.Equals(row.ConnectionType?.Trim(), "Serial", StringComparison.OrdinalIgnoreCase))
            {
                if (Blank(row.ComPort) is not { } com)
                {
                    errors.Add($"{name}: enter the COM port, e.g. COM3");
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(row.BaudRate) && Number(row.BaudRate) is not > 0)
                {
                    errors.Add($"{name}: the baud rate must be a number, e.g. 9600");
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(row.DataBits) && Number(row.DataBits) is not (>= 5 and <= 8))
                {
                    errors.Add($"{name}: data bits must be 5 to 8");
                    continue;
                }
                if (Blank(row.Parity) is { } parity && !Parities.Contains(parity, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"{name}: parity must be None, Even, Odd, Mark or Space");
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(row.StopBits) && Number(row.StopBits) is not (1 or 2))
                {
                    errors.Add($"{name}: stop bits must be 1 or 2");
                    continue;
                }
                if (comPorts.TryGetValue(com, out var other))
                {
                    errors.Add($"{name}: {com.ToUpperInvariant()} is already used by {other}");
                    continue;
                }
                comPorts[com] = name;
            }
            else
            {
                errors.Add($"{name}: choose Lan or Serial");
            }
        }
        return errors;
    }

    private static bool IsLan(CaptureMachineRow row) =>
        string.IsNullOrWhiteSpace(row.ConnectionType) || string.Equals(row.ConnectionType.Trim(), "Lan", StringComparison.OrdinalIgnoreCase);

    private static int? Number(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? Text(int? value) => value?.ToString(CultureInfo.InvariantCulture);
}
