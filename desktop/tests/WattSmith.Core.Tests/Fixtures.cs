using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Tests;

internal static class Fixtures
{
    public static string Directory { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures");

    // The JSON shape of the TypeScript types: camelCase names with "FTP" in capitals,
    // and enums as camelCase strings.
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = new TypeScriptNames(),
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // The workouts behind docs/export-fixtures.
    public static IReadOnlyList<Workout> ExportWorkouts { get; } =
        JsonSerializer.Deserialize<List<Workout>>(Read("export-workouts.json"), Json)!;

    public static string Read(params string[] path) => File.ReadAllText(Path.Combine([Directory, .. path]));

    // Same keys and same values, numbers compared as numbers. A null and an absent key
    // are the same thing here: C# has no undefined.
    public static void AssertJsonEqual(JsonNode? expected, JsonNode? actual, string path)
    {
        switch (expected)
        {
            case JsonObject expectedObject when actual is JsonObject actualObject:
                Assert.Equal(PresentKeys(expectedObject), PresentKeys(actualObject));
                foreach (var key in PresentKeys(expectedObject)) AssertJsonEqual(expectedObject[key], actualObject[key], $"{path}.{key}");
                return;
            case JsonArray expectedArray when actual is JsonArray actualArray:
                Assert.True(expectedArray.Count == actualArray.Count, $"{path}: expected {expectedArray.Count} items, got {actualArray.Count}");
                for (var i = 0; i < expectedArray.Count; i++) AssertJsonEqual(expectedArray[i], actualArray[i], $"{path}[{i}]");
                return;
            default:
                Assert.True(
                    JsonNode.DeepEquals(expected, actual) || (AsNumber(expected) is { } number && number == AsNumber(actual)),
                    $"{path}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}");
                return;
        }
    }

    private static IEnumerable<string> PresentKeys(JsonObject node) =>
        node.Where(property => property.Value is not null).Select(property => property.Key).Order(StringComparer.Ordinal);

    private static double? AsNumber(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.Number ? JsonSerializer.Deserialize<double>(node) : null;

    private sealed class TypeScriptNames : JsonNamingPolicy
    {
        public override string ConvertName(string name) =>
            CamelCase.ConvertName(name).Replace("PercentFtp", "PercentFTP", StringComparison.Ordinal);
    }
}
