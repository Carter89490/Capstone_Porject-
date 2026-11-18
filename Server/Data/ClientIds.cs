using System.Text;
using System.Text.RegularExpressions;

namespace Server.Data;

/// <summary>Client IDs become file names, so they are locked down. See docs/server-spec.md, "Client IDs".</summary>
internal static partial class ClientIds
{
    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex ValidPattern();

    public static bool IsValid(string? clientId) =>
        clientId is not null && clientId is not "." and not ".." && ValidPattern().IsMatch(clientId);

    /// <summary>
    /// Lowercase; anything outside [a-z0-9._-] becomes "-"; runs of "-" collapse; "-" and "." trimmed
    /// at both ends; cut to 64; "client" if empty; "-2", "-3", ... until it isn't taken.
    /// </summary>
    public static string FromDisplayName(string displayName, IReadOnlySet<string> taken)
    {
        var sb = new StringBuilder();
        foreach (var c in displayName.ToLowerInvariant())
        {
            var keep = c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-';
            var next = keep ? c : '-';
            if (next == '-' && sb.Length > 0 && sb[^1] == '-')
            {
                continue;
            }

            sb.Append(next);
        }

        var id = sb.ToString().Trim('-', '.');
        if (id.Length > 64)
        {
            id = id[..64].Trim('-', '.');
        }

        if (id.Length == 0)
        {
            id = "client";
        }

        var candidate = id;
        for (var n = 2; taken.Contains(candidate); n++)
        {
            var suffix = "-" + n;
            candidate = id[..Math.Min(id.Length, 64 - suffix.Length)] + suffix;
        }

        return candidate;
    }
}
