// models.py: timestamps, alias rules, platform, the account snapshot.
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cswap;

internal enum Platform
{
    MacOS,
    Windows,
    Other, // only so tests can run on a Linux host
}

/// <summary>One account as the menu bar and the TUI read it.</summary>
internal sealed record AccountSnapshot(string Number, string Email, string OrgName, string OrgUuid, bool IsActive,
    string Kind, bool Switchable, UsageEntry Usage, string Alias = "", bool Disabled = false);

internal sealed record AccountsSnapshot(string? ActiveNumber, IReadOnlyList<AccountSnapshot> Accounts, double TakenAt);

internal static class Models
{
    /// <summary>"2030-01-01T00:00:00Z", now.</summary>
    public static string GetTimestamp() =>
        PyCompat.UtcFromUnix(Sys.Time()).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string NormalizeAlias(string? name)
    {
        var alias = (name ?? "").Trim().ToLowerInvariant();
        if (alias.Length == 0) throw new ValueError("Alias cannot be empty");
        if (PyCompat.IsDigit(alias)) throw new ValueError("Alias cannot be all digits (numbers are reserved for account slots)");
        if (alias.StartsWith('-')) throw new ValueError("Alias cannot start with '-'");
        if (!Regex.IsMatch(alias, @"^[a-z0-9_.\-]+$")) throw new ValueError("Alias may only contain letters, digits, '_', '.' and '-'");
        return alias;
    }
}
