// Making an operation fail where a test says, through the fences the World already has: every path the
// engine is about to use passes PathGuard, every Keychain call passes FakeKeychain.Fail.
namespace Cswap.Tests;

internal static class Faults
{
    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    public static bool Replacing() =>
        new System.Diagnostics.StackTrace().GetFrames().Any(f => f.GetMethod() is { Name: "Replace" } m && m.DeclaringType == typeof(FsUtil));

    /// <summary>Every write of this one file fails with an OS error (the disk is full).</summary>
    public static IDisposable FailWritesTo(TestHome home, string file)
    {
        var target = Paths.Normalize(file);
        return FailWrites(home, path => path == target);
    }

    /// <summary>Writes (renames over a file) the predicate picks fail with an OS error.</summary>
    public static IDisposable FailWrites(TestHome home, Func<string, bool> picked)
    {
        var guard = home.World.PathGuard;
        home.World.PathGuard = path =>
        {
            guard?.Invoke(path);
            // Reads ask for the file too; a write is the rename over it (FsUtil.Replace).
            if (Replacing() && picked(path)) throw new IOException("disk full");
        };
        return new Undo(() => home.World.PathGuard = guard);
    }

    /// <summary>
    /// Calls seen before every write: a rename over a file, a deletion, a folder removal (argument false) or
    /// a Keychain change (argument true). What it throws is what the write fails with.
    /// </summary>
    public static IDisposable Writes(TestHome home, Action<bool> seen)
    {
        var guard = home.World.PathGuard;
        var keychain = home.Keychain.Fail;
        home.World.PathGuard = path =>
        {
            guard?.Invoke(path);
            var caller = new System.Diagnostics.StackTrace().GetFrames().Select(f => f.GetMethod())
                .Skip(1).FirstOrDefault(m => m?.DeclaringType is { } t && (t == typeof(FsUtil) || t == typeof(ClaudeAccountSwitcher))
                    && m.Name is "Replace" or "Unlink" or "RemoveTree" or "SalvageCopy");
            if (caller is not null) seen(false);
        };
        home.Keychain.Fail = (operation, service, account) =>
        {
            keychain?.Invoke(operation, service, account);
            if (operation != "get") seen(true);
        };
        return new Undo(() =>
        {
            home.World.PathGuard = guard;
            home.Keychain.Fail = keychain;
        });
    }
}
