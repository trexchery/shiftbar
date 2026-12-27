// update_check.py: release check against GitHub releases of trexchery/shiftbar. It only reports: nothing is
// downloaded or replaced.
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

internal sealed class UpdateCheckError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "UpdateCheckError";
}

internal static class UpdateCheck
{
    public const string ReleasesApi = "https://api.github.com/repos/trexchery/shiftbar/releases/latest";
    public const string ReleasesUrl = "https://github.com/trexchery/shiftbar/releases/latest";
    public const int CacheTtlS = 24 * 3600;
    public const double TimeoutS = 2.0;
    private const int Final = 3;

    private static readonly Regex Version = new(
        @"^v?([0-9]+(?:\.[0-9]+)*)(?:[-._]?(alpha|a|beta|b|preview|pre|rc|c)\.?([0-9]*))?\n?\z", RegexOptions.IgnoreCase);

    /// <summary>(release without trailing zeros, stage, stage number); null when it is not a version.</summary>
    public static (IReadOnlyList<BigInteger> Release, int Stage, BigInteger Number)? ParseVersion(string? text)
    {
        var m = Version.Match((text ?? "").Trim());
        if (!m.Success) return null;
        var release = m.Groups[1].Value.Split('.').Select(p => BigInteger.Parse(p, CultureInfo.InvariantCulture)).ToList();
        while (release.Count > 1 && release[^1] == 0) release.RemoveAt(release.Count - 1);
        if (!m.Groups[2].Success) return (release, Final, 0);
        var rank = m.Groups[2].Value.ToLowerInvariant() switch { "a" or "alpha" => 0, "b" or "beta" => 1, _ => 2 };
        var number = m.Groups[3].Value.Length == 0 ? 0 : BigInteger.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        return (release, rank, number);
    }

    public static bool IsNewer(string latest, string current)
    {
        if (ParseVersion(latest) is not { } fresh || ParseVersion(current) is not { } old) return false;
        if (old.Stage == Final && fresh.Stage != Final) return false; // a final release is never told about a pre-release
        for (var i = 0; i < Math.Min(fresh.Release.Count, old.Release.Count); i++)
            if (fresh.Release[i] != old.Release[i]) return fresh.Release[i] > old.Release[i];
        if (fresh.Release.Count != old.Release.Count) return fresh.Release.Count > old.Release.Count;
        return fresh.Stage != old.Stage ? fresh.Stage > old.Stage : fresh.Number > old.Number;
    }

    public static string NoticeText(string latest, string current = About.Version) =>
        $"A newer version of Shiftbar is available ({latest}). You are using {current}. Download it from {ReleasesUrl}";

    /// <summary>The latest release tag with its leading v removed; UpdateCheckError on any failure.</summary>
    public static string FetchLatest()
    {
        var call = new HttpCall(ReleasesApi) { TimeoutS = TimeoutS };
        call.Headers["Accept"] = "application/vnd.github+json";
        call.Headers["User-Agent"] = "shiftbar-update-check";
        JsonNode? tag;
        try
        {
            var reply = Http.Send(call);
            if (reply.Status >= 400) throw new HttpFailure($"HTTP Error {reply.Status}", false);
            var body = PyJson.Parse(FsUtil.DecodeText(reply.Body));
            if (body is not JsonObject) throw new ValueError("unexpected response");
            tag = body.Get("tag_name");
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            throw new UpdateCheckError($"could not check for updates: {e.Message}");
        }
        if (tag.Str() is not { } text || ParseVersion(text) is null)
            throw new UpdateCheckError("could not check for updates: the release has no usable version tag");
        return text.TrimStart('v', 'V');
    }

    private static string CachePath(string backupRoot) => Paths.Join(backupRoot, "cache", "update_check.json");

    /// <summary>The cached answer while fresh (a failed lookup is cached too, as null); otherwise ask and cache.</summary>
    private static string? CachedLatest(string backupRoot, Func<string> fetch, double now)
    {
        var path = CachePath(backupRoot);
        try
        {
            if (PyJson.Parse(FsUtil.ReadTextWithRetry(path)) is JsonObject cached && cached.Get("checkedAt") is { } at
                && (at.Num() is { } n || (at.Str() is { } s && PyCompat.TryFloat(s, out n))) && now - n < CacheTtlS)
                return cached.Get("latest").Str();
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { }
        string? latest;
        try { latest = fetch(); }
        catch (Exception e) when (!Errors.IsFlow(e)) { latest = null; } // a lookup failure never surfaces
        try
        {
            FsUtil.AtomicWriteText(path, PyJson.Dumps(new JsonObject { ["checkedAt"] = now, ["latest"] = latest }), privateDir: true);
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
        return latest;
    }

    /// <summary>After a successful interactive command: one muted line on stderr when a newer release exists. Never throws.</summary>
    public static void MaybeNotify(string backupRoot, string current = About.Version, Func<string>? fetch = null)
    {
        try
        {
            if (!(Sys.StdoutTty && Sys.StderrTty)) return; // the tray's captured calls and scripts never look up
            var latest = CachedLatest(backupRoot, fetch ?? FetchLatest, Sys.Time());
            if (!string.IsNullOrEmpty(latest) && IsNewer(latest, current))
                Sys.PrintErr("\n" + Printer.Muted(NoticeText(latest, current)));
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { }
    }

    /// <summary>cswap upgrade: look up the latest release (no cache) and say what to do.</summary>
    public static int RunUpgrade(string current = About.Version, Func<string>? fetch = null)
    {
        var latest = (fetch ?? FetchLatest)();
        Sys.Print(IsNewer(latest, current) ? NoticeText(latest, current) : $"Shiftbar {current} is up to date.");
        return 0;
    }
}
