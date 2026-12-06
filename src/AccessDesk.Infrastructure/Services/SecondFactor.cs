using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// RFC 6238 time-based one-time passwords: HMAC-SHA1 over the time step, six digits, thirty
/// seconds. This is the algorithm every authenticator app implements, so the factor below is a
/// real factor rather than a placeholder.
/// </summary>
public static class Totp
{
    public const int StepSeconds = 30;
    public const int Digits = 6;

    public static string Compute(string base32Secret, DateTime utcNow, long stepOffset = 0)
    {
        var key = Base32.Decode(base32Secret);
        var counter = (long)(utcNow.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds / StepSeconds;
        return ComputeForCounter(key, counter + stepOffset);
    }

    public static long CurrentStep(DateTime utcNow) =>
        (long)(utcNow.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds / StepSeconds;

    private static string ComputeForCounter(byte[] key, long counter)
    {
        var counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(counterBytes);

        using var hmac = new HMACSHA1(key);
        var hash = hmac.ComputeHash(counterBytes);

        var offset = hash[^1] & 0x0F;
        var binary =
            ((hash[offset] & 0x7F) << 24) |
            ((hash[offset + 1] & 0xFF) << 16) |
            ((hash[offset + 2] & 0xFF) << 8) |
            (hash[offset + 3] & 0xFF);

        return (binary % 1_000_000).ToString("D6");
    }
}

/// <summary>RFC 4648 base32, the encoding authenticator keys use (no padding).</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(byte[] data)
    {
        var output = new StringBuilder();
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;

            while (bitsLeft >= 5)
            {
                output.Append(Alphabet[(buffer >> (bitsLeft - 5)) & 0x1F]);
                bitsLeft -= 5;
            }
        }

        if (bitsLeft > 0)
            output.Append(Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);

        return output.ToString();
    }

    public static byte[] Decode(string value)
    {
        var cleaned = value.Trim().Replace(" ", string.Empty).TrimEnd('=').ToUpperInvariant();
        var bytes = new List<byte>(cleaned.Length * 5 / 8);
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var c in cleaned)
        {
            var index = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (index < 0)
                throw new FormatException("The value is not valid base32.");

            buffer = (buffer << 5) | index;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                bytes.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }

        return bytes.ToArray();
    }
}

/// <summary>
/// TOTP over the authenticator key ASP.NET Core Identity stores for the user.
/// <para>
/// The accepted time step is recorded in shared state and consumed with a conditional write, so
/// the same code cannot be replayed - not even on a different instance, which is the usual hole
/// in a per-process replay cache.
/// </para>
/// </summary>
public sealed class TotpSecondFactorVerifier : ISecondFactorVerifier
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IDistributedStateStore _store;
    private readonly ILogger<TotpSecondFactorVerifier> _logger;

    public TotpSecondFactorVerifier(
        UserManager<ApplicationUser> userManager,
        IDistributedStateStore store,
        ILogger<TotpSecondFactorVerifier> logger)
    {
        _userManager = userManager;
        _store = store;
        _logger = logger;
    }

    public string Name => "Totp";

    public async Task<bool> VerifyAsync(ApplicationUser user, string code, CancellationToken ct = default)
    {
        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrWhiteSpace(key))
        {
            _logger.LogWarning("User {UserId} has no authenticator key", user.Id);
            return false;
        }

        var normalized = (code ?? string.Empty).Replace(" ", string.Empty);
        if (normalized.Length != Totp.Digits || !normalized.All(char.IsAsciiDigit))
            return false;

        var now = DateTime.UtcNow;
        long matchedStep = -1;

        // One step of clock drift either way, which is the RFC's recommendation.
        for (var offset = -1; offset <= 1; offset++)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(Totp.Compute(key, now, offset)),
                    Encoding.ASCII.GetBytes(normalized)))
            {
                matchedStep = Totp.CurrentStep(now) + offset;
                break;
            }
        }

        if (matchedStep < 0)
            return false;

        // A code is good once. The key holds the step it was accepted for, so a replay loses the
        // race wherever it is replayed from.
        var accepted = await _store.SetStringIfAbsentAsync(
            $"mfa:totp-step:{user.Id}:{matchedStep}", "used", TimeSpan.FromMinutes(5), ct);

        if (!accepted)
            _logger.LogWarning("TOTP code replay detected for user {UserId}", user.Id);

        return accepted;
    }
}

/// <summary>
/// A stand-in second factor for development and tests: it accepts one configured code.
/// <para>
/// It exists so the whole flow - challenge, redemption, session issuance, audit - is real code
/// that runs and is tested, while the factor itself is obviously not a factor. The container
/// refuses to construct it in Production.
/// </para>
/// </summary>
public sealed class MockSecondFactorVerifier : ISecondFactorVerifier
{
    private readonly MfaOptions _options;

    public MockSecondFactorVerifier(IOptions<MfaOptions> options) => _options = options.Value;

    public string Name => "Mock";

    public Task<bool> VerifyAsync(ApplicationUser user, string code, CancellationToken ct = default)
        => Task.FromResult(string.Equals(code, _options.MockCode, StringComparison.Ordinal));
}
