using System.Security.Cryptography;

namespace Server.Security;

/// <summary>A freshly issued credential: what the server stores, plus the one-time plain text.</summary>
internal sealed record IssuedCredential(string Id, byte[] Salt, byte[] Hash, string Text);

/// <summary>
/// API keys (<c>fgk_</c>) and enrollment tokens (<c>fge_</c>): <c>prefix_&lt;16 hex id&gt;_&lt;64 hex secret&gt;</c>.
/// The server keeps only the id, a salt and SHA-256(salt || secret). See docs/api-contract.md.
/// </summary>
internal static class Credentials
{
    public const string ApiKeyPrefix = "fgk";
    public const string EnrollmentTokenPrefix = "fge";

    public static IssuedCredential Issue(string prefix)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var secret = RandomNumberGenerator.GetBytes(32);
        var salt = RandomNumberGenerator.GetBytes(16);
        return new IssuedCredential(id, salt, Hash(salt, secret), $"{prefix}_{id}_{Convert.ToHexStringLower(secret)}");
    }

    /// <summary>Splits a credential into its id and secret, or returns false if it isn't well formed.</summary>
    public static bool TryParse(string? text, string prefix, out string id, out byte[] secret)
    {
        id = string.Empty;
        secret = [];
        var parts = text?.Trim().Split('_');
        if (parts is not { Length: 3 } || parts[0] != prefix || parts[1].Length != 16 || parts[2].Length != 64
            || !IsLowerHex(parts[1]) || !IsLowerHex(parts[2]))
        {
            return false;
        }

        id = parts[1];
        secret = Convert.FromHexString(parts[2]);
        return true;
    }

    public static bool Verify(byte[] secret, byte[] salt, byte[] expectedHash) =>
        CryptographicOperations.FixedTimeEquals(Hash(salt, secret), expectedHash);

    private static byte[] Hash(byte[] salt, byte[] secret) => SHA256.HashData([.. salt, .. secret]);

    private static bool IsLowerHex(string s) => s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
