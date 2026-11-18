using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Server.Configuration;

namespace Server.Security;

/// <summary>
/// The server's self-signed HTTPS certificate, created and reissued by the server itself so the
/// private key never leaves the machine. Clients pin the public key. See docs/server-spec.md,
/// "HTTPS certificate".
/// </summary>
internal static class ServerCertificate
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    public static X509Certificate2 Ensure(TlsSettings tls, string password, ILogger log)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Set FIM_CERT_PASSWORD to protect the server's private key");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(tls.PfxPath));
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        if (!File.Exists(tls.PfxPath))
        {
            using var key = RSA.Create(2048);
            var created = IssueAndSave(key, tls, password);
            log.LogInformation("Created server key and certificate for {Names}", string.Join(", ", tls.Names));
            LogPin(created, log);
            return created;
        }

        var cert = X509CertificateLoader.LoadPkcs12FromFile(tls.PfxPath, password, X509KeyStorageFlags.Exportable);
        var expiresSoon = cert.NotAfter.ToUniversalTime() < DateTime.UtcNow.AddDays(30);
        if (!SameNames(cert, tls.Names) || expiresSoon)
        {
            // Reissue with the SAME key: the pin in every client config stays valid
            File.Copy(tls.PfxPath, tls.PfxPath + ".bak", overwrite: true);
            using var key = cert.GetRSAPrivateKey() ?? throw new InvalidOperationException("server.pfx has no RSA private key");
            var reissued = IssueAndSave(key, tls, password);
            cert.Dispose();
            cert = reissued;
            log.LogInformation("Reissued server certificate for {Names} with the same key", string.Join(", ", tls.Names));
        }

        LogPin(cert, log);
        return cert;
    }

    /// <summary>What clients pin: lowercase hex SHA-256 of the public key, unchanged by reissues.</summary>
    public static string KeyPin(X509Certificate2 cert) =>
        Convert.ToHexStringLower(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));

    private static void LogPin(X509Certificate2 cert, ILogger log) =>
        log.LogInformation("Server key pin (serverKeySha256): {Pin}", KeyPin(cert));

    private static X509Certificate2 IssueAndSave(RSA key, TlsSettings tls, string password)
    {
        var request = new CertificateRequest("CN=" + tls.Names[0], key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in tls.Names)
        {
            if (IPAddress.TryParse(name, out var ip))
            {
                san.AddIpAddress(ip);
            }
            else
            {
                san.AddDnsName(name);
            }
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthenticationOid)], critical: false));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));

        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(tls.ValidYears));
        var pfx = created.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(tls.PfxPath, pfx);

        // The public part alone, for admins to trust in their browser
        var directory = Path.GetDirectoryName(Path.GetFullPath(tls.PfxPath))!;
        File.WriteAllBytes(Path.Combine(directory, "server.cer"), created.Export(X509ContentType.Cert));

        // Reload from the PFX bytes: a freshly created key is ephemeral, which Windows TLS can't use
        return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.Exportable);
    }

    private static bool SameNames(X509Certificate2 cert, IReadOnlyList<string> names)
    {
        var ext = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (ext is null)
        {
            return false;
        }

        var current = ext.EnumerateDnsNames()
            .Concat(ext.EnumerateIPAddresses().Select(ip => ip.ToString()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = names.Select(n => IPAddress.TryParse(n, out var ip) ? ip.ToString() : n)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return current.SetEquals(wanted);
    }
}
