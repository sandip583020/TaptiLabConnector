using System.Text;
using Tapti.LabConnector.Service.Sessions;

namespace Tapti.LabConnector.Tests;

public sealed class CaptureSinkTests : IDisposable
{
    private static readonly DateTime Received = new(2026, 11, 30, 4, 30, 5, 123);
    private readonly TempRoot _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string Raw => string.Join("\r", AstmTestFrames.CbcRecords);

    [Fact]
    public async Task Capture_WritesFileWithMessage()
    {
        var sink = new CaptureSink(_temp.Paths, "XN-550");

        await sink.StoreAsync(Guid.NewGuid(), Raw, Received, CancellationToken.None);

        var path = Path.Combine(_temp.Paths.CaptureDirectory, "20261130", "043005_123_XN-550.astm");
        File.Exists(path).Should().BeTrue();
        var bytes = File.ReadAllBytes(path);
        bytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "UTF-8 without a byte-order mark");
        var text = Encoding.UTF8.GetString(bytes);
        text.Split("\r\n").Should().HaveCount(AstmTestFrames.CbcRecords.Length, "one record per line, CRLF separated");
        text.Should().StartWith("H|\\^&|||XN-550").And.Contain("R|1|^^^^WBC^1|7.80|10*3/uL").And.EndWith("L|1|N");
        text.Should().NotContain("Jim").And.NotContain("Brown").And.NotContain("WEST", "patient names never reach disk unmasked");
        Directory.GetFiles(Path.GetDirectoryName(path)!).Should().ContainSingle("no temporary file is left behind");
    }

    [Fact]
    public async Task Capture_SameMillisecond_SecondFileKept()
    {
        var sink = new CaptureSink(_temp.Paths, "XN-550");

        await sink.StoreAsync(Guid.NewGuid(), Raw, Received, CancellationToken.None);
        await sink.StoreAsync(Guid.NewGuid(), Raw + "\rL|2|N", Received, CancellationToken.None);

        Directory.GetFiles(Path.Combine(_temp.Paths.CaptureDirectory, "20261130"), "*.astm").Should().HaveCount(2);
    }

    [Fact]
    public async Task Capture_MachineNameWithInvalidCharacters_SafeFileName()
    {
        var sink = new CaptureSink(_temp.Paths, "XN/550:Main*");

        await sink.StoreAsync(Guid.NewGuid(), Raw, Received, CancellationToken.None);

        var files = Directory.GetFiles(Path.Combine(_temp.Paths.CaptureDirectory, "20261130"));
        files.Should().ContainSingle().Which.Should().EndWith("043005_123_XN_550_Main_.astm");
    }

    [Fact]
    public async Task Capture_SameContentTwiceSameDay_OneFileSecondReportsDuplicate()
    {
        var sink = new CaptureSink(_temp.Paths, "XN-550");

        (await sink.StoreAsync(Guid.NewGuid(), Raw, Received, CancellationToken.None)).Should().BeTrue();
        (await sink.StoreAsync(Guid.NewGuid(), Raw, Received.AddMinutes(1), CancellationToken.None)).Should().BeFalse();

        Directory.GetFiles(Path.Combine(_temp.Paths.CaptureDirectory, "20261130"), "*.astm").Should().ContainSingle();
    }

    [Fact]
    public async Task Capture_DuplicateCheckSurvivesRestart()
    {
        await new CaptureSink(_temp.Paths, "XN-550").StoreAsync(Guid.NewGuid(), Raw, Received, CancellationToken.None);

        var afterRestart = new CaptureSink(_temp.Paths, "XN-550");
        (await afterRestart.StoreAsync(Guid.NewGuid(), Raw, Received.AddHours(1), CancellationToken.None)).Should().BeFalse();

        Directory.GetFiles(Path.Combine(_temp.Paths.CaptureDirectory, "20261130"), "*.astm").Should().ContainSingle();
    }
}
