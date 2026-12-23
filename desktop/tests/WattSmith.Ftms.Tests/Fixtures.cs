using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WattSmith.Ftms.Codec;

namespace WattSmith.Ftms.Tests;

internal static class Fixtures
{
    public static string Directory { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures");

    public static JsonObject Read(string fileName) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, fileName)))!.AsObject();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // The decoded value in the JSON shape the copied vectors use: camelCase names,
    // absent fields left out, enums as camelCase strings, statuses tagged by "type".
    public static JsonNode ToJson(object decoded)
    {
        var type = decoded is FitnessMachineStatus ? typeof(FitnessMachineStatus) : decoded.GetType();
        return JsonSerializer.SerializeToNode(decoded, type, Options)!;
    }

    // The same equality the original TypeScript tests used (toEqual): same keys, same
    // values, numbers compared as numbers.
    public static void AssertJsonEqual(JsonNode? expected, JsonNode? actual, string path = "$")
    {
        switch (expected)
        {
            case null:
                Assert.True(actual is null, $"{path}: expected null, got {actual?.ToJsonString()}");
                return;
            case JsonObject expectedObject:
                var actualObject = Assert.IsType<JsonObject>(actual, exactMatch: false);
                Assert.Equal(
                    expectedObject.Select(p => p.Key).Order(StringComparer.Ordinal),
                    actualObject.Select(p => p.Key).Order(StringComparer.Ordinal));
                foreach (var (key, value) in expectedObject) AssertJsonEqual(value, actualObject[key], $"{path}.{key}");
                return;
            case JsonArray expectedArray:
                var actualArray = Assert.IsType<JsonArray>(actual, exactMatch: false);
                Assert.True(expectedArray.Count == actualArray.Count, $"{path}: expected {expectedArray.Count} items, got {actualArray.Count}");
                for (var i = 0; i < expectedArray.Count; i++) AssertJsonEqual(expectedArray[i], actualArray[i], $"{path}[{i}]");
                return;
            default:
                Assert.NotNull(actual);
                var kind = expected.GetValueKind();
                Assert.True(kind == actual.GetValueKind(), $"{path}: expected {expected.ToJsonString()}, got {actual.ToJsonString()}");
                if (kind == JsonValueKind.Number)
                {
                    Assert.True(expected.GetValue<double>() == actual.GetValue<double>(),
                        $"{path}: expected {expected.ToJsonString()}, got {actual.ToJsonString()}");
                }
                else
                {
                    Assert.True(expected.ToJsonString() == actual.ToJsonString(),
                        $"{path}: expected {expected.ToJsonString()}, got {actual.ToJsonString()}");
                }
                return;
        }
    }
}
