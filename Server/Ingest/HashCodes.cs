using System.Text.RegularExpressions;

namespace Server.Ingest;

/// <summary>
/// The shared error codes stored in <c>hash</c> (docs/data-model.md). Keep identical to the
/// client's HashError.
/// </summary>
internal static partial class HashCodes
{
    public const string DirUnreadable = "DIR_UNREADABLE";
    public const string DirNotFound = "DIR_NOT_FOUND";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "LOCKED", "PERMISSION_DENIED", "NOT_FOUND", "UNREADABLE", DirUnreadable, DirNotFound,
    };

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    public static bool IsHash(string value) => Sha256Pattern().IsMatch(value);

    public static bool IsError(string value) => All.Contains(value);

    public static bool IsFolderError(string value) => value is DirUnreadable or DirNotFound;

    /// <summary>True if path is inside folder; both are normalized, so a prefix check is enough.</summary>
    public static bool IsUnder(string path, string folder)
    {
        var prefix = folder.EndsWith('/') ? folder : folder + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal);
    }
}
