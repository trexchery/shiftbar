// A login that a provider's CLI renewed is single-use: the old one is spent the moment the new one is made. So the
// only copy is never deleted, overwritten or shared: a store that cannot be written, a window that was closed, a
// second window, a switch to an account that is open.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public sealed class KeptLoginTests : IDisposable
{
    private readonly TestHome _home = new(Platform.Windows);
    private readonly IDisposable _use;
    private bool _full;

    public KeptLoginTests()
    {
        _use = Sys.Use(_home.World);
        _home.Codex.Managed(1, "a@example.com", "acct-a").Managed(2, "b@example.com", "acct-b").Live("a@example.com", "acct-a");
        _home.Grok.Managed(1, "a@example.com", "user-a").Managed(2, "b@example.com", "user-b").Live("a@example.com", "user-a");
        var seal = _home.World.Crypt;
        _home.World.Crypt = (bytes, protect) => protect && _full ? throw new IOException("There is not enough space on the disk") : seal(bytes, protect);
        foreach (var name in new[] { "codex", "grok" }) _home.Processes.Found[name] = name;
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private (int Code, JsonObject Out) Run(string provider, params string[] argv) =>
        Kit.Run(_home, provider == "codex" ? Codex.Main : Grok.Main, argv);

    private string File_(string provider) => _home.Store("providers", provider, "homes", "2", "auth.json");
    private string Pid(string provider) => _home.Store("providers", provider, "homes", "2", ".pid");
    private static string Stored(string provider) =>
        provider == "codex" ? PyJson.Dumps(Codex.UnsealAuth(2)) : PyJson.Dumps(Grok.Unseal(2).Record);

    private static string Renewed(string provider)
    {
        if (provider == "codex")
        {
            var auth = CodexRig.Auth("b@example.com", "acct-b");
            auth["tokens"]!["refresh_token"] = "renewed";
            return PyJson.Dumps(auth);
        }
        var login = GrokRig.Login("b@example.com", "user-b");
        login["refresh_token"] = "renewed";
        return PyJson.Dumps(new JsonObject { [GrokRig.Scope] = login });
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("grok")]
    public void ARenewedLoginThatCannotBeStoredStaysUntilItCan(string provider)
    {
        _home.Processes.Answer = _ =>
        {
            File.WriteAllText(File_(provider), Renewed(provider));
            _full = true;
            return new ProcessOutcome(0, "", "");
        };
        Assert.Equal(0, Run(provider, "run", "2").Code);
        Assert.Contains("renewed", File.ReadAllText(File_(provider)));
        Assert.Contains("account 2 could not be stored yet", _home.Stderr);
        Run(provider, "list"); // the sweep cannot store it either
        Assert.Contains("renewed", File.ReadAllText(File_(provider)));
        var (code, said) = Run(provider, "run", "2"); // and another window must not begin with the spent one
        Assert.Equal((1, true), (code, Kit.ErrorMessage(said).Contains("could not be stored yet")));
        Assert.Contains("renewed", File.ReadAllText(File_(provider)));

        _full = false;
        Run(provider, "list");
        Assert.False(File.Exists(File_(provider)));
        Assert.Contains("renewed", Stored(provider));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("grok")]
    public void AWindowThatWasClosedLeavesItsLoginToTheNextOne(string provider)
    {
        _home.Write(File_(provider), Renewed(provider)); // closed: nothing ran after the CLI
        _home.Write(Pid(provider), "999999999");
        var began = "";
        _home.Processes.Answer = _ =>
        {
            began = File.ReadAllText(File_(provider));
            return new ProcessOutcome(0, "", "");
        };
        Assert.Equal(0, Run(provider, "run", "2").Code);
        Assert.Contains("renewed", began);
        Assert.Contains("renewed", Stored(provider));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("grok")]
    public void AnAccountOpenInAWindowIsNeitherOpenedTwiceNorSwitchedTo(string provider)
    {
        (int Code, JsonObject Out) again = default, over = default;
        _home.Processes.Answer = spec =>
        {
            if (spec.Args.Contains("models")) return new ProcessOutcome(0, "", "");
            File.WriteAllText(File_(provider), Renewed(provider));
            again = Run(provider, "run", "2");
            over = Run(provider, "switch", "2");
            Assert.Contains("renewed", File.ReadAllText(File_(provider)));
            _home.ClearOutput();
            return new ProcessOutcome(0, "", "");
        };
        Assert.Equal(0, Run(provider, "run", "2").Code);
        Assert.Equal((1, "account 2 is already open in another window"), (again.Code, Kit.ErrorMessage(again.Out)));
        Assert.Equal((1, "account 2 is open in a window of its own; close that window first"), (over.Code, Kit.ErrorMessage(over.Out)));
        Assert.Contains("renewed", Stored(provider));
        Assert.Equal(0, Run(provider, "switch", "2").Code); // closed now
        Assert.Contains("renewed", File.ReadAllText(_home.In($".{provider}", "auth.json")));
    }

    /// <summary>A login without an ID token names nobody: in this account's home it is this account's, unless its number says otherwise.</summary>
    [Theory]
    [InlineData("\"acct-b\"", true)]
    [InlineData("null", true)]
    [InlineData("\"acct-z\"", false)]
    public void ARenewedCodexLoginWithoutAnIdTokenIsKept(string account, bool kept)
    {
        _home.Write(File_("codex"), "{\"tokens\": {\"access_token\": \"renewed\", \"account_id\": " + account + "}}");
        Run("codex", "list");
        Assert.False(File.Exists(File_("codex")));
        Assert.Equal(kept, Stored("codex").Contains("renewed"));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("grok")]
    public void AnotherAccountsLoginOrNoneIsNotStoredAndNotKept(string provider)
    {
        foreach (var text in new[] { Renewed(provider).Replace("acct-b", "acct-z").Replace("user-b", "user-z"), "{\"cut", "{}" })
        {
            _home.Write(File_(provider), text);
            Run(provider, "list");
            Assert.False(File.Exists(File_(provider)));
            Assert.DoesNotContain("renewed", Stored(provider));
        }
    }

    [Fact]
    public void AStoreInUseByAnotherProgramIsNotChanged()
    {
        var before = _home.Read(_home.Store("providers", "codex", "accounts.json"));
        using (var held = new FileLock(_home.Store("providers", "codex", ".lock")).Enter())
            foreach (var argv in new[] { new[] { "add-current" }, ["switch", "2"], ["remove", "2"], ["run", "2"] })
            {
                var (code, said) = Run("codex", argv);
                Assert.Equal((1, "LockError"), (code, Kit.At(said, "error", "type").Str()));
            }
        Assert.Equal(before, _home.Read(_home.Store("providers", "codex", "accounts.json")));
        Assert.Equal(0, Run("codex", "remove", "2").Code);
    }

    [Fact]
    public void ALoginThatCodexIsJustWritingIsWaitedFor()
    {
        var path = _home.In(".codex", "auth.json");
        var whole = File.ReadAllText(path);
        File.WriteAllText(path, whole[..40]);
        _home.World.Clock = new Finishing(_home.Clock, () => File.WriteAllText(path, whole.Replace("codex-rt-a@example.com", "renewed")));
        Assert.Equal(0, Run("codex", "switch", "2").Code);
        Assert.Contains("renewed", PyJson.Dumps(Codex.UnsealAuth(1)));
    }

    private sealed class Finishing(IClock inner, Action finish) : IClock
    {
        public double Time() => inner.Time();
        public double Monotonic() => inner.Monotonic();
        public void Sleep(double seconds, CancellationToken cancel)
        {
            finish();
            inner.Sleep(seconds, cancel);
        }
    }
}
