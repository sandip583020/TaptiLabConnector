using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Core.Storage;
using Tapti.LabConnector.Updater;

namespace Tapti.LabConnector.Tests;

/// <summary>
/// The auto-updater's decisions. msiexec is reached only for a newer version whose package matches the
/// offered SHA-256 AND carries a valid Authenticode signature by a publisher PINNED INTO THE UPDATER (the
/// server's thumbprint is only a hint that must also match when sent), downloaded into a folder only SYSTEM
/// and Administrators can write, and held open (no write / delete) from the hash check until msiexec exits.
/// </summary>
public sealed class UpdateRunnerTests : IDisposable
{
    private const string Thumbprint = "A1B2C3D4E5F60718293A4B5C6D7E8F9012345678";
    private const string OtherThumbprint = "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF";
    private static readonly byte[] PackageBytes = "fake msi package"u8.ToArray();
    private static readonly string PackageSha = Convert.ToHexString(SHA256.HashData(PackageBytes)).ToLowerInvariant();

    private readonly TempRoot _root = new();
    private readonly FakeUpdateApi _api = new();
    private readonly FakeSignatureVerifier _signature = new();
    private readonly FakeProcessRunner _process = new();
    private readonly FakeFolderGuard _folder = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));

    public void Dispose() => _root.Dispose();

    private sealed class FakeUpdateApi : IConnectorUpdateApi
    {
        public CloudCallResult<ConnectorUpdateInfo> Offer { get; set; } = new(CloudCallKind.Ok, new ConnectorUpdateInfo(null, null, null, null), null);

        public byte[] Package { get; set; } = PackageBytes;

        public int OfferCalls { get; private set; }

        public int Downloads { get; private set; }

        public Task<CloudCallResult<ConnectorUpdateInfo>> GetUpdateAsync(CancellationToken ct = default)
        {
            OfferCalls++;
            return Task.FromResult(Offer);
        }

        public async Task<CloudCallResult<long>> DownloadUpdatePackageAsync(string destinationPath, long maxBytes, CancellationToken ct = default)
        {
            Downloads++;
            await File.WriteAllBytesAsync(destinationPath, Package, ct);
            return new CloudCallResult<long>(CloudCallKind.Ok, Package.Length, null);
        }
    }

    private sealed class FakeSignatureVerifier : IPackageSignatureVerifier
    {
        public PackageSignature Result { get; set; } = new(true, Thumbprint, null);

        public int Calls { get; private set; }

        public string? VerifiedFile { get; private set; }

        public PackageSignature Verify(FileStream package)
        {
            Calls++;
            VerifiedFile = package.Name;
            return Result;
        }
    }

    private sealed class FakeFolderGuard : IUpdateFolderGuard
    {
        public string? Problem { get; set; }

        public string? SecuredFolder { get; private set; }

        public string? Secure(string folder)
        {
            Directory.CreateDirectory(folder);
            SecuredFolder = folder;
            return Problem;
        }
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public int ExitCode { get; set; }

        public List<(string File, string Arguments)> Runs { get; } = new();

        public Action? DuringRun { get; set; }

        public Task<int> RunAsync(string fileName, string arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            Runs.Add((fileName, arguments));
            DuringRun?.Invoke();
            return Task.FromResult(ExitCode);
        }
    }

    private UpdateRunner Runner(string installed = "1.0.0", params string[] pinned) =>
        new(_api, _signature, _process, _folder, _root.Paths, () => installed,
            PinnedPublishers.Parse(pinned.Length == 0 ? Thumbprint : string.Join(';', pinned)), _time, NullLogger<UpdateRunner>.Instance);

    private UpdateRunner UnpinnedRunner() =>
        new(_api, _signature, _process, _folder, _root.Paths, () => "1.0.0", PinnedPublishers.Parse(null), _time, NullLogger<UpdateRunner>.Instance);

    private void Offer(string? version = "1.1.0", string? sha = null, string? thumbprint = Thumbprint) =>
        _api.Offer = new(CloudCallKind.Ok, new ConnectorUpdateInfo(version, "LabConnector/Update/Package", sha ?? PackageSha, thumbprint), null);

    private string Msi(string version) => Path.Combine(_root.Paths.UpdatesDirectory, $"TaptiLabConnector-Setup-{version}.msi");

    private UpdateResult Recorded() => UpdateStatusFile.Read(_root.Paths)!;

    [Fact]
    public async Task NoOffer_RecordsNoUpdateOffered_NoDownload()
    {
        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.NoUpdateOffered);
        _api.Downloads.Should().Be(0);
        Recorded().Outcome.Should().Be(UpdateOutcome.NoUpdateOffered);
        Recorded().InstalledVersion.Should().Be("1.0.0");
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.0.0", "1.2.0")]
    [InlineData("1.9.0", "1.10.0")]
    public async Task OfferNotNewer_UpToDate(string offered, string installed)
    {
        Offer(offered);

        var result = await Runner(installed).RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.UpToDate);
        _api.Downloads.Should().Be(0);
        _process.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task NewerSignedMatchingPackage_RunsMsiexecQuietWithLog_RecordsInstalled()
    {
        Offer("1.1.0");

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Installed);
        result.OfferedVersion.Should().Be("1.1.0");
        _folder.SecuredFolder.Should().Be(_root.Paths.UpdatesDirectory);
        _signature.VerifiedFile.Should().Be(Msi("1.1.0"));
        var (file, arguments) = _process.Runs.Should().ContainSingle().Subject;
        file.Should().EndWith("msiexec.exe");
        arguments.Should().Be($"/i \"{Msi("1.1.0")}\" /qn /norestart /l*v \"{Path.Combine(_root.Paths.UpdatesDirectory, "install-1.1.0.log")}\"");
        Recorded().Outcome.Should().Be(UpdateOutcome.Installed);
        Recorded().CheckedAt.Should().Be(_time.GetLocalNow().DateTime);
    }

    [Fact]
    public async Task PackageHeldOpenAgainstWriteAndDeleteUntilMsiexecExits()
    {
        Offer("1.1.0");
        Exception? writeAttempt = null, deleteAttempt = null;
        _process.DuringRun = () =>
        {
            writeAttempt = Record.Exception(() => { using var _ = new FileStream(Msi("1.1.0"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
            deleteAttempt = Record.Exception(() => File.Delete(Msi("1.1.0")));
        };

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Installed);
        writeAttempt.Should().BeAssignableTo<IOException>("another process must not be able to swap the verified package");
        deleteAttempt.Should().BeAssignableTo<IOException>();
        File.Exists(Msi("1.1.0")).Should().BeFalse("removed after a successful install");
    }

    [Fact]
    public async Task Msiexec3010_InstalledRestartNeeded()
    {
        Offer("1.1.0");
        _process.ExitCode = 3010;

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Installed);
        result.Message.Should().Contain("restart");
    }

    [Fact]
    public async Task MsiexecFails_RecordsFailedWithExitCode()
    {
        Offer("1.1.0");
        _process.ExitCode = 1603;

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Failed);
        result.Message.Should().Contain("1603");
    }

    [Fact]
    public async Task HashMismatch_Refused_NoSignatureCheckNoInstall_PackageDeleted()
    {
        Offer("1.1.0", sha: new string('0', 64));

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused);
        _signature.Calls.Should().Be(0);
        _process.Runs.Should().BeEmpty();
        Directory.GetFiles(_root.Paths.UpdatesDirectory, "*.msi").Should().BeEmpty();
    }

    [Fact]
    public async Task Updater_WrongSigner_Refused()
    {
        Offer("1.1.0");
        _signature.Result = new PackageSignature(true, OtherThumbprint, null);

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused);
        result.Message.Should().Contain("publisher");
        _process.Runs.Should().BeEmpty();
        Directory.GetFiles(_root.Paths.UpdatesDirectory, "*.msi").Should().BeEmpty();
    }

    [Fact]
    public async Task PinnedMismatch_RefusedEvenWhenServerThumbprintMatchesSigner()
    {
        // A compromised server names the attacker's certificate and serves a package signed with it.
        Offer("1.1.0", thumbprint: OtherThumbprint);
        _signature.Result = new PackageSignature(true, OtherThumbprint, null);

        var result = await Runner("1.0.0", Thumbprint).RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused);
        _process.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task ServerThumbprintAbsent_SignerPinned_Installs()
    {
        Offer("1.1.0", thumbprint: null);
        _api.Offer = new(CloudCallKind.Ok, new ConnectorUpdateInfo("1.1.0", "LabConnector/Update/Package", PackageSha, null), null);

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Installed);
    }

    [Fact]
    public async Task ServerThumbprintDiffersFromPinnedSigner_Refused()
    {
        Offer("1.1.0", thumbprint: OtherThumbprint);

        var result = await Runner("1.0.0", Thumbprint, OtherThumbprint).RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused, "when the server names a publisher, the signer must be that one too");
        _process.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task ServerThumbprintMalformed_Refused_NoDownload()
    {
        Offer("1.1.0", thumbprint: "not-a-thumbprint");

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused);
        _api.Downloads.Should().Be(0);
    }

    [Fact]
    public async Task NoPinnedPublisher_UpdatesDisabled_NoHmsCall()
    {
        Offer("1.1.0");

        var result = await UnpinnedRunner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Disabled);
        result.Message.Should().Be(UpdateRunner.UnsignedBuildMessage);
        _api.OfferCalls.Should().Be(0);
        _process.Runs.Should().BeEmpty();
        Recorded().Outcome.Should().Be(UpdateOutcome.Disabled);
    }

    [Fact]
    public async Task UpdatesFolderCannotBeSecured_Refused_NoDownload()
    {
        Offer("1.1.0");
        _folder.Problem = "The updates folder could not be protected.";

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused);
        result.Message.Should().Contain("could not be protected");
        _api.Downloads.Should().Be(0);
    }

    [Fact]
    public async Task Unsigned_Refused()
    {
        Offer("1.1.0");
        _signature.Result = new PackageSignature(false, null, "The package is not signed.");

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Refused);
        _process.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task HmsUnreachable_RecordsFailed()
    {
        _api.Offer = new(CloudCallKind.Network, null, "Cannot reach api.example.com.");

        var result = await Runner().RunAsync();

        result.Outcome.Should().Be(UpdateOutcome.Failed);
        result.Message.Should().Contain("Cannot reach");
    }
}
