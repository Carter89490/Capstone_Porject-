using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Client;

/// <summary>
/// The client's API key on disk: DPAPI-encrypted (machine scope), readable only by SYSTEM,
/// Administrators and the account running the client. Windows only. See docs/client-spec.md,
/// "Enrollment and the API key".
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class CredentialStore
{
    public static string? Read(string path)
    {
        return File.Exists(path)
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.LocalMachine))
            : null;
    }

    public static void Write(string path, string apiKey)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey), null, DataProtectionScope.LocalMachine));

        // Only SYSTEM, Administrators and this account; nothing inherited from the folder.
        // (As a service the account is SYSTEM; run from the IDE it's the signed-in user.)
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier[] allowed =
        [
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            WindowsIdentity.GetCurrent().User!,
        ];
        foreach (var sid in allowed.Distinct())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }
}
