using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Shiftbar.Runs;

namespace Shiftbar;

/// Everything the code shared by the Windows and macOS apps reads or writes as JSON, known when it is compiled: a native program has
/// no reflection to look it up with. A type that is missing here works on Windows and in tests, and throws in the Mac app.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DockSettings))]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(Dictionary<string, Snapshot>))]
[JsonSerializable(typeof(SwitchResult))]
[JsonSerializable(typeof(EngineError))]
[JsonSerializable(typeof(AutoEvent))]
[JsonSerializable(typeof(Handoff))]
[JsonSerializable(typeof(Transplant))]
[JsonSerializable(typeof(ProviderStops))]
[JsonSerializable(typeof(LimitRows))]
[JsonSerializable(typeof(SetupView))]
[JsonSerializable(typeof(SessionTitles))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<PendingClose>))]
[JsonSerializable(typeof(Dictionary<string, PrimeRecord>))]
[JsonSerializable(typeof(Dictionary<string, DateTime>))]
// Two types of one name: without another one for these, only the first is made and the other is not there.
[JsonSerializable(typeof(RunHistory.Entry), TypeInfoPropertyName = "RunTimes")]
[JsonSerializable(typeof(Dictionary<string, RunHistory.Entry>), TypeInfoPropertyName = "RunTimesByName")]
internal sealed partial class SharedJson : JsonSerializerContext;

public static class Json
{
    /// The engine's and the backend's own spelling: camelCase.
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        TypeInfoResolver = Known,
    };

    /// Shiftbar's own files: the names as they are.
    internal static readonly JsonSerializerOptions Plain = new() { TypeInfoResolver = Known };
    internal static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, TypeInfoResolver = Known };

    /// The Windows app and the tests have a few more types, and look those up as they go.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Off in a native program.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Off in a native program.")]
    static IJsonTypeInfoResolver Known => JsonSerializer.IsReflectionEnabledByDefault
        ? JsonTypeInfoResolver.Combine(SharedJson.Default, new DefaultJsonTypeInfoResolver()) : SharedJson.Default;

    public static T Parse<T>(string json) => Read<T>(json, Options) ?? throw new JsonException("empty payload");

    public static T? Read<T>(string json, JsonSerializerOptions? how = null) => JsonSerializer.Deserialize(json, Of<T>(how));
    public static T? Read<T>(JsonElement json, JsonSerializerOptions? how = null) => json.Deserialize(Of<T>(how));
    public static string Write<T>(T value, JsonSerializerOptions? how = null) => JsonSerializer.Serialize(value, Of<T>(how));

    static JsonTypeInfo<T> Of<T>(JsonSerializerOptions? how) => (JsonTypeInfo<T>)(how ?? Plain).GetTypeInfo(typeof(T));

    /// `{"schemaVersion":1,"error":{...}}` on handled CLI errors.
    public static EngineError? TryError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("error", out var e) ? Read<EngineError>(e, Options) : null;
        }
        catch (JsonException) { return null; }
    }
}
