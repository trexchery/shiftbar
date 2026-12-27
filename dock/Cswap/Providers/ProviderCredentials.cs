// providers/_credentials.py: provider dormant credentials: DPAPI on Windows, strict Keychain on macOS.
// macOS reference files hold no credential material; small Keychain chunks always fit the security
// wrapper's stdin path, including large JWTs.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>A secret-free credential-storage error, safe for CLI diagnostics (a ValueError).</summary>
internal sealed class ProviderCredentialsError(string message) : ValueError(message);

/// <summary>Every path is a file path; atomicWrite is (path, text), the provider's own writer.</summary>
internal static class ProviderCredentials
{
    public const string Prefix = "keychain-provider-v1:";
    public const int ChunkSize = 900;

    private sealed record Reference(string Service, string Generation, int Chunks);

    public static string Service(string path) => "PatchGoblins.Provider." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Paths.RealPath(path)))).ToLowerInvariant();

    private static Reference? ParseReference(string path, string encoded)
    {
        if (!encoded.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        if (PyJson.TryParse(encoded[Prefix.Length..], out var node) && node is JsonObject o
            && o.Get("service").Str() == Service(path)
            && o.Get("generation").Str() is { } generation && Regex.IsMatch(generation, @"^[0-9a-f]{32}\z")
            && o.Get("chunks").Int() is >= 1 and <= 4096)
            return new Reference(o.Get("service").Str()!, generation, (int)o.Get("chunks").Int()!.Value);
        throw new ProviderCredentialsError("Provider Keychain reference is invalid; credentials were not read");
    }

    private static List<string> Keys(Reference r) =>
        [.. Enumerable.Range(0, r.Chunks).Select(i => $"{r.Service}.{r.Generation}.{i}")];

    private static string Read(Reference reference)
    {
        var account = MacKeychain.AccountName();
        try
        {
            var values = Keys(reference).Select(key => MacKeychain.GetPassword(key, account)).ToList();
            if (values.Any(v => v is null))
                throw new ProviderCredentialsError("Provider credentials are missing from Keychain; sign in again");
            return new UTF8Encoding(false, true).GetString(Dpapi.Base64(string.Concat(values)));
        }
        catch (Exception e) when (MacKeychain.IsKeychainError(e))
        {
            throw new ProviderCredentialsError("Provider Keychain is unavailable; unlock it and retry");
        }
        // Python: the "missing" error above is itself a ValueError, so it is reported as unreadable too.
        catch (Exception e) when (e is DecoderFallbackException or ValueError)
        {
            throw new ProviderCredentialsError("Provider credentials in Keychain are unreadable; sign in again");
        }
    }

    private static void Erase(Reference reference)
    {
        var account = MacKeychain.AccountName();
        try
        {
            foreach (var key in Keys(reference)) MacKeychain.DeletePassword(key, account);
        }
        catch (Exception e) when (MacKeychain.IsKeychainError(e))
        {
            throw new ProviderCredentialsError("Provider Keychain cleanup failed; unlock it and retry");
        }
    }

    public static void Write(string path, string text, Action<string, string> atomicWrite)
    {
        if (!Sys.IsMac)
        {
            atomicWrite(path, Dpapi.Seal(text));
            return;
        }
        Reference? old = null;
        try { old = ParseReference(path, FsUtil.ReadTextWithRetry(path)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        var payload = Convert.ToBase64String(new UTF8Encoding(false, true).GetBytes(text));
        var chunks = new List<string>();
        for (var i = 0; i < payload.Length; i += ChunkSize) chunks.Add(payload.Substring(i, Math.Min(ChunkSize, payload.Length - i)));
        if (chunks.Count == 0) chunks.Add("");
        if (chunks.Count > 4096) throw new ProviderCredentialsError("Provider credential exceeds the supported Keychain size");
        var reference = new Reference(Service(path), Guid.NewGuid().ToString("N"), chunks.Count);
        var account = MacKeychain.AccountName();
        if (account.Any(c => c < 32 || c == 127))
            throw new ProviderCredentialsError("Provider Keychain account metadata is invalid; no credentials were written");
        var keys = Keys(reference);
        for (var i = 0; i < keys.Count; i++)
        {
            var command = $"add-generic-password -U -a {MacKeychain.Quote(account)} -s {MacKeychain.Quote(keys[i])} " +
                          $"-X {Convert.ToHexString(Encoding.UTF8.GetBytes(chunks[i])).ToLowerInvariant()}\n";
            if (Encoding.UTF8.GetByteCount(command) > MacKeychain.SecurityStdinLineLimit)
                throw new ProviderCredentialsError("Provider Keychain metadata exceeds the safe stdin limit; no credentials were written");
        }
        const string failed = "Provider Keychain write verification failed; previous credentials were retained";
        try
        {
            for (var i = 0; i < keys.Count; i++)
            {
                MacKeychain.SetPassword(keys[i], account, chunks[i]);
                if (MacKeychain.GetPassword(keys[i], account) != chunks[i]) throw new ProviderCredentialsError(failed);
            }
            if (Read(reference) != text) throw new ProviderCredentialsError(failed);
            atomicWrite(path, Prefix + PyJson.Dumps(new JsonObject
            {
                ["service"] = reference.Service, ["generation"] = reference.Generation, ["chunks"] = reference.Chunks,
            }, compact: true));
        }
        catch (Exception error)
        {
            try { Erase(reference); }
            catch (ProviderCredentialsError) { }
            if (MacKeychain.IsKeychainError(error))
                throw new ProviderCredentialsError("Provider credential write failed; previous credentials were retained");
            throw;
        }
        // The new generation is verified and its reference is durable: a cleanup failure must not undo it.
        if (old is not null)
        {
            try { Erase(old); }
            catch (ProviderCredentialsError) { }
        }
    }

    public static string Read(string path, Action<string, string> atomicWrite)
    {
        var encoded = FsUtil.ReadTextWithRetry(path);
        if (ParseReference(path, encoded) is { } reference)
        {
            if (!Sys.IsMac) throw new ProviderCredentialsError("These provider credentials require the original macOS Keychain");
            return Read(reference);
        }
        var text = Dpapi.Unseal(encoded);
        // No legacy fallback on macOS: return only once the Keychain copy is verified and the file rewritten.
        if (Sys.IsMac) Write(path, text, atomicWrite);
        return text;
    }

    public static void Delete(string path)
    {
        if (Sys.IsMac)
        {
            Reference? reference;
            try { reference = ParseReference(path, FsUtil.ReadTextWithRetry(path)); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return; }
            if (reference is not null) Erase(reference);
        }
        FsUtil.Unlink(path);
    }
}
