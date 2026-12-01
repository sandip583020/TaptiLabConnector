using System.Globalization;
using System.Text;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>
/// Reads what was appended to a log file since the last call, while the service keeps writing
/// it. A different file (next day) is read from its start; the first read of a large file returns
/// only its end. The files are already masked by the service (patient name, ID, birth date).
/// </summary>
public sealed class LogTail
{
    private readonly int _maxInitialChars;
    private string? _path;
    private long _position;

    public LogTail(int maxInitialChars = 200_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInitialChars);
        _maxInitialChars = maxInitialChars;
    }

    public string ReadNew(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var isNewFile = !string.Equals(path, _path, StringComparison.OrdinalIgnoreCase) || stream.Length < _position;
        if (isNewFile)
        {
            _path = path;
            _position = Math.Max(0, stream.Length - _maxInitialChars);
        }

        if (stream.Length == _position)
        {
            return string.Empty;
        }

        stream.Position = _position;
        var buffer = new byte[stream.Length - _position];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        _position += read;

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        if (isNewFile && _position > read)
        {
            // Started mid-file: drop the partial first line.
            var firstBreak = text.IndexOf('\n');
            text = firstBreak >= 0 ? text[(firstBreak + 1)..] : text;
        }
        return text;
    }
}

/// <summary>The files the Live log tab follows (names as the service writes them).</summary>
public static class LiveLogFiles
{
    public static string ConnectorLog(ConnectorPaths paths, DateTime localDay) =>
        Path.Combine(paths.LogsDirectory, $"connector-{localDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

    public static string MessageTrace(ConnectorPaths paths, DateTime localDay) =>
        Path.Combine(paths.TraceDirectory, $"trace-{localDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
}
