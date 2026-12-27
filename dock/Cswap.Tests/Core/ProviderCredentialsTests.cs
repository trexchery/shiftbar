// tests/test_provider_macos_credentials.py: every Keychain operation in memory. (Its last test, the
// providers' remove keeping the roster when the cleanup fails, belongs to the provider builders.)
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class ProviderCredentialsTests
{
    private const string Secret = "SYNTHETIC-PROVIDER-SECRET";

    private static TestHome Mac() => new(Platform.MacOS);

    private static void Atomic(string path, string text)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, true);
    }

    private static string Read(string path) => ProviderCredentials.Read(path, Atomic);
    private static void Write(string path, string text) => ProviderCredentials.Write(path, text, Atomic);

    [Fact]
    public void LargePayloadStaysInKeychainNotReferenceFiles()
    {
        using var home = Mac();
        var path = home.In("creds", "1.enc");
        var payload = PyJson.Dumps(new JsonObject
        {
            ["access_token"] = string.Concat(Enumerable.Repeat(Secret, 1500)), ["refresh_token"] = Secret,
        });
        Write(path, payload);
        var raw = File.ReadAllText(path);
        Assert.StartsWith(ProviderCredentials.Prefix, raw);
        Assert.DoesNotContain(Secret, raw);
        Assert.DoesNotContain("access_token", raw);
        Assert.All(home.Keychain.Data.Values, v => Assert.True(v.Length <= ProviderCredentials.ChunkSize));
        Assert.Equal(payload, Read(path));
        Assert.Equal(ProviderCredentials.Service(path), ProviderCredentials.Service(home.In("creds") + "/../creds/1.enc"));
    }

    [Fact]
    public void LargeValuesAlwaysUseSecurityStdin()
    {
        using var home = Mac();
        home.World.Keychain = new SecurityToolKeychain();
        var store = new Dictionary<string, string>();
        home.Processes.Answer = spec =>
        {
            if (spec.Args[0] == "find-generic-password")
                return store.TryGetValue(spec.Args[^1], out var v) ? new(0, v + "\n", "") : new(44, "", "");
            Assert.Equal(["-i"], spec.Args);
            Assert.True(Encoding.UTF8.GetByteCount(spec.Input!) <= MacKeychain.SecurityStdinLineLimit);
            var tokens = PyCompat.ShlexSplit(spec.Input!);
            store[tokens[tokens.IndexOf("-s") + 1]] = Encoding.UTF8.GetString(Convert.FromHexString(tokens[tokens.IndexOf("-X") + 1]));
            return new(0, "", "");
        };
        var text = string.Concat(Enumerable.Repeat(Secret, 1000));
        Write(home.In("1.enc"), text);
        Assert.True(store.Count > 1);
        Assert.Equal(text, Read(home.In("1.enc")));
    }

    [Fact]
    public void ALongUsernameFailsBeforeTheArgvFallback()
    {
        using var home = Mac();
        home.World.Env["USER"] = string.Concat(Enumerable.Repeat("user", 2000));
        var error = Assert.Throws<ProviderCredentialsError>(() => Write(home.In("1.enc"), Secret));
        Assert.Contains("safe stdin limit", error.Message);
        Assert.False(File.Exists(home.In("1.enc")));
        Assert.Empty(home.Keychain.Data);
    }

    [Fact]
    public void AUsernameCannotInjectASecurityCommand()
    {
        using var home = Mac();
        home.World.Env["USER"] = "synthetic\nextra-command";
        var error = Assert.Throws<ProviderCredentialsError>(() => Write(home.In("1.enc"), Secret));
        Assert.Contains("metadata is invalid", error.Message);
        Assert.False(File.Exists(home.In("1.enc")));
        Assert.Empty(home.Keychain.Data);
    }

    [Fact]
    public void MigrationRemovesTheFileMaterialAfterAVerifiedWrite()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        var legacy = Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret));
        home.Write(path, legacy);
        Assert.Equal(Secret, Read(path));
        Assert.StartsWith(ProviderCredentials.Prefix, File.ReadAllText(path));
        Assert.DoesNotContain(legacy, File.ReadAllText(path));
    }

    [Fact]
    public void AWriteFailureRetainsTheLegacyFileAndReturnsNothing()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        var legacy = Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret));
        home.Write(path, legacy);
        home.Keychain.Fail = (op, _, _) => { if (op == "set") throw new KeychainError("denied " + Secret); };
        var error = Assert.Throws<ProviderCredentialsError>(() => Read(path));
        Assert.DoesNotContain(Secret, error.Message);
        Assert.Equal(legacy, File.ReadAllText(path));
    }

    [Fact]
    public void AMissingOrLockedKeychainNeverFallsBackToDisk()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        Write(path, Secret);
        var raw = File.ReadAllText(path);
        home.Keychain.Data.Clear();
        Assert.Contains("unreadable", Assert.Throws<ProviderCredentialsError>(() => Read(path)).Message);
        Assert.Equal(raw, File.ReadAllText(path));
        home.Keychain.Fail = (_, _, _) => throw new KeychainError("locked " + Secret);
        Assert.DoesNotContain(Secret, Assert.Throws<ProviderCredentialsError>(() => Read(path)).Message);
    }

    [Fact]
    public void AReferenceWriteFailurePreservesThePreviousGeneration()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        Write(path, Secret);
        var previous = File.ReadAllText(path);
        var error = Assert.Throws<ProviderCredentialsError>(() =>
            ProviderCredentials.Write(path, Secret + "new", (_, _) => throw new IOException("synthetic disk failure")));
        Assert.Contains("previous credentials were retained", error.Message);
        Assert.Equal(previous, File.ReadAllText(path));
        Assert.Equal(Secret, Read(path));
        Assert.Single(home.Keychain.Data);
    }

    [Fact]
    public void ARoundTripMismatchPreservesThePreviousReference()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        Write(path, Secret);
        var previous = File.ReadAllText(path);
        var old = home.Keychain.Data.Keys.ToHashSet();
        // The new generation reads back as something else.
        home.Keychain.Fail = (op, service, account) =>
        {
            if (op == "get" && !old.Contains((service, account))) home.Keychain.Data[(service, account)] = "synthetic mismatch";
        };
        var error = Assert.Throws<ProviderCredentialsError>(() => Write(path, Secret + "new"));
        Assert.Contains("verification failed", error.Message);
        Assert.Equal(previous, File.ReadAllText(path));
        home.Keychain.Fail = null;
        Assert.Equal(Secret, Read(path));
        Assert.Equal(old, home.Keychain.Data.Keys.ToHashSet());
    }

    [Fact]
    public void ReplacementAndRemovalDeleteOldGenerations()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        Write(path, Secret);
        var old = home.Keychain.Data.Keys.ToHashSet();
        Write(path, Secret + "new");
        Assert.Empty(old.Intersect(home.Keychain.Data.Keys));
        ProviderCredentials.Delete(path);
        Assert.False(File.Exists(path));
        Assert.Empty(home.Keychain.Data);
    }

    [Fact]
    public void ADeleteFailureKeepsTheReferenceForRetry()
    {
        using var home = Mac();
        var path = home.In("1.enc");
        Write(path, Secret);
        home.Keychain.Fail = (op, _, _) => { if (op == "delete") throw new KeychainError("denied " + Secret); };
        var error = Assert.Throws<ProviderCredentialsError>(() => ProviderCredentials.Delete(path));
        Assert.True(File.Exists(path));
        Assert.DoesNotContain(Secret, error.Message);
    }

    [Fact]
    public void AReferenceCannotRedirectReadsToAnotherPath()
    {
        using var home = Mac();
        Write(home.In("1.enc"), Secret);
        File.Copy(home.In("1.enc"), home.In("2.enc"));
        Assert.Throws<ProviderCredentialsError>(() => Read(home.In("2.enc")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ElsewhereTheFileHoldsTheSealedText(bool windows)
    {
        if (windows && !OperatingSystem.IsWindows()) return;
        using var home = new TestHome(windows ? Platform.Windows : Platform.Other);
        var path = home.In("1.enc");
        Write(path, Secret);
        Assert.Equal(Secret, Dpapi.Unseal(File.ReadAllText(path)));
        Assert.Equal(windows, File.ReadAllText(path).StartsWith(Dpapi.Prefix, StringComparison.Ordinal));
        Assert.Equal(Secret, Read(path));
        Assert.Empty(home.Keychain.Data);
    }
}
