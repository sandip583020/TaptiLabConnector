using System.Text;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Tests;

public sealed class ConnectorSettingsStoreTests : IDisposable
{
    private readonly TempRoot _temp = new();
    private readonly ConnectorSettingsStore _store;

    public ConnectorSettingsStoreTests()
    {
        _store = new ConnectorSettingsStore(_temp.Paths, new FakeSecretProtector());
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Settings_LoadWhenMissing_ReturnsDefaults()
    {
        var settings = _store.Load();

        settings.ServerAddress.Should().BeNull();
        settings.LabConnectorID.Should().BeNull();
        settings.CaptureOnly.Should().BeFalse();
        settings.CaptureMachines.Should().BeEmpty();
    }

    [Fact]
    public void Settings_SaveLoad_RoundTrip()
    {
        var settings = new ConnectorSettings
        {
            ServerAddress = "https://api.taptitechnology.com",
            HospitalCode = "city-hospital",
            LabConnectorID = Guid.NewGuid(),
            ConnectorName = "Main lab PC",
            CaptureOnly = true,
            CaptureMachines = new List<CaptureMachine>
            {
                new() { Name = "XN-550", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "192.168.1.20" },
                new() { Name = "XN-350", ConnectionType = "Serial", ComPort = "COM3", BaudRate = 9600, DataBits = 8, Parity = "None", StopBits = 1 },
            },
        };

        _store.Save(settings);
        // Saving again exercises the replace-existing path.
        _store.Save(settings);
        var loaded = _store.Load();

        loaded.Should().BeEquivalentTo(settings);
        Directory.GetFiles(_temp.Root, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void Settings_HttpRemoteRejected_LocalhostAllowed()
    {
        var remoteHttp = () => _store.Save(new ConnectorSettings { ServerAddress = "http://api.taptitechnology.com", HospitalCode = "demo" });
        remoteHttp.Should().Throw<ArgumentException>().WithMessage("*https://*");

        var trailingSlash = () => _store.Save(new ConnectorSettings { ServerAddress = "https://api.taptitechnology.com/", HospitalCode = "demo" });
        trailingSlash.Should().Throw<ArgumentException>();

        var badCode = () => _store.Save(new ConnectorSettings { ServerAddress = "https://api.taptitechnology.com", HospitalCode = "City Hospital" });
        badCode.Should().Throw<ArgumentException>().WithMessage("*Hospital code*");

        _store.Save(new ConnectorSettings { ServerAddress = "http://localhost:5181", HospitalCode = "default" });
        _store.Save(new ConnectorSettings { ServerAddress = "http://127.0.0.1:7181", HospitalCode = "default" });
        _store.Load().ServerAddress.Should().Be("http://127.0.0.1:7181");
    }

    [Fact]
    public void Key_StoredProtected_NotPlainOnDisk()
    {
        const string key = "lck_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCDE";
        _store.LoadKey().Should().BeNull();

        _store.SaveKey(key);

        var onDisk = File.ReadAllBytes(_temp.Paths.KeyPath);
        Encoding.UTF8.GetString(onDisk).Should().NotContain(key);
        _store.LoadKey().Should().Be(key);

        _store.ClearKey();
        _store.LoadKey().Should().BeNull();
        File.Exists(_temp.Paths.KeyPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("lck_short")]
    [InlineData("abc_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCDE")]
    [InlineData("lck_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCD+")]
    [InlineData("lck_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCDEF")]
    public void Key_BadFormat_Rejected(string key)
    {
        _store.Invoking(s => s.SaveKey(key)).Should().Throw<ArgumentException>().WithMessage("*lck_*");
        File.Exists(_temp.Paths.KeyPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("https://api.taptitechnology.com", null)]
    [InlineData("https://hms.example.com:8443/hms", null)]
    [InlineData("http://localhost:5181", null)]
    [InlineData("http://127.0.0.1", null)]
    [InlineData("http://api.taptitechnology.com", "https://")]
    [InlineData("ftp://api.taptitechnology.com", "https://")]
    [InlineData("https://api.taptitechnology.com/", "trailing")]
    [InlineData("https://api.taptitechnology.com?x=1", "trailing")]
    [InlineData("api.taptitechnology.com", "web address")]
    [InlineData("", "web address")]
    public void ValidateServerAddress_Rules(string address, string? expectedErrorFragment)
    {
        var error = ConnectorSettingsStore.ValidateServerAddress(address);

        if (expectedErrorFragment is null)
        {
            error.Should().BeNull();
        }
        else
        {
            error.Should().Contain(expectedErrorFragment);
        }
    }

    [Fact]
    public void Settings_LoadWithTamperedHttpAddress_Refused()
    {
        File.WriteAllText(_temp.Paths.SettingsPath, "{\"serverAddress\":\"http://evil.example.com\",\"hospitalCode\":\"demo\"}");

        _store.Invoking(s => s.Load()).Should().Throw<InvalidDataException>().WithMessage("*https://*");
    }

    public static TheoryData<CaptureMachine, string> BadCaptureMachines => new()
    {
        { new CaptureMachine { Name = "", ConnectionType = "Lan", ListenPort = 5000 }, "name" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Usb", ListenPort = 5000 }, "Lan or Serial" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Lan", ListenPort = null }, "port" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Lan", ListenPort = 80 }, "port" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Lan", ListenPort = 70000 }, "port" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Lan", ListenPort = 5000 }, "analyzer PC's IP address" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "192.168.1" }, "IPv4" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "fe80::1" }, "IPv4" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Serial", ComPort = "/dev/tty0", BaudRate = 9600 }, "COM" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Serial", ComPort = "COM3", BaudRate = null }, "baud" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Serial", ComPort = "COM3", BaudRate = 9600, DataBits = 9 }, "data bits" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Serial", ComPort = "COM3", BaudRate = 9600, Parity = "Maybe" }, "parity" },
        { new CaptureMachine { Name = "XN", ConnectionType = "Serial", ComPort = "COM3", BaudRate = 9600, StopBits = 3 }, "stop bits" },
    };

    [Theory]
    [MemberData(nameof(BadCaptureMachines))]
    public void Settings_BadCaptureMachine_Rejected(CaptureMachine machine, string expectedFragment)
    {
        var settings = new ConnectorSettings { CaptureOnly = true, CaptureMachines = new List<CaptureMachine> { machine } };

        _store.Invoking(s => s.Save(settings)).Should().Throw<ArgumentException>()
            .Which.Message.Should().ContainEquivalentOf(expectedFragment);
    }

    [Fact]
    public void Settings_DuplicateCapturePort_Rejected()
    {
        var settings = new ConnectorSettings
        {
            CaptureMachines = new List<CaptureMachine>
            {
                new() { Name = "A", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "192.168.1.20" },
                new() { Name = "B", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "192.168.1.21" },
            },
        };

        _store.Invoking(s => s.Save(settings)).Should().Throw<ArgumentException>().WithMessage("*5000*");
    }

    [Fact]
    public void Settings_DuplicateCaptureMachineNames_Rejected()
    {
        var settings = new ConnectorSettings
        {
            CaptureOnly = true,
            CaptureMachines =
            [
                new CaptureMachine { Name = "XN-550", ConnectionType = "Lan", ListenPort = 5000, AllowedPeerIP = "192.168.1.20" },
                new CaptureMachine { Name = "xn-550 ", ConnectionType = "Lan", ListenPort = 5001, AllowedPeerIP = "192.168.1.21" },
            ],
        };

        var act = () => _store.Save(settings);

        act.Should().Throw<ArgumentException>().WithMessage("*XN-550*more than once*");
    }

    [Fact]
    public void Settings_TraceEnabled_DefaultsTrueWhenMissingFromFile()
    {
        File.WriteAllText(_temp.Paths.SettingsPath, "{ \"captureOnly\": false }");

        _store.Load().TraceEnabled.Should().BeTrue();
        new ConnectorSettings().TraceEnabled.Should().BeTrue();
    }
}
