using Client;

using Microsoft.Extensions.Logging.Abstractions;

using Server.Configuration;
using Server.Data;
using Server.Security;

using Tests.Client;

namespace Tests.Server;

public class ClientIdsTests
{
    [Theory]
    [InlineData("WS-ACCT-01", "ws-acct-01")]
    [InlineData("My PC!!  (lab)", "my-pc-lab")]
    [InlineData("...", "client")]
    [InlineData("-Front Desk-", "front-desk")]
    public void DerivesFromDisplayName(string displayName, string expected)
    {
        Assert.Equal(expected, ClientIds.FromDisplayName(displayName, new HashSet<string>()));
    }

    [Fact]
    public void AddsASuffixWhenTaken()
    {
        var taken = new HashSet<string> { "pc", "pc-2" };

        Assert.Equal("pc-3", ClientIds.FromDisplayName("PC", taken));
    }

    [Fact]
    public void LongNamesStayWithin64Characters()
    {
        var id = ClientIds.FromDisplayName(new string('x', 80), new HashSet<string> { new('x', 64) });

        Assert.Equal(64, id.Length);
        Assert.EndsWith("-2", id, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ws-acct-01", true)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    public void Validates(string id, bool valid) => Assert.Equal(valid, ClientIds.IsValid(id));
}

public class CredentialsTests
{
    [Fact]
    public void IssuedCredentialParsesAndVerifies()
    {
        var issued = Credentials.Issue(Credentials.ApiKeyPrefix);

        Assert.Matches("^fgk_[0-9a-f]{16}_[0-9a-f]{64}$", issued.Text);
        Assert.True(Credentials.TryParse(issued.Text, Credentials.ApiKeyPrefix, out var id, out var secret));
        Assert.Equal(issued.Id, id);
        Assert.True(Credentials.Verify(secret, issued.Salt, issued.Hash));
    }

    [Fact]
    public void WrongPrefixOrTamperedSecretFails()
    {
        var issued = Credentials.Issue(Credentials.ApiKeyPrefix);

        Assert.False(Credentials.TryParse(issued.Text, Credentials.EnrollmentTokenPrefix, out _, out _));
        var tampered = issued.Text[..^1] + (issued.Text[^1] == '0' ? '1' : '0');
        Assert.True(Credentials.TryParse(tampered, Credentials.ApiKeyPrefix, out _, out var secret));
        Assert.False(Credentials.Verify(secret, issued.Salt, issued.Hash));
    }
}

public class PasswordHasherTests
{
    [Fact]
    public void VerifiesTheRightPasswordOnly()
    {
        var stored = PasswordHasher.Hash("correct horse battery", iterations: 1000);

        Assert.StartsWith("pbkdf2-sha256$1000$", stored, StringComparison.Ordinal);
        Assert.True(PasswordHasher.Verify("correct horse battery", stored));
        Assert.False(PasswordHasher.Verify("wrong", stored));
        Assert.False(PasswordHasher.Verify("x", "not-a-hash"));
    }
}

public class ServerCertificateTests
{
    [Fact]
    public void CreatesThenReissuesWithTheSameKey()
    {
        using var temp = new TempDir();
        var pfx = Path.Combine(temp.Path, "tls", "server.pfx");

        using var first = ServerCertificate.Ensure(new TlsSettings(pfx, ["localhost"], 2), "pw", NullLogger.Instance);
        Assert.True(File.Exists(pfx));
        Assert.True(File.Exists(Path.Combine(temp.Path, "tls", "server.cer")));

        // New names: the certificate is reissued, but the public key (and so the pin) stays
        using var second = ServerCertificate.Ensure(new TlsSettings(pfx, ["localhost", "192.151.132.6"], 2), "pw", NullLogger.Instance);
        Assert.NotEqual(first.Thumbprint, second.Thumbprint);
        Assert.Equal(ServerCertificate.KeyPin(first), ServerCertificate.KeyPin(second));
        Assert.True(File.Exists(pfx + ".bak"));

        // The client's pin check accepts it, and rejects a different pin
        Assert.True(AgentApi.MatchesPin(second, ServerCertificate.KeyPin(first)));
        Assert.False(AgentApi.MatchesPin(second, new string('0', 64)));
    }
}

public class CredentialStoreTests
{
    [Fact]
    public void StoresTheKeyEncrypted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "agent.key");

        CredentialStore.Write(path, "fgk_secret");

        Assert.DoesNotContain("fgk_secret", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal("fgk_secret", CredentialStore.Read(path));
        Assert.Null(CredentialStore.Read(Path.Combine(temp.Path, "missing.key")));
    }
}
