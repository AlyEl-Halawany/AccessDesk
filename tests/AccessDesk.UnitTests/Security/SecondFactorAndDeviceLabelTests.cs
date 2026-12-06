using AccessDesk.Infrastructure.Services;
using FluentAssertions;

namespace AccessDesk.UnitTests.Security;

/// <summary>
/// The pieces of the second factor and the session list that are pure functions, checked without
/// a host: the RFC 6238 code, the base32 encoding authenticator keys use, and the device label.
/// </summary>
public class SecondFactorAndDeviceLabelTests
{
    // RFC 6238 appendix B uses this secret; the expected values there are eight digits, so the
    // six-digit codes below are the same HMAC truncated to six.
    private const string RfcSecret = "12345678901234567890";

    private static readonly byte[] RfcSecretBytes = "12345678901234567890"u8.ToArray();

    [Fact]
    public void Base32_round_trips_the_bytes_an_authenticator_key_is_made_of()
    {
        var encoded = Base32.Encode(RfcSecretBytes);

        encoded.Should().Be("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        Base32.Decode(encoded).Should().Equal(RfcSecretBytes);
    }

    [Fact]
    public void Base32_accepts_the_padding_and_spacing_a_user_may_paste()
    {
        Base32.Decode("gezd gnbv gy3t qojq gezd gnbv gy3t qojq====")
            .Should().Equal(RfcSecretBytes);
    }

    [Fact]
    public void Totp_is_stable_within_a_step_and_changes_between_steps()
    {
        var secret = Base32.Encode(RfcSecretBytes);
        var now = new DateTime(2026, 12, 7, 12, 0, 5, DateTimeKind.Utc);

        var code = Totp.Compute(secret, now);

        code.Should().HaveLength(6);
        Totp.Compute(secret, now.AddSeconds(20)).Should().Be(code, "the same 30-second step");
        Totp.Compute(secret, now.AddSeconds(30)).Should().NotBe(code, "the next step");
        Totp.Compute(secret, now, stepOffset: 1).Should().Be(Totp.Compute(secret, now.AddSeconds(30)));
    }

    [Fact]
    public void Totp_matches_the_rfc_6238_vectors_at_six_digits()
    {
        var secret = Base32.Encode(RfcSecretBytes);

        // The RFC's SHA-1 column, truncated to six digits.
        Totp.Compute(secret, DateTime.UnixEpoch.AddSeconds(59)).Should().Be("287082");
        Totp.Compute(secret, DateTime.UnixEpoch.AddSeconds(1111111109)).Should().Be("081804");
        Totp.Compute(secret, DateTime.UnixEpoch.AddSeconds(1234567890)).Should().Be("005924");
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36", "Chrome on Windows")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1", "Safari on iPhone")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0", "Edge on macOS")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0", "Firefox on Linux")]
    [InlineData("curl/8.5.0", "API client")]
    public void DeviceLabel_names_the_browser_and_the_platform(string userAgent, string expected)
        => DeviceLabel.From(userAgent).Should().Be(expected);

    [Fact]
    public void DeviceLabel_is_null_when_there_is_no_user_agent()
    {
        DeviceLabel.From(null).Should().BeNull();
        DeviceLabel.From("   ").Should().BeNull();
    }
}
