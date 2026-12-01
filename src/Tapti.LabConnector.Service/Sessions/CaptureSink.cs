using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tapti.LabConnector.Core.Messages;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Service.Sessions;

/// <summary>
/// Capture-only mode (Phase 0): writes each message to
/// <c>capture\yyyyMMdd\HHmmss_fff_{machineName}.astm</c> (UTF-8, one record per CRLF line) and
/// never uploads. Patient identity is masked, like every other file on this PC. A message whose
/// content was already captured for this machine that day (the analyzer resent it) is not written again.
/// </summary>
public sealed class CaptureSink : IMessageSink
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ConnectorPaths _paths;
    private readonly string _fileNamePart;
    private readonly Regex _ownFile;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _hashesDay;
    private readonly HashSet<string> _hashes = new(StringComparer.Ordinal);

    public CaptureSink(ConnectorPaths paths, string machineName)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        ArgumentException.ThrowIfNullOrWhiteSpace(machineName);
        _fileNamePart = SafeFileName(machineName.Trim());
        _ownFile = new Regex($@"^\d{{6}}_\d{{3}}_{Regex.Escape(_fileNamePart)}(_\d+)?\.astm$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public async Task<bool> StoreAsync(Guid machineId, string rawText, DateTime labReceivedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        var content = PatientNameMasker.Mask(rawText).Replace("\r", "\r\n", StringComparison.Ordinal);
        var bytes = Utf8NoBom.GetBytes(content);
        var day = labReceivedAt.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var directory = Path.Combine(_paths.CaptureDirectory, day);
        var baseName = $"{labReceivedAt.ToString("HHmmss_fff", CultureInfo.InvariantCulture)}_{_fileNamePart}";

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            LoadHashesFor(day, directory);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (_hashes.Contains(hash))
            {
                return false;
            }

            var temp = Path.Combine(directory, $"{baseName}.{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                MoveToFreeName(temp, directory, baseName);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            _hashes.Add(hash);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Hashes of this machine's files already captured that day (also after a restart).</summary>
    private void LoadHashesFor(string day, string directory)
    {
        if (_hashesDay == day)
        {
            return;
        }
        _hashes.Clear();
        foreach (var file in Directory.EnumerateFiles(directory, "*.astm"))
        {
            if (_ownFile.IsMatch(Path.GetFileName(file)))
            {
                _hashes.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
            }
        }
        _hashesDay = day;
    }

    private static void MoveToFreeName(string temp, string directory, string baseName)
    {
        for (var attempt = 1; ; attempt++)
        {
            var name = attempt == 1 ? $"{baseName}.astm" : $"{baseName}_{attempt}.astm";
            try
            {
                File.Move(temp, Path.Combine(directory, name), overwrite: false);
                return;
            }
            catch (IOException) when (File.Exists(Path.Combine(directory, name)) && attempt < 1000)
            {
                // Two messages in the same millisecond: keep both.
            }
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
        }
        return builder.ToString();
    }
}
