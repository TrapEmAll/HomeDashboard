using HomeDashboard.Api;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class TotpTests
{
    // RFC 6238, section B: ASCII secret "12345678901234567890", SHA1, 30-second steps.
    private const string RfcSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    public void Verify_accepts_rfc_6238_sha1_vectors(long unixTime, string code)
    {
        Assert.True(Totp.Verify(RfcSecret, code, DateTimeOffset.FromUnixTimeSeconds(unixTime)));
    }

    [Fact]
    public void Verify_accepts_adjacent_window_and_rejects_wrong_codes()
    {
        // Code generated for the previous step must still verify (clock skew window).
        Assert.True(Totp.Verify(RfcSecret, "287082", DateTimeOffset.FromUnixTimeSeconds(89)));

        Assert.False(Totp.Verify(RfcSecret, "000000", DateTimeOffset.FromUnixTimeSeconds(59)));
        Assert.False(Totp.Verify(RfcSecret, "28708", DateTimeOffset.FromUnixTimeSeconds(59)));
        Assert.False(Totp.Verify(RfcSecret, null, DateTimeOffset.FromUnixTimeSeconds(59)));
        Assert.False(Totp.Verify(null, "287082"));
        Assert.False(Totp.Verify("!!!", "287082"));
    }

    [Fact]
    public void Generated_secrets_round_trip()
    {
        var secret = Totp.GenerateSecret();
        var code = Totp.ComputeCode(secret, DateTimeOffset.UtcNow);

        Assert.NotEmpty(secret);
        Assert.True(Totp.Verify(secret, code));
    }

    [Fact]
    public void IsTotpValid_requires_code_only_when_secret_configured()
    {
        var without = new ApiKeyValidator(Options.Create(new DashboardSecurityOptions()));
        Assert.True(without.IsTotpValid(null));

        var with = new ApiKeyValidator(Options.Create(new DashboardSecurityOptions { TotpSecret = RfcSecret }));
        Assert.True(with.IsTotpValid(Totp.ComputeCode(RfcSecret, DateTimeOffset.UtcNow)));
        Assert.False(with.IsTotpValid(null));
        Assert.False(with.IsTotpValid("000000"));
    }
}
