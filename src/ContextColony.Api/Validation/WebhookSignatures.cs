using System.Security.Cryptography;
using System.Text;

namespace ContextColony.Api.Validation;

/// <summary>
/// Webhook authenticity checks. All comparisons are constant-time (<see cref="CryptographicOperations.FixedTimeEquals"/>)
/// so an attacker cannot recover the secret byte-by-byte from response timing.
/// </summary>
public static class WebhookSignatures
{
    /// <summary>GitHub: <c>X-Hub-Signature-256: sha256=&lt;hex HMAC-SHA256(secret, raw body)&gt;</c>.</summary>
    public static bool VerifyGitHub(string secret, ReadOnlySpan<byte> body, string? signatureHeader)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(signatureHeader)) return false;
        const string prefix = "sha256=";
        var header = signatureHeader.Trim();
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        byte[] provided;
        try { provided = Convert.FromHexString(header[prefix.Length..]); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    public static string ComputeGitHubSignature(string secret, ReadOnlySpan<byte> body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>Shared-secret comparison (generic <c>X-Colony-Secret</c> header, Azure DevOps basic-auth password or <c>?secret=</c>).</summary>
    public static bool SecretEquals(string secret, string? provided)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(provided)) return false;
        // Hash both sides first so lengths are equal and the comparison is constant-time regardless of input length.
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Extracts the password from an <c>Authorization: Basic base64(user:password)</c> header.</summary>
    public static string? BasicAuthPassword(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader) || !authorizationHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorizationHeader[6..].Trim()));
            var idx = decoded.IndexOf(':');
            return idx < 0 ? null : decoded[(idx + 1)..];
        }
        catch (FormatException) { return null; }
    }

    /// <summary>New random webhook secret (32 bytes, URL-safe base64).</summary>
    public static string GenerateSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
