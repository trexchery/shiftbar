// settings.py: <store>/settings.json: lenient loading, strict `config set`, atomic writes.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed record AutoSwitchSettings
{
    public double Threshold { get; init; } = 90.0;
    public double IntervalSeconds { get; init; } = 60.0;
    public double CooldownSeconds { get; init; } = 300.0;
    public long SwitchBufferSeconds { get; init; }
    public double HysteresisPct { get; init; } = 10.0;
    public string Strategy { get; init; } = "best";
    public bool IncludeApiKeyAccounts { get; init; }
    public long UnhealthyTicks { get; init; } = 3;
    public string? Model { get; init; }
}

internal sealed record UiSettings
{
    public string Theme { get; init; } = "auto";
}

/// <summary>Kind: float | int | bool | choice | string. Value types: double, long, bool, string, null.</summary>
internal sealed record SettingSpec(string Key, string Section, string JsonKey, string Field, string Kind, object? Default,
    string Help, double? Lo = null, double? Hi = null, string[]? Choices = null);

/// <summary>The `cswap auto` flags that override settings (null: not given).</summary>
internal sealed record CliOverrides(double? Threshold = null, double? Interval = null, double? Cooldown = null,
    long? SwitchBuffer = null, bool? IncludeApiKeyAccounts = null, string? Model = null, string? Strategy = null);

internal static class Settings
{
    public const string SettingsFilename = "settings.json";
    public const int SettingsSchemaVersion = 1;

    /// <summary>All-or-nothing JSON write (2-space indent); symlinked targets are written through.</summary>
    public static void AtomicWriteJson(string path, JsonNode data) =>
        FsUtil.AtomicWriteText(path, PyJson.Dumps(data, indent: 2), privateDir: true);

    private static SettingSpec[]? _specs;

    /// <summary>SETTING_SPECS, in the order they are listed.</summary>
    public static SettingSpec[] Specs => _specs ??=
    [
        Spec("autoswitch", "threshold", "Threshold", "float", 90.0, "Switch away at this usage percent", 50.0, 99.9),
        Spec("autoswitch", "intervalSeconds", "IntervalSeconds", "float", 60.0, "Seconds between auto-switch checks", 15.0, 3600.0),
        Spec("autoswitch", "cooldownSeconds", "CooldownSeconds", "float", 300.0, "Minimum seconds between switches", 0.0, 86400.0),
        Spec("autoswitch", "switchBufferSeconds", "SwitchBufferSeconds", "int", 0L, "Wait this long before a switch takes effect", 0, 300),
        Spec("autoswitch", "hysteresisPct", "HysteresisPct", "float", 10.0, "A candidate must beat the current account by this many points", 0.0, 50.0),
        Spec("autoswitch", "strategy", "Strategy", "choice", "best", "How to pick the next account", choices: ["best", "consume-first"]),
        Spec("autoswitch", "includeApiKeyAccounts", "IncludeApiKeyAccounts", "bool", false, "Let auto-switch rotate onto API-key accounts"),
        Spec("autoswitch", "unhealthyTicks", "UnhealthyTicks", "int", 3L, "Failed checks before an account counts as unhealthy", 1, 100),
        Spec("autoswitch", "model", "Model", "string", null, "Comma-separated model names to watch, or 'all'"),
        Spec("ui", "theme", "Theme", "choice", "auto", "Colour theme", choices: ["dark", "light", "auto"]),
    ];

    private static SettingSpec Spec(string section, string jsonKey, string field, string kind, object? fallback, string help,
        double? lo = null, double? hi = null, string[]? choices = null) =>
        new($"{section}.{jsonKey}", section, jsonKey, field, kind, fallback, help, lo, hi, choices);

    public static string SettingsPath(string backupRoot) => Paths.Join(backupRoot, SettingsFilename);

    public static string FormatSettingValue(object? value) => value switch
    {
        null => "(none)",
        bool b => b ? "true" : "false",
        double d when double.IsFinite(d) && Math.Floor(d) == d => new System.Numerics.BigInteger(d).ToString(CultureInfo.InvariantCulture),
        double d => PyCompat.Repr(d),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    /// <summary>The value as JSON (a float setting stays a float).</summary>
    public static JsonNode? ValueNode(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        double d => JsonValue.Create(d),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        _ => JsonValue.Create((string)value),
    };

    public static SettingSpec SettingSpec(string dottedKey) =>
        Specs.FirstOrDefault(s => s.Key == dottedKey)
        ?? throw new ConfigError($"Unknown setting '{dottedKey}'. Valid keys: {string.Join(", ", Specs.Select(s => s.Key))}");

    /// <summary>Lenient: clamp numbers into range, fall back to the default for anything unusable.</summary>
    private static object? Coerce(SettingSpec spec, JsonNode? value)
    {
        if (spec.Kind is "float" or "int")
        {
            if (value.Num() is not { } n || !double.IsFinite(n)) return spec.Default;
            var clamped = Math.Min(Math.Max(n, spec.Lo!.Value), spec.Hi!.Value);
            return spec.Kind == "int" ? (object)(long)clamped : clamped;
        }
        if (spec.Kind == "bool") return value.Truthy();
        if (spec.Kind == "string") return value.Str() is { } s && s.Trim().Length > 0 ? s : null;
        if (value.Str() is { } choice && spec.Choices!.Contains(choice)) return choice;
        Log.Warning($"Ignoring invalid {spec.Key}={PyCompat.Repr(value)} in settings.json; using {PyCompat.Repr((string)spec.Default!)}");
        return spec.Default;
    }

    /// <summary>Lenient read: an empty object for a missing, unreadable or non-object file.</summary>
    private static JsonObject ReadRaw(string path)
    {
        string text;
        try { text = FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new JsonObject(); }
        catch (Exception e) when (Errors.IsOs(e))
        {
            Log.Warning($"Cannot read {path}: {e.Message}");
            return new JsonObject();
        }
        JsonNode? data;
        try { data = PyJson.Parse(text); }
        catch (JsonError)
        {
            Log.Warning($"Ignoring corrupt settings file {path}");
            return new JsonObject();
        }
        if (data is JsonObject o) return o;
        Log.Warning($"Ignoring settings file {path}: root is not an object");
        return new JsonObject();
    }

    private static Dictionary<string, object?> Load(string section, string backupRoot)
    {
        var values = new Dictionary<string, object?>();
        if (ReadRaw(SettingsPath(backupRoot)).Get(section) is not JsonObject block) return values;
        foreach (var spec in Specs)
            if (spec.Section == section && block.Has(spec.JsonKey))
                values[spec.Field] = Coerce(spec, block.Get(spec.JsonKey));
        return values;
    }

    private static AutoSwitchSettings Apply(AutoSwitchSettings s, Dictionary<string, object?> values)
    {
        foreach (var (field, v) in values)
            s = field switch
            {
                "Threshold" => s with { Threshold = (double)v! },
                "IntervalSeconds" => s with { IntervalSeconds = (double)v! },
                "CooldownSeconds" => s with { CooldownSeconds = (double)v! },
                "SwitchBufferSeconds" => s with { SwitchBufferSeconds = (long)v! },
                "HysteresisPct" => s with { HysteresisPct = (double)v! },
                "Strategy" => s with { Strategy = (string)v! },
                "IncludeApiKeyAccounts" => s with { IncludeApiKeyAccounts = (bool)v! },
                "UnhealthyTicks" => s with { UnhealthyTicks = (long)v! },
                "Model" => s with { Model = (string?)v },
                _ => s,
            };
        return s;
    }

    public static AutoSwitchSettings LoadSettings(string backupRoot) => Apply(new AutoSwitchSettings(), Load("autoswitch", backupRoot));

    public static UiSettings LoadUiSettings(string backupRoot) =>
        Load("ui", backupRoot).TryGetValue("Theme", out var theme) ? new UiSettings { Theme = (string)theme! } : new UiSettings();

    public static IReadOnlyList<string> ParseModelNames(string? value)
    {
        var seen = new HashSet<string>();
        var names = new List<string>();
        foreach (var part in (value ?? "").Split(','))
        {
            var name = part.Trim();
            if (name.Length > 0 && seen.Add(name.ToLowerInvariant())) names.Add(name);
        }
        return names;
    }

    /// <summary>The same instance when nothing is overridden.</summary>
    public static AutoSwitchSettings MergedWithCli(AutoSwitchSettings settings, CliOverrides args)
    {
        var overrides = new Dictionary<string, JsonNode?>();
        if (args.Threshold is { } t) overrides["Threshold"] = t;
        if (args.Interval is { } i) overrides["IntervalSeconds"] = i;
        if (args.Cooldown is { } c) overrides["CooldownSeconds"] = c;
        if (args.SwitchBuffer is { } b) overrides["SwitchBufferSeconds"] = b;
        if (args.IncludeApiKeyAccounts is { } k) overrides["IncludeApiKeyAccounts"] = k;
        if (args.Model is { } m) overrides["Model"] = m;
        if (args.Strategy is { } st) overrides["Strategy"] = st;
        if (overrides.Count == 0) return settings;
        return Apply(settings, overrides.ToDictionary(p => p.Key,
            p => Coerce(Specs.First(s => s.Section == "autoswitch" && s.Field == p.Key), p.Value)));
    }

    /// <summary>Strict parse of a CLI string; ConfigError names the key and the allowed values.</summary>
    public static object ParseSettingValue(SettingSpec spec, string raw)
    {
        var text = raw.Trim();
        if (spec.Kind == "bool")
        {
            var lowered = text.ToLowerInvariant();
            if (lowered is "true" or "1" or "yes") return true;
            if (lowered is "false" or "0" or "no") return false;
            throw new ConfigError($"{spec.Key} must be true or false");
        }
        if (spec.Kind == "choice")
        {
            if (!spec.Choices!.Contains(raw)) throw new ConfigError($"{spec.Key} must be one of: {string.Join(", ", spec.Choices!)}");
            return raw;
        }
        if (spec.Kind == "string")
        {
            if (text.Length == 0) throw new ConfigError($"{spec.Key} cannot be empty; use 'config unset {spec.Key}' to clear it");
            return text;
        }
        var lo = spec.Lo!.Value;
        var hi = spec.Hi!.Value;
        double number;
        if (spec.Kind == "int" ? PyCompat.TryInt(text, out var whole) : false) number = whole;
        else if (spec.Kind != "int" && PyCompat.TryFloat(text, out var real)) number = real;
        else throw new ConfigError($"{spec.Key} must be a number between {Bound(spec, lo)} and {Bound(spec, hi)}");
        if (!double.IsFinite(number) || !(lo <= number && number <= hi))
            throw new ConfigError($"{spec.Key} must be between {Bound(spec, lo)} and {Bound(spec, hi)}");
        return spec.Kind == "int" ? (object)(long)number : number;
    }

    private static string Bound(SettingSpec spec, double value) => FormatSettingValue(value);

    /// <summary>Strict read for read-modify-write: only an absent file starts empty.</summary>
    private static JsonObject ReadForWrite(string path)
    {
        string text;
        try { text = FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new JsonObject(); }
        catch (Exception e) when (Errors.IsOs(e)) { throw new ConfigError($"Cannot read {path}: {e.Message}"); }
        JsonNode? data;
        try { data = PyJson.Parse(text); }
        catch (JsonError) { throw new ConfigError($"{path} is not valid JSON; fix or delete it before changing settings"); }
        return data as JsonObject
            ?? throw new ConfigError($"{path} must contain a JSON object; fix or delete it before changing settings");
    }

    public static object SetSetting(string backupRoot, string dottedKey, string raw)
    {
        var spec = SettingSpec(dottedKey);
        var value = ParseSettingValue(spec, raw);
        var path = SettingsPath(backupRoot);
        var data = ReadForWrite(path);
        data.SetDefault("schemaVersion", SettingsSchemaVersion);
        if (data.SetDefault(spec.Section, new JsonObject()) is not JsonObject block)
            throw new ConfigError($"'{spec.Section}' in {path} is not an object; fix or delete it first");
        block[spec.JsonKey] = ValueNode(value);
        AtomicWriteJson(path, data);
        return value;
    }

    public static bool UnsetSetting(string backupRoot, string dottedKey)
    {
        var spec = SettingSpec(dottedKey);
        var path = SettingsPath(backupRoot);
        var data = ReadForWrite(path);
        if (data.Get(spec.Section) is not JsonObject block || !block.Has(spec.JsonKey)) return false;
        block.Remove(spec.JsonKey);
        if (block.Count == 0) data.Remove(spec.Section);
        AtomicWriteJson(path, data);
        return true;
    }

    public static List<(SettingSpec Spec, object? Value, bool Explicit)> EffectiveSettings(string backupRoot)
    {
        var raw = ReadRaw(SettingsPath(backupRoot));
        var auto = Load("autoswitch", backupRoot);
        var ui = Load("ui", backupRoot);
        return [.. Specs.Select(spec =>
        {
            var loaded = spec.Section == "ui" ? ui : auto;
            var isSet = raw.Get(spec.Section) is JsonObject block && block.Has(spec.JsonKey);
            return (spec, loaded.TryGetValue(spec.Field, out var v) ? v : spec.Default, isSet);
        })];
    }
}
