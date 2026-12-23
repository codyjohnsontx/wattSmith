using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WattSmith.Ftms.Codec;

namespace WattSmith.Ftms.Capture;

// A byte capture: raw notifications and reads recorded from a trainer. The JSON
// shape is copied from the TypeScript trainer layer on the fm/ws-pr4-bluetooth branch.
// Committed captures are named kickr-core-<firmware>.json and every
// test run decodes them.

public sealed record DeviceInformation
{
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? Firmware { get; init; }
    public string? Hardware { get; init; }
    public string? Software { get; init; }
}

public sealed record CaptureNotification(
    // A CharacteristicName.
    string Characteristic,
    string Hex,
    // Milliseconds since the recording started.
    [property: JsonPropertyName("tMs")] double TMs);

public sealed record CaptureFile(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Device,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DeviceInformation? DeviceInformation,
    string? RecordedAt,
    // The web app writes the browser's user agent; the desktop app writes its own name and version.
    string? UserAgent,
    IReadOnlyList<CaptureNotification> Notifications)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    // A browser's " (1)" suffix on a repeated download still matches.
    public static Regex FileNamePattern { get; } = new(@"^kickr-core-.+\.json$", RegexOptions.CultureInvariant);

    public static string FileName(string? firmware) =>
        $"kickr-core-{Regex.Replace(string.IsNullOrEmpty(firmware) ? "unknown" : firmware, "[^0-9A-Za-z.-]+", "_")}.json";

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    // Reads a capture, rejecting anything the recorder would not write.
    public static CaptureFile Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("Capture is not a JSON object.");
        if (root["notifications"] is not JsonArray notifications || notifications.Count == 0)
        {
            throw new FormatException("Capture has no notifications.");
        }
        for (var index = 0; index < notifications.Count; index++)
        {
            var n = notifications[index] as JsonObject;
            if (!IsString(n?["hex"]) || !IsNumber(n?["tMs"]) || !IsDecodableName(n?["characteristic"]))
            {
                throw new FormatException($"Capture notification {index} is malformed.");
            }
        }
        return root.Deserialize<CaptureFile>(JsonOptions) ?? throw new FormatException("Capture is empty.");
    }

    private static bool IsString(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String;

    private static bool IsNumber(JsonNode? node) => node?.GetValueKind() == JsonValueKind.Number;

    private static bool IsDecodableName(JsonNode? node) =>
        IsString(node) && CharacteristicDecoders.IsDecodable(node!.GetValue<string>());
}

public sealed class CaptureRecorder(double startedAtMs)
{
    private readonly List<CaptureNotification> notifications = [];

    public double StartedAtMs { get; } = startedAtMs;

    public IReadOnlyList<CaptureNotification> Notifications => notifications;

    // Keeps every value a decoder exists for; proprietary payloads such as the
    // Wahoo characteristic's have no oracle to test against.
    public void Add(string characteristic, ReadOnlySpan<byte> value, double atMs)
    {
        if (!CharacteristicDecoders.IsDecodable(characteristic)) return;
        notifications.Add(new CaptureNotification(characteristic, Hex.ToHex(value), JsMath.Round(atMs - StartedAtMs)));
    }

    public CaptureFile ToFile(string? device, DeviceInformation? deviceInformation, string recordedAt, string userAgent) =>
        new(device, deviceInformation, recordedAt, userAgent, [.. notifications]);
}
