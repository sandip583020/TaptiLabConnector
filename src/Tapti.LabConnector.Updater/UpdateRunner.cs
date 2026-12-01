using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Updater;

/// <summary>
/// One update check (spec P11, amended). Installs a newer connector only when:
/// <list type="number">
/// <item>this updater has a publisher pinned in at build time (otherwise auto-update is disabled);</item>
/// <item>the updates folder is protected (SYSTEM + Administrators only) before anything is downloaded;</item>
/// <item>the package's SHA-256 equals the offer;</item>
/// <item>Windows trusts its Authenticode signature and the signer is a PINNED publisher (the server's thumbprint
/// is a hint: when sent it must name the same signer, but it can never add one);</item>
/// <item>the package is held open with no write / delete sharing from the hash check until msiexec exits.</item>
/// </list>
/// Anything else is refused, deleted, logged and recorded in update-status.json.
/// </summary>
public sealed partial class UpdateRunner
{
    /// <summary>Generous for an MSI; anything bigger is not a connector package.</summary>
    public const long MaxPackageBytes = 500L * 1024 * 1024;

    public const string UnsignedBuildMessage = "Updates disabled: unsigned build";

    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(30);

    private const int MsiSuccess = 0;
    private const int MsiSuccessRebootRequired = 3010;

    private readonly IConnectorUpdateApi _api;
    private readonly IPackageSignatureVerifier _signature;
    private readonly IProcessRunner _process;
    private readonly IUpdateFolderGuard _folder;
    private readonly ConnectorPaths _paths;
    private readonly Func<string> _installedVersion;
    private readonly IReadOnlySet<string> _pinnedPublishers;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateRunner> _logger;

    public UpdateRunner(
        IConnectorUpdateApi api,
        IPackageSignatureVerifier signature,
        IProcessRunner process,
        IUpdateFolderGuard folder,
        ConnectorPaths paths,
        Func<string> installedVersion,
        IReadOnlySet<string> pinnedPublishers,
        TimeProvider time,
        ILogger<UpdateRunner> logger)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _signature = signature ?? throw new ArgumentNullException(nameof(signature));
        _process = process ?? throw new ArgumentNullException(nameof(process));
        _folder = folder ?? throw new ArgumentNullException(nameof(folder));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _installedVersion = installedVersion ?? throw new ArgumentNullException(nameof(installedVersion));
        _pinnedPublishers = pinnedPublishers ?? throw new ArgumentNullException(nameof(pinnedPublishers));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<UpdateResult> RunAsync(CancellationToken ct = default)
    {
        var installed = _installedVersion();
        if (_pinnedPublishers.Count == 0)
        {
            // A developer / unsigned build: nothing could ever be verified, so HMS is not even asked.
            return Record(UpdateOutcome.Disabled, installed, null, UnsignedBuildMessage);
        }

        var offer = await _api.GetUpdateAsync(ct).ConfigureAwait(false);
        if (!offer.IsOk || offer.Data is null)
        {
            return Record(UpdateOutcome.Failed, installed, null,
                offer.Message ?? "HMS did not answer the update check; it is tried again at the next scheduled time.");
        }

        var info = offer.Data;
        if (string.IsNullOrWhiteSpace(info.Version))
        {
            return Record(UpdateOutcome.NoUpdateOffered, installed, null, "HMS offers no connector update.");
        }

        var version = info.Version.Trim();
        if (!UpdateVersion.IsNewer(version, installed))
        {
            return Record(UpdateOutcome.UpToDate, installed, version, $"Version {installed} is up to date (HMS offers {version}).");
        }

        // An offer that cannot be verified is refused before anything is downloaded.
        var serverPublisher = info.PublisherThumbprint?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        if (!Sha256Pattern().IsMatch(info.Sha256 ?? string.Empty)
            || (!string.IsNullOrEmpty(serverPublisher) && !ThumbprintPattern().IsMatch(serverPublisher)))
        {
            return Refuse(installed, version,
                $"HMS offers version {version} without a valid package hash or publisher, so it was not downloaded. Contact Tapti support.");
        }

        if (_folder.Secure(_paths.UpdatesDirectory) is { } folderProblem)
        {
            return Refuse(installed, version, $"Version {version} was not downloaded: {folderProblem}");
        }

        var msi = Path.Combine(_paths.UpdatesDirectory, $"TaptiLabConnector-Setup-{version}.msi");
        DeletePackage(msi); // never reuse a file that was already there
        DeletePackage(msi + ".part");
        var download = await _api.DownloadUpdatePackageAsync(msi, MaxPackageBytes, ct).ConfigureAwait(false);
        if (!download.IsOk)
        {
            return Record(UpdateOutcome.Failed, installed, version, download.Message ?? $"Version {version} could not be downloaded; it is tried again later.");
        }

        UpdateResult outcome;
        // Held from the hash check until msiexec exits: no other process can change or replace the verified file.
        using (var package = new FileStream(msi, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            outcome = await VerifyAndInstallAsync(package, msi, installed, version, info.Sha256!, serverPublisher, ct).ConfigureAwait(false);
        }

        if (outcome.Outcome is UpdateOutcome.Installed or UpdateOutcome.Refused)
        {
            DeletePackage(msi);
        }
        return outcome;
    }

    private async Task<UpdateResult> VerifyAndInstallAsync(
        FileStream package, string msi, string installed, string version, string sha256, string? serverPublisher, CancellationToken ct)
    {
        if (!PackageHash.Matches(package, sha256))
        {
            return Refuse(installed, version, $"The downloaded package for version {version} does not match the hash HMS gave, so it was deleted and not installed.");
        }

        var signature = _signature.Verify(package);
        if (!signature.IsTrusted)
        {
            return Refuse(installed, version, $"Version {version} was not installed: {signature.Problem ?? "its signature is not trusted."}");
        }

        var signer = signature.SignerThumbprint?.ToUpperInvariant();
        if (signer is null || !_pinnedPublishers.Contains(signer))
        {
            return Refuse(installed, version,
                $"Version {version} was not installed: it is signed by a different publisher (certificate {signer ?? "unknown"}) than the one this connector trusts.");
        }
        if (!string.IsNullOrEmpty(serverPublisher) && !string.Equals(serverPublisher, signer, StringComparison.Ordinal))
        {
            return Refuse(installed, version,
                $"Version {version} was not installed: HMS names publisher {serverPublisher} but the package is signed by {signer}.");
        }

        var log = Path.Combine(_paths.UpdatesDirectory, $"install-{version}.log");
        var msiexec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        _logger.LogInformation("Installing Tapti Lab Connector {Version} (verified hash and signature by {Signer}); log {Log}", version, signer, log);

        int exitCode;
        try
        {
            exitCode = await _process.RunAsync(msiexec, $"/i \"{msi}\" /qn /norestart /l*v \"{log}\"", InstallTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Record(UpdateOutcome.Failed, installed, version, $"Installing version {version} did not complete: {ex.Message} See {log}.");
        }

        if (exitCode is MsiSuccess or MsiSuccessRebootRequired)
        {
            return Record(UpdateOutcome.Installed, installed, version, exitCode == MsiSuccessRebootRequired
                ? $"Version {version} installed. Windows asks for a restart to finish replacing files in use."
                : $"Version {version} installed.");
        }
        return Record(UpdateOutcome.Failed, installed, version, $"Installing version {version} failed (Windows Installer code {exitCode}). See {log}.");
    }

    private UpdateResult Refuse(string installed, string version, string message)
    {
        // A failed check means the package or the offer was tampered with or mis-published: an error.
        _logger.LogError("Update refused: {Message}", message);
        return Record(UpdateOutcome.Refused, installed, version, message, alreadyLogged: true);
    }

    private UpdateResult Record(UpdateOutcome outcome, string installed, string? offered, string message, bool alreadyLogged = false)
    {
        var result = new UpdateResult
        {
            CheckedAt = _time.GetLocalNow().DateTime,
            Outcome = outcome,
            InstalledVersion = installed,
            OfferedVersion = offered,
            Message = message,
        };

        if (!alreadyLogged)
        {
            var level = outcome switch
            {
                UpdateOutcome.Failed => LogLevel.Warning,
                UpdateOutcome.Refused => LogLevel.Error,
                _ => LogLevel.Information,
            };
            _logger.Log(level, "Update check: {Outcome} — {Message}", outcome, message);
        }

        try
        {
            UpdateStatusFile.Write(_paths, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not write the update status file: {Reason}", ex.Message);
        }
        return result;
    }

    private void DeletePackage(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not delete {Package}: {Reason}", path, ex.Message);
        }
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex("^[0-9A-F]{40}$")]
    private static partial Regex ThumbprintPattern();
}
