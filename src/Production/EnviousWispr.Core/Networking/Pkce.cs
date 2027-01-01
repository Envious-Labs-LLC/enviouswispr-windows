using System.Security.Cryptography;
using System.Text;

namespace EnviousWispr.Core.Networking;

/// <summary>The values a browser sign-in makes up: PKCE (RFC 7636), state, and their base64url form.</summary>
public static class Pkce
{
    public static string CreateCodeVerifier() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string CreateCodeChallenge(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    public static string CreateRandomToken() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        var base64 = Convert.ToBase64String(data);
        return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static byte[] Base64UrlDecode(string input)
    {
        ArgumentException.ThrowIfNullOrEmpty(input);
        var normalized = input.Replace('-', '+').Replace('_', '/');
        var remainder = normalized.Length % 4;
        if (remainder == 1)
        {
            throw new FormatException("Invalid Base64Url string length.");
        }

        if (remainder > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - remainder), '=');
        }

        return Convert.FromBase64String(normalized);
    }
}
