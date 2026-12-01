using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tapti.LabConnector.Core.Storage;

/// <summary>Reads and writes <c>settings.json</c> and the protected connector key.</summary>
public sealed partial class ConnectorSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] ParityValues = ["None", "Odd", "Even", "Mark", "Space"];

    private readonly ConnectorPaths _paths;
    private readonly ISecretProtector _protector;

    public ConnectorSettingsStore(ConnectorPaths paths, ISecretProtector protector)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    /// <summary>
    /// Settings from disk (defaults when the file does not exist). A damaged file, or one whose
    /// values fail validation (e.g. an edited http:// address), throws <see cref="InvalidDataException"/>.
    /// </summary>
    public ConnectorSettings Load()
    {
        if (!File.Exists(_paths.SettingsPath))
        {
            return new ConnectorSettings();
        }

        ConnectorSettings settings;
        try
        {
            settings = JsonSerializer.Deserialize<ConnectorSettings>(File.ReadAllBytes(_paths.SettingsPath), Json) ?? new ConnectorSettings();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"{_paths.SettingsPath} is damaged ({ex.Message}). Open Tapti Lab Connector Settings and save the connection again.", ex);
        }

        if (FindError(settings) is { } error)
        {
            throw new InvalidDataException($"{_paths.SettingsPath} is not valid: {error} Open Tapti Lab Connector Settings and save the connection again.");
        }
        return settings;
    }

    /// <summary>Validates, then writes atomically. Invalid values throw <see cref="ArgumentException"/> with an actionable message.</summary>
    public void Save(ConnectorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (FindError(settings) is { } error)
        {
            throw new ArgumentException(error, nameof(settings));
        }
        AtomicFile.WriteAllBytes(_paths.SettingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, Json));
    }

    public string? LoadKey()
    {
        if (!File.Exists(_paths.KeyPath))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(_protector.Unprotect(File.ReadAllBytes(_paths.KeyPath)));
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException(
                "The saved connector key cannot be decrypted on this PC (was the folder copied from another PC?). Pair the connector again.", ex);
        }
    }

    /// <summary>Saves the key issued by HMS (<c>lck_</c> + 43 base64url characters), DPAPI-protected.</summary>
    public void SaveKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!KeyPattern().IsMatch(key))
        {
            throw new ArgumentException(
                "The connector key from HMS is not in the expected format (lck_ followed by 43 characters). Pair again.", nameof(key));
        }
        AtomicFile.WriteAllBytes(_paths.KeyPath, _protector.Protect(Encoding.UTF8.GetBytes(key)));
    }

    public void ClearKey()
    {
        if (File.Exists(_paths.KeyPath))
        {
            File.Delete(_paths.KeyPath);
        }
    }

    /// <summary>
    /// Null when <paramref name="address"/> is an absolute https address with no trailing '/',
    /// query or fragment (plain http only for localhost / 127.0.0.1); otherwise the reason.
    /// </summary>
    public static string? ValidateServerAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.IsFile)
        {
            return $"Server address \"{address}\" is not a web address. Copy it from the HMS pairing screen, e.g. https://api.example.com.";
        }

        var isLocalDevelopment = uri.Scheme == Uri.UriSchemeHttp && (uri.Host == "localhost" || uri.Host == "127.0.0.1");
        if (uri.Scheme != Uri.UriSchemeHttps && !isLocalDevelopment)
        {
            return $"Server address \"{address}\" must start with https:// (plain http is allowed only for localhost during development).";
        }

        if (address.EndsWith('/') || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return $"Server address \"{address}\" must be the bare address, without a trailing '/', query or '#'.";
        }
        return null;
    }

    /// <summary>Null when <paramref name="hospitalCode"/> is a tenant subdomain (lowercase letters, digits, '-'); otherwise the reason.</summary>
    public static string? ValidateHospitalCode(string? hospitalCode) =>
        hospitalCode is not null && HospitalCodePattern().IsMatch(hospitalCode)
            ? null
            : $"Hospital code \"{hospitalCode}\" is not valid: use the lowercase code shown on the HMS pairing screen (letters, digits and '-', up to 63 characters).";

    private static string? FindError(ConnectorSettings settings)
    {
        if (settings.ServerAddress is not null && ValidateServerAddress(settings.ServerAddress) is { } addressError)
        {
            return addressError;
        }
        if (settings.HospitalCode is not null && ValidateHospitalCode(settings.HospitalCode) is { } codeError)
        {
            return codeError;
        }

        var ports = new HashSet<int>();
        var comPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in settings.CaptureMachines ?? [])
        {
            if (FindCaptureMachineError(machine) is { } machineError)
            {
                return machineError;
            }
            // The name identifies the machine (status, capture file names), so it must be unique.
            if (!names.Add(machine.Name.Trim()))
            {
                return $"The capture machine name \"{machine.Name.Trim()}\" is used more than once; give each machine its own name.";
            }
            if (machine.ListenPort is { } port && machine.ConnectionType == "Lan" && !ports.Add(port))
            {
                return $"Port {port} is used by more than one capture machine.";
            }
            if (machine.ComPort is { } com && machine.ConnectionType == "Serial" && !comPorts.Add(com))
            {
                return $"{com} is used by more than one capture machine.";
            }
        }
        return null;
    }

    private static string? FindCaptureMachineError(CaptureMachine machine)
    {
        if (string.IsNullOrWhiteSpace(machine.Name))
        {
            return "Every capture machine needs a name.";
        }

        var label = $"Capture machine \"{machine.Name}\":";
        switch (machine.ConnectionType)
        {
            case "Lan":
                if (machine.ListenPort is not (>= 1024 and <= 65535))
                {
                    return $"{label} listen port must be between 1024 and 65535.";
                }
                if (string.IsNullOrWhiteSpace(machine.AllowedPeerIP))
                {
                    return $"{label} enter the analyzer PC's IP address — without it any computer on the network could send results.";
                }
                if (!(IPAddress.TryParse(machine.AllowedPeerIP, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
                         && machine.AllowedPeerIP.Count(c => c == '.') == 3))
                {
                    return $"{label} allowed analyzer address \"{machine.AllowedPeerIP}\" must be an IPv4 address such as 192.168.1.20.";
                }
                return null;

            case "Serial":
                if (machine.ComPort is null || !ComPortPattern().IsMatch(machine.ComPort))
                {
                    return $"{label} serial port must be COM1, COM2, ….";
                }
                if (machine.BaudRate is not > 0)
                {
                    return $"{label} baud rate must be set (Sysmex default 9600).";
                }
                if (machine.DataBits is { } dataBits && dataBits is < 5 or > 8)
                {
                    return $"{label} data bits must be 5 to 8.";
                }
                if (machine.Parity is { } parity && !ParityValues.Contains(parity))
                {
                    return $"{label} parity must be None, Odd, Even, Mark or Space.";
                }
                if (machine.StopBits is { } stopBits && stopBits is not (1 or 2))
                {
                    return $"{label} stop bits must be 1 or 2.";
                }
                return null;

            default:
                return $"{label} connection type must be Lan or Serial.";
        }
    }

    [GeneratedRegex("^[a-z0-9-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex HospitalCodePattern();

    [GeneratedRegex("^lck_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^COM[0-9]{1,3}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ComPortPattern();
}
