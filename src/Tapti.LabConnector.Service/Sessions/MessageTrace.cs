using System.Globalization;
using System.Text;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Daily trace of received messages (<c>trace\trace-yyyyMMdd.log</c>) for the Settings app's
/// live log and for support. Patient name and location are always masked.
/// </summary>
public sealed class MessageTrace
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ConnectorPaths _paths;
    private readonly object _gate = new();

    public MessageTrace(ConnectorPaths paths, bool enabled)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Enabled = enabled;
    }

    public bool Enabled { get; }

    public void Write(string machineName, string peer, string rawText, DateTime localNow)
    {
        if (!Enabled)
        {
            return;
        }

        var text = new StringBuilder()
            .Append(localNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Append(' ').Append(machineName).Append(" (").Append(peer).Append(")\r\n")
            .Append(PatientNameMasker.Mask(rawText).Replace("\r", "\r\n", StringComparison.Ordinal))
            .Append("\r\n\r\n")
            .ToString();
        var path = Path.Combine(
            _paths.TraceDirectory,
            $"trace-{localNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

        lock (_gate)
        {
            Directory.CreateDirectory(_paths.TraceDirectory);
            // ReadWrite sharing so the Settings app can tail the file while the service appends.
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(Utf8NoBom.GetBytes(text));
        }
    }
}
