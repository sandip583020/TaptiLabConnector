using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>
/// The three values typed on the Connection tab, cleaned the way people paste them (spaces, a
/// trailing '/', an uppercase hospital code, a code with or without its '-') and then checked with
/// the same rules the settings store and HMS use. Each error is shown next to its own box.
/// </summary>
public sealed record PairingInput(
    string ServerAddress,
    string HospitalCode,
    string? PairingCode,
    string? ServerAddressError,
    string? HospitalCodeError,
    string? PairingCodeError)
{
    /// <summary>HMS pairing-code alphabet (Crockford base32: no I, L, O, U).</summary>
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public const string PairingCodeReason = "Enter the 8 characters of the pairing code shown in HMS, e.g. ABCD-EF12.";

    public bool IsValid => ServerAddressError is null && HospitalCodeError is null && PairingCodeError is null;

    public static PairingInput Parse(string? serverAddress, string? hospitalCode, string? pairingCode)
    {
        var server = CleanServerAddress(serverAddress);
        var hospital = (hospitalCode ?? string.Empty).Trim().ToLowerInvariant();
        var code = NormalizePairingCode(pairingCode);
        return new PairingInput(
            server,
            hospital,
            code,
            ConnectorSettingsStore.ValidateServerAddress(server),
            ConnectorSettingsStore.ValidateHospitalCode(hospital),
            code is null ? PairingCodeReason : null);
    }

    public static string CleanServerAddress(string? serverAddress) =>
        (serverAddress ?? string.Empty).Trim().TrimEnd('/').Trim();

    /// <summary>Same rule as HMS <c>PairingCode.Normalize</c>: uppercase, no '-' or spaces, O→0, I/L→1, exactly 8 alphabet characters.</summary>
    public static string? NormalizePairingCode(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var chars = new List<char>(8);
        foreach (var raw in input.ToUpperInvariant())
        {
            var c = raw switch
            {
                '-' or ' ' => '\0',
                'O' => '0',
                'I' or 'L' => '1',
                _ => raw,
            };
            if (c == '\0')
            {
                continue;
            }
            if (Alphabet.IndexOf(c) < 0)
            {
                return null;
            }
            chars.Add(c);
        }
        return chars.Count == 8 ? new string(chars.ToArray()) : null;
    }
}

/// <summary>What the Connection tab says after a pairing attempt.</summary>
public static class PairOutcomeText
{
    public static string For(CloudCallResult<PairResult> result, string serverAddress)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Kind switch
        {
            CloudCallKind.Ok when result.Data is { } data => $"Paired as {data.ConnectorName}. Ask the HMS admin to approve it in Lab Machine Connector; the Status tab shows when it is connected.",
            CloudCallKind.Network => $"Cannot reach {serverAddress}. Check the internet connection and the server address.",
            CloudCallKind.BadRequest => result.Message ?? "HMS did not accept the pairing code. Create a new code in HMS and try again.",
            _ => result.Message ?? $"Pairing failed ({result.Kind}). Try again in a minute.",
        };
    }
}
