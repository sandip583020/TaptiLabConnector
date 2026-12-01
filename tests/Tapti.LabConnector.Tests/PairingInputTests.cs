using Tapti.LabConnector.Core.Cloud;
using Tapti.LabConnector.Settings;

namespace Tapti.LabConnector.Tests;

public sealed class PairingInputTests
{
    [Fact]
    public void Parse_CleansServerHospitalAndCode()
    {
        var input = PairingInput.Parse("  https://api.example.com//  ", "  Demo-Hospital ", " abcd-ef12 ");

        input.IsValid.Should().BeTrue();
        input.ServerAddress.Should().Be("https://api.example.com");
        input.HospitalCode.Should().Be("demo-hospital");
        input.PairingCode.Should().Be("ABCDEF12");
    }

    [Theory]
    [InlineData("o1lI-2345", "01112345")]
    [InlineData("0111 2345", "01112345")]
    [InlineData("01112345", "01112345")]
    public void Parse_PairingCode_SameNormalizationAsHms(string typed, string expected)
    {
        PairingInput.Parse("https://api.example.com", "demo", typed).PairingCode.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ABC-123")]
    [InlineData("ABCD-EFGU")]
    [InlineData("ABCD-EFGH-1")]
    public void Parse_BadPairingCode_InlineReason(string typed)
    {
        var input = PairingInput.Parse("https://api.example.com", "demo", typed);

        input.IsValid.Should().BeFalse();
        input.PairingCodeError.Should().Contain("8 characters");
        input.ServerAddressError.Should().BeNull();
        input.HospitalCodeError.Should().BeNull();
    }

    [Fact]
    public void Parse_BadServerAndHospital_ReasonsFromSettingsStore()
    {
        var input = PairingInput.Parse("http://api.example.com", "demo hospital", "ABCD-EF12");

        input.IsValid.Should().BeFalse();
        input.ServerAddressError.Should().Contain("must start with https://");
        input.HospitalCodeError.Should().Contain("is not valid");
        input.PairingCodeError.Should().BeNull();
    }

    [Fact]
    public void Parse_LocalhostHttpAllowedForDevelopment()
    {
        PairingInput.Parse("http://localhost:7181/", "demo", "ABCD-EF12").ServerAddressError.Should().BeNull();
    }

    [Fact]
    public void PairOutcome_Texts()
    {
        PairOutcomeText.For(new CloudCallResult<PairResult>(CloudCallKind.Ok, new PairResult(Guid.NewGuid(), "Lab PC 1", "lck_x", "WaitingForApproval"), null), "https://api.example.com")
            .Should().Be("Paired as Lab PC 1. Ask the HMS admin to approve it in Lab Machine Connector; the Status tab shows when it is connected.");
        PairOutcomeText.For(new CloudCallResult<PairResult>(CloudCallKind.BadRequest, null, "The pairing code is wrong or has expired."), "https://api.example.com")
            .Should().Be("The pairing code is wrong or has expired.");
        PairOutcomeText.For(new CloudCallResult<PairResult>(CloudCallKind.Network, null, "Cannot reach api.example.com: ..."), "https://api.example.com")
            .Should().Be("Cannot reach https://api.example.com. Check the internet connection and the server address.");
        PairOutcomeText.For(new CloudCallResult<PairResult>(CloudCallKind.TooManyRequests, null, "Too many attempts"), "https://api.example.com")
            .Should().Contain("Too many attempts");
    }
}
