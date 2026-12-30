using System.Text.Json;
using System.Text.Json.Nodes;
using WattSmith.Core.Ride;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Tests;

// Replays the rides recorded from the TypeScript engine. After every event the state
// and the trainer commands must be the same, and at the end the recorded rows.
// `npm run generate:engine-replays` in the repository root writes the files, and the
// website's tests fail when they are out of date.
public class EngineReplayTests
{
    public static TheoryData<string> Files =>
        [.. Directory.EnumerateFiles(Path.Combine(Fixtures.Directory, "ride-engine")).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(Files))]
    public void GivesTheSameStatesCommandsAndRows(string fileName)
    {
        var replay = JsonNode.Parse(Fixtures.Read("ride-engine", fileName))!.AsObject();
        var ftp = replay["ftp"].Deserialize<double>();
        var workout = replay["workout"].Deserialize<Workout>(Fixtures.Json)!;
        var options = replay["options"].Deserialize<EngineOptions>(Fixtures.Json)!;

        var state = RideReducer.Create(Timeline.Build(workout, ftp), ftp, options);
        var expected = replay["initial"]!.AsObject();
        Fixtures.AssertJsonEqual(expected, ToJson(state), "initial");

        foreach (var step in replay["steps"]!.AsArray())
        {
            state = RideReducer.Reduce(state, ReadEvent(step!["event"]!));
            foreach (var (field, value) in step["changed"]!.AsObject()) expected[field] = value?.DeepClone();
            Fixtures.AssertJsonEqual(expected, ToJson(state), $"after {step["event"]!.ToJsonString()}");
        }

        Fixtures.AssertJsonEqual(replay["rows"], JsonSerializer.SerializeToNode(state.Recorder.Rows, Fixtures.Json), "rows");
    }

    [Fact]
    public void CoversTheRidesThePortMustMatch() => Assert.Equal(
        ["auto-pause.json", "bias.json", "free-ride.json", "options.json", "pause-resume.json", "ramp.json", "skip-back-extend.json", "steps.json", "trainer-drop.json"],
        Files.Select(row => row.Data));

    private static RideEvent ReadEvent(JsonNode node)
    {
        var nowMs = node["nowMs"].Deserialize<double>();
        T Field<T>(string name) => node[name].Deserialize<T>(Fixtures.Json)!;
        return (string?)node["type"] switch
        {
            "tick" => new TickEvent(nowMs),
            "sample" => new SampleEvent(nowMs, node.Deserialize<TrainerSample>(Fixtures.Json)!),
            "command" => new CommandEvent(nowMs, Field<RideCommand>("command")),
            "ftpBias" => new FtpBiasEvent(nowMs, Field<double>("percent")),
            "ergMode" => new ErgModeEvent(nowMs, Field<bool>("enabled")),
            "trainerStatus" => new TrainerStatusEvent(nowMs, Field<TrainerStatus>("status")),
            var type => throw new InvalidDataException($"Unknown event type {type}."),
        };
    }

    // The state as the replay files write it.
    private static JsonObject ToJson(RideState state)
    {
        var node = JsonSerializer.SerializeToNode(state with { Recorder = RecorderState.Empty, TrainerCommands = [] }, Fixtures.Json)!.AsObject();
        node.Remove("recorder");
        node["rowCount"] = state.Recorder.Rows.Count;
        node["bucket"] = JsonSerializer.SerializeToNode(state.Recorder.Bucket, Fixtures.Json);
        node["trainerCommands"] = new JsonArray([.. state.TrainerCommands.Select(ToJson)]);
        foreach (var warning in node["warnings"]!.AsArray()) warning!["type"] = "clockGap";
        // The original marks only the segments a rider added.
        foreach (var segment in node["timeline"]!.AsArray())
        {
            if (!(bool)segment!["synthetic"]!) segment.AsObject().Remove("synthetic");
        }

        // What the original does not have: the two pacing options, which must be off
        // here, and the field only they read.
        Assert.Equal((0, 0), (state.Options.ErgRampMinIntervalMs, state.Options.ErgQuietBeforeChangeMs));
        node["options"]!.AsObject().Remove("ergRampMinIntervalMs");
        node["options"]!.AsObject().Remove("ergQuietBeforeChangeMs");
        node["erg"]!.AsObject().Remove("lastSentSegmentIndex");
        return node;
    }

    private static JsonNode ToJson(TrainerCommand command) => command switch
    {
        SetTargetPowerCommand target => new JsonObject { ["type"] = "setTargetPower", ["watts"] = target.Watts },
        SetErgModeCommand mode => new JsonObject { ["type"] = "setErgMode", ["enabled"] = mode.Enabled },
        _ => throw new ArgumentException($"Unknown command {command}."),
    };
}
