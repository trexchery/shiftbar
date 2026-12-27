// transfer.py: export, import and usage import: a JSON archive of accounts (plain-text tokens, handled by
// the person). Everything except "-" stdout JSON goes to stderr so a pipe stays clean.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

internal static class Transfer
{
    public const int FormatVersion = 1;

    // Also keeps path separators out of file names.
    private static readonly Regex Email = new(@"^[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}\n?\z", RegexOptions.CultureInvariant);

    private static void Say(string message) => Sys.PrintErr(message);

    // ---- shapes -------------------------------------------------------------------------------

    public static JsonObject ParsePayload(string text, string label)
    {
        if (!PyJson.TryParse(text, out var data)) throw new TransferError($"{label} is not valid JSON");
        return data as JsonObject ?? throw new TransferError($"{label} is not a JSON object");
    }

    /// <summary>Only oauthAccount: the rest carries the source machine's identity and settings.</summary>
    public static JsonObject SlimConfig(JsonObject config, string label = "config") =>
        config.Get("oauthAccount") is JsonObject account
            ? new JsonObject { ["oauthAccount"] = account.DeepClone() }
            : throw new TransferError($"{label} has no oauthAccount");

    /// <summary>Only claudeAiOauth (siblings are MCP/plugin OAuth or device-bound); other shapes pass through.</summary>
    public static JsonObject SlimCredentials(JsonObject credentials) =>
        credentials.ContainsKey("claudeAiOauth")
            ? new JsonObject { ["claudeAiOauth"] = credentials["claudeAiOauth"]?.DeepClone() }
            : credentials;

    /// <summary>str(Path(source).expanduser()), as messages show it.</summary>
    private static string Shown(string path) => Paths.Normalize(Paths.ExpandUser(path));

    private static string ReadSource(string source, string what)
    {
        if (source == "-") return Sys.In.ReadToEnd();
        var path = Shown(source);
        // Python's own words for opening a folder.
        if (Directory.Exists(Paths.FromCwd(path)))
            throw new TransferError($"cannot read {what} {path}: " + (Sys.IsWindows
                ? $"[Errno 13] Permission denied: {PyCompat.Repr(path)}" : $"[Errno 21] Is a directory: {PyCompat.Repr(path)}"));
        try { return FsUtil.ReadText(Paths.FromCwd(path)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new TransferError($"{what} not found: {path}");
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            throw new TransferError($"cannot read {what} {path}: {e.Message}");
        }
    }

    private static (string Email, string Org) IdentityOf(JsonNode? record) =>
        (record.Get("email").Str() ?? "", record.Get("organizationUuid").Str() ?? "");

    // ---- export -------------------------------------------------------------------------------

    /// <summary>Atomic write, never world-readable even for a moment (the temporary file is 0600).</summary>
    private static void WritePrivate(string path, string text)
    {
        var full = Paths.FromCwd(path);
        if (Directory.Exists(full)) throw new TransferError($"{path} is a directory");
        var temporary = FsUtil.MakeTemp(Paths.Parent(full), $".{Paths.Name(full)}.", ".tmp");
        try
        {
            // Python writes this file in text mode: \r\n on Windows.
            if (OperatingSystem.IsWindows()) text = text.Replace("\n", "\r\n");
            File.WriteAllBytes(temporary, System.Text.Encoding.UTF8.GetBytes(text));
            FsUtil.ReplaceWithRetry(temporary, full);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
        FsUtil.Chmod(full, FsUtil.Private);
    }

    /// <summary>One archive entry; null when data is missing (the caller may skip it). Throws for hard errors.</summary>
    private static JsonObject? ExportEntry(ClaudeAccountSwitcher switcher, string num, JsonObject record, bool live, bool full)
    {
        var email = record.Get("email").Str() ?? "";
        string text, configText;
        if (live) // the active account's live login is fresher than its backup
        {
            text = switcher.ReadCredentials() ?? "";
            try { configText = FsUtil.ReadText(switcher.GetClaudeConfigPath()); }
            catch (Exception e) when (Errors.IsOs(e)) { configText = ""; }
            if (text.Length == 0 || configText.Length == 0)
                throw new TransferError($"Account-{num} ({email}) is active but its live login or config is missing");
        }
        else
        {
            text = switcher.ReadAccountCredentials(num, email);
            configText = switcher.ReadAccountConfig(num, email);
            if (text.Length == 0 || configText.Length == 0) return null;
        }
        var config = ParsePayload(configText, "stored config");
        JsonNode? Kept(string key) => record.ContainsKey(key) ? record[key]?.DeepClone() : "";
        var entry = new JsonObject
        {
            ["number"] = long.Parse(num, CultureInfo.InvariantCulture), ["email"] = email, ["uuid"] = Kept("uuid"),
            ["organizationUuid"] = record.Get("organizationUuid").Str() ?? "",
            ["organizationName"] = record.Get("organizationName").Str() ?? "", ["added"] = Kept("added"),
        };
        if (Credentials.LooksLikeApiKey(text))
        {
            entry["credentials"] = text.Trim();
            entry["kind"] = "api_key";
        }
        else
        {
            var creds = ParsePayload(text, "stored credentials");
            entry["credentials"] = full ? creds : SlimCredentials(creds);
        }
        entry["config"] = full ? config : SlimConfig(config, "stored config");
        if (record.Get("alias").Truthy()) entry["alias"] = record.Get("alias")!.DeepClone();
        return entry;
    }

    /// <summary>Write the archive to a path (0600) or stdout ("-"); returns the number of accounts.</summary>
    public static int ExportAccounts(ClaudeAccountSwitcher switcher, string destination, string? account = null, bool full = false)
    {
        var data = switcher.GetSequenceData() ?? new JsonObject();
        var accounts = data.Get("accounts") as JsonObject ?? [];
        var named = account is not null;
        List<string> nums = named
            ? [switcher.ResolveAccount(account!).Slot]
            : [.. accounts.Select(p => p.Key).OrderBy(k => long.Parse(k, CultureInfo.InvariantCulture))];
        var current = switcher.GetCurrentAccount();
        var entries = new List<JsonObject>();
        foreach (var num in nums)
        {
            if (accounts.Get(num) is not JsonObject record) throw new TransferError($"Account-{num} is not managed");
            var live = current is { } c && IdentityOf(record) == (c.Email, c.Org);
            if (ExportEntry(switcher, num, record, live, full) is { } entry)
            {
                entries.Add(entry);
                continue;
            }
            var who = $"Account-{num} ({record.Get("email").Str()})";
            if (named) throw new TransferError($"{who}: no stored credentials or config");
            Say($"Skipping {who}: no stored credentials or config");
        }
        if (entries.Count == 0) throw new TransferError("no accounts could be exported");
        var active = data.Get("activeAccountNumber");
        long? recorded = active is null ? null
            : active.Int() ?? (PyCompat.TryInt(active.Str() ?? "", out var parsed) ? parsed
                : throw new ValueError($"invalid literal for int() with base 10: {PyCompat.Repr(active)}"));
        if (!entries.Any(e => e.Get("number").Int() == recorded)) recorded = null;
        var envelope = new JsonObject
        {
            ["version"] = FormatVersion,
            ["exportedAt"] = Models.GetTimestamp(),
            ["exportedFrom"] = switcher.Platform switch { Platform.MacOS => "macos", Platform.Windows => "windows", _ => "unknown" },
            ["swapVersion"] = About.Version,
            ["encrypted"] = false,
            ["activeAccountNumber"] = recorded,
            ["accounts"] = PyJson.Arr(entries),
        };
        var text = PyJson.Dumps(envelope, indent: 2) + "\n";
        Say("Warning: the export holds plain-text tokens. Keep it private and delete it after importing.");
        if (destination == "-") Sys.Out.Write(text);
        else
        {
            var path = Shown(destination);
            WritePrivate(path, text);
            Say($"Exported {entries.Count} account(s) to {path}");
        }
        return entries.Count;
    }

    // ---- import -------------------------------------------------------------------------------

    /// <summary>One archive entry, checked and in the shape that will be stored.</summary>
    private sealed record Entry(long Number, string Email, string Uuid, string OrganizationUuid, string OrganizationName,
        string Added, string Alias, string Config, string Credentials, bool ApiKey);

    private static string OptionalText(JsonNode? value, string what, string where) =>
        value is null ? "" : value.Str() ?? throw new TransferError($"{where}: {what} must be a string");

    private static Entry ValidateEntry(JsonNode? node, int index)
    {
        var where = $"account #{index + 1}";
        if (node is not JsonObject raw) throw new TransferError($"{where} is not an object");
        var email = raw.Get("email").Str();
        if (email is null || !Email.IsMatch(email)) throw new TransferError($"{where}: invalid email");
        if (raw.Get("number").Int() is not { } number || number < 1)
            throw new TransferError($"{where} ({email}): number must be a positive integer");
        where = $"{where} ({email})";
        var uuid = OptionalText(raw.Get("uuid"), "uuid", where);
        var org = OptionalText(raw.Get("organizationUuid"), "organizationUuid", where);
        var orgName = OptionalText(raw.Get("organizationName"), "organizationName", where);
        var added = OptionalText(raw.Get("added"), "added", where);
        if (added.Length == 0) added = Models.GetTimestamp();
        var alias = OptionalText(raw.Get("alias"), "alias", where);
        if (alias.Length > 0)
        {
            try { alias = Models.NormalizeAlias(alias); }
            catch (ValueError e) { throw new TransferError($"{where}: invalid alias ({e.Message})"); }
        }
        if (raw.Get("config") is not JsonObject config) throw new TransferError($"{where}: config must be an object");
        var creds = raw.Get("credentials");
        if (creds.Str() is { } key)
        {
            if (!Cswap.Credentials.LooksLikeApiKey(key))
                throw new TransferError($"{where}: credentials are not an API key or an OAuth object");
            return new Entry(number, email, uuid, org, orgName, added, alias, PyJson.Dumps(config, indent: 2), key.Trim(), true);
        }
        if (creds is not JsonObject)
            throw new TransferError($"{where}: credentials must be an OAuth object or an API key");
        return new Entry(number, email, uuid, org, orgName, added, alias, PyJson.Dumps(config, indent: 2), PyJson.Dumps(creds), false);
    }

    private static List<Entry> ValidateEnvelope(JsonObject doc)
    {
        var version = doc.Get("version");
        if (version.Num() != FormatVersion && version.Bool() != true)
            throw new TransferError($"unsupported export version: {PyCompat.Repr(version)} (expected {FormatVersion})");
        if (doc.Get("encrypted").Bool() == true)
            throw new TransferError("the export is encrypted; decrypt it first (there is no built-in encryption)");
        if (doc.Get("accounts") is not JsonArray raw || raw.Count == 0) throw new TransferError("the export has no accounts");
        var entries = raw.Select(ValidateEntry).ToList();
        var seen = new HashSet<(string, string)>();
        var aliases = new HashSet<string>();
        foreach (var entry in entries)
        {
            if (!seen.Add((entry.Email, entry.OrganizationUuid)))
                throw new TransferError($"duplicate account in the export: {entry.Email}");
            if (entry.Alias.Length > 0 && !aliases.Add(entry.Alias))
                throw new TransferError($"duplicate alias in the export: {entry.Alias}");
        }
        return entries;
    }

    private static string? FindSlot(JsonObject data, Entry entry)
    {
        foreach (var (num, record) in data.Get("accounts") as JsonObject ?? [])
            if (IdentityOf(record) == (entry.Email, entry.OrganizationUuid)) return num;
        return null;
    }

    private static bool TokenDead(ClaudeAccountSwitcher switcher, string num)
    {
        try { return switcher.SlotTokenDead(num); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return false; } // cannot condemn what cannot be read
    }

    /// <summary>Validate the whole archive, then write it. text supplies the document (enroll); source is then ignored.</summary>
    public static JsonObject ImportAccounts(ClaudeAccountSwitcher switcher, string source, bool force = false, string? text = null)
    {
        var document = text ?? ReadSource(source, "export file");
        var envelope = ParsePayload(document, "export file");
        var entries = ValidateEnvelope(envelope);
        var activeNumber = envelope.Get("activeAccountNumber").Num();

        switcher.SetupDirectories();
        switcher.InitSequenceFile();
        int imported = 0, overwritten = 0, skipped = 0, replacedCount = 0;
        string? activeSlot = null;
        var written = new List<(string Slot, (string, string) Identity)>();
        foreach (var entry in entries)
        {
            string slot;
            var replaced = false;
            bool wasDead;
            JsonObject? existing;
            var identity = (entry.Email, entry.OrganizationUuid);
            using (new FileLock(switcher.LockFile).Enter())
            {
                var data = switcher.GetSequenceData() ?? new JsonObject();
                var found = FindSlot(data, entry);
                if (found is not null && !force)
                {
                    if (!TokenDead(switcher, found))
                    {
                        Say($"Skipped {entry.Email} (already exists, use --force)");
                        skipped++;
                        if (entry.Number == activeNumber) activeSlot = found;
                        continue;
                    }
                    replaced = true;
                }
                if (found is null)
                {
                    var taken = data.Get("accounts") as JsonObject ?? [];
                    var wanted = entry.Number.ToString(CultureInfo.InvariantCulture);
                    found = !taken.ContainsKey(wanted) ? wanted : switcher.GetNextAccountNumber(data);
                }
                slot = found;
                wasDead = data.Get("accounts").Get(slot) is not null && TokenDead(switcher, slot);
                existing = data.Get("accounts").Get(slot) as JsonObject;
                var alias = ResolveAlias(data, entry, slot);
                if (existing is not null)
                {
                    var pids = LivePids(switcher, slot, entry.Email);
                    if (pids.Count > 0)
                        Say($"Warning: Account-{slot} has a running session-mode claude (PID " +
                            $"{string.Join(", ", pids.Select(p => p.ToString(CultureInfo.InvariantCulture)))}); " +
                            "its profile keeps the pre-import login until restarted through `cswap run`.");
                }
                switcher.WriteAccountCredentials(slot, entry.Email, entry.Credentials);
                switcher.WriteAccountConfig(slot, entry.Email, entry.Config);
                switcher.ClearStrike(slot, entry.Email, entry.OrganizationUuid);
                var record = existing?.DeepClone().AsObject() ?? new JsonObject();
                record["email"] = entry.Email;
                record["uuid"] = entry.Uuid;
                record["organizationUuid"] = entry.OrganizationUuid;
                record["organizationName"] = entry.OrganizationName;
                record["added"] = entry.Added;
                record.Remove("kind");
                if (entry.ApiKey) record["kind"] = "api_key";
                if (alias is not null) record["alias"] = alias;
                if (data.SetDefault("accounts", new JsonObject()) is not JsonObject accounts)
                    data["accounts"] = accounts = new JsonObject();
                accounts[slot] = record;
                data["sequence"] = PyJson.Numbers(accounts.Select(p => long.Parse(p.Key, CultureInfo.InvariantCulture)).Distinct().Order());
                data["lastUpdated"] = Models.GetTimestamp();
                switcher.WriteJson(switcher.SequenceFile, data);
            }
            if (wasDead) Say($"Cleared the dead-token strike for Account-{slot}.");
            if (replaced)
            {
                replacedCount++;
                Say($"Replaced {entry.Email} (its stored login was dead)");
            }
            else if (existing is not null)
            {
                overwritten++;
                Say($"Overwrote {entry.Email} (Account-{slot})");
            }
            else
            {
                imported++;
                Say($"Imported {entry.Email} as Account-{slot}");
            }
            written.Add((slot, identity));
            if (entry.Number == activeNumber) activeSlot = slot;
        }

        using (new FileLock(switcher.LockFile).Enter())
        {
            var data = switcher.GetSequenceData() ?? new JsonObject();
            if (activeSlot is not null && data.Get("activeAccountNumber") is null)
            {
                data["activeAccountNumber"] = long.Parse(activeSlot, CultureInfo.InvariantCulture);
                data["lastUpdated"] = Models.GetTimestamp();
                switcher.WriteJson(switcher.SequenceFile, data);
            }
        }
        var summary = $"Done: {imported} imported, {overwritten} overwritten, {skipped} skipped";
        Say(summary + (replacedCount > 0 ? $", {replacedCount} replaced (dead token)" : ""));
        var current = switcher.GetCurrentAccount();
        foreach (var (slot, identity) in written)
            if (current is { } c && (c.Email, c.Org) == identity)
                Say($"Note: Account-{slot} is the live login; run `cswap --switch-to {slot} --force` to activate the imported " +
                    "credentials (a plain switch would back the stale live login over them).");
        return new JsonObject
        {
            ["imported"] = imported, ["overwritten"] = overwritten, ["skipped"] = skipped, ["replaced"] = replacedCount,
        };
    }

    /// <summary>The entry's alias, unless another local account already holds it.</summary>
    private static string? ResolveAlias(JsonObject data, Entry entry, string slot)
    {
        if (entry.Alias.Length == 0) return null;
        foreach (var (num, record) in data.Get("accounts") as JsonObject ?? [])
            if (num != slot && record.Get("alias").Str() == entry.Alias)
            {
                Say($"Warning: alias '{entry.Alias}' belongs to Account-{num}; importing {entry.Email} without it.");
                return null;
            }
        return entry.Alias;
    }

    private static List<long> LivePids(ClaudeAccountSwitcher switcher, string slot, string email)
    {
        try { return switcher.LiveSessionPids(slot, email); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return []; }
    }

    // ---- usage import -------------------------------------------------------------------------

    private static (string Email, string Org) UsageRow(JsonNode? row, int index)
    {
        if (row is not JsonObject) throw new TransferError($"usage row #{index + 1} is not an object");
        var email = row.Get("email").Str();
        if (string.IsNullOrEmpty(email)) throw new TransferError($"usage row #{index + 1} has no email");
        var org = row.Get("organizationUuid");
        if (org is not null && org.Str() is null)
            throw new TransferError($"usage row #{index + 1} ({email}): organizationUuid must be a string");
        return (email, org.Str() ?? "");
    }

    /// <summary>Adopt usage readings another machine took (`cswap list --json` rows); the newer reading wins.</summary>
    public static JsonObject ImportUsage(ClaudeAccountSwitcher switcher, string source, double? holdS = null)
    {
        var doc = ParsePayload(ReadSource(source, "usage file"), "usage document");
        var schema = doc.Get("schemaVersion");
        if (schema.Num() != JsonOutput.SchemaVersion && !(schema.Bool() == true && JsonOutput.SchemaVersion == 1))
            throw new TransferError($"unsupported usage document schemaVersion: {PyCompat.Repr(schema)} " +
                                    $"(expected {JsonOutput.SchemaVersion})");
        if (doc.Get("accounts") is not JsonArray rows) throw new TransferError("usage document has no accounts list");
        var local = new Dictionary<(string, string), string>();
        foreach (var (num, record) in (switcher.GetSequenceData() ?? new JsonObject()).Get("accounts") as JsonObject ?? [])
            local[IdentityOf(record)] = num;
        var readings = new Dictionary<string, (JsonObject Usage, double AgeS)>();
        var identities = new Dictionary<string, Identity>();
        var names = new Dictionary<string, string>();
        var skipped = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var (email, org) = UsageRow(row, i);
            if (row.Get("usageStatus").Str() != "ok")
            {
                skipped++;
                continue;
            }
            if (row.Get("usageAgeSeconds").Num() is not { } age || !double.IsFinite(age) || age < 0)
                throw new TransferError($"usage row #{i + 1} ({email}): usageAgeSeconds must be a number of seconds");
            JsonObject usage;
            try { usage = JsonOutput.UsageFromJson(row.Get("usage")); }
            catch (ValueError e) { throw new TransferError($"usage row #{i + 1} ({email}): {e.Message}"); }
            if (!local.TryGetValue((email, org), out var slot))
            {
                skipped++;
                continue;
            }
            if (readings.ContainsKey(slot)) throw new TransferError($"two usage rows match Account-{slot} ({email})");
            readings[slot] = (usage, age);
            identities[slot] = new Identity(email, org);
            names[slot] = email;
        }
        var adopted = switcher.UsageStore.Adopt(readings, identities, holdS);
        foreach (var slot in readings.Keys.OrderBy(k => long.Parse(k, CultureInfo.InvariantCulture)))
            Say(adopted.Contains(slot)
                ? $"Adopted usage for {names[slot]} -> slot {slot}"
                : $"Kept slot {slot}'s own reading for {names[slot]}: it is newer");
        var note = "";
        if (holdS is { } hold) note = hold == 0 ? "; holds lifted" : $"; fetching held for up to {PyCompat.G(hold)}s";
        Say($"Done: {adopted.Count} adopted, {readings.Count - adopted.Count} kept, {skipped} skipped{note}");
        return new JsonObject
        {
            ["adopted"] = adopted.Count, ["kept"] = readings.Count - adopted.Count, ["skipped"] = skipped,
        };
    }
}
