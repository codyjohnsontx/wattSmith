using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Formats;

// Reader for Zwift .zwo workouts. There is no official spec; element and attribute
// behavior follows the empirical reference built from Zwift's own files
// (github.com/h4l/zwift-workout-file-reference). Names are compared without regard to
// case because hand-edited files vary.
internal sealed partial class ZwoImporter
{
    private const double DefaultCueSeconds = 10;

    // The placeholder target of a free-ride block, for charts and exports.
    private const double FreeRidePercent = 60;

    // Zwift zone numbers map onto the midpoint of the matching WattSmith zone. Zwift has
    // no sweet-spot zone, so its zones skip that band.
    private static readonly string[] ZwiftZoneIds = ["recovery", "endurance", "tempo", "threshold", "vo2", "anaerobic", "anaerobic"];

    private readonly List<string> warnings;
    private readonly HashSet<string> seenUnsupported = [];
    private readonly List<string> unsupported = [];

    private ZwoImporter(List<string> warnings) => this.warnings = warnings;

    private enum Pair
    {
        Ramp,
        Range,
    }

    // The attribute names of one side of a block: a single power, a low and high pair,
    // and a zone number.
    private sealed record PowerNames(string Single, string Low, string High, string Zone);

    public static Workout Parse(string text, ImportOptions options, List<string> warnings) =>
        new ZwoImporter(warnings).Read(ParseTree(text.Trim('\uFEFF', ' ', '\t', '\r', '\n'), warnings), options);

    private static XmlElement ParseTree(string text, List<string> warnings)
    {
        // .zwo files never need a document type. The XML reader refuses one as well; this
        // gives the readable message.
        if (text.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportException("The file declares a DOCTYPE or entities, which .zwo files never use; it was not read.");
        }

        try
        {
            return ImportXml.Parse(text);
        }
        catch (XmlException e)
        {
            if (BareAmpersand().IsMatch(text))
            {
                try
                {
                    var root = ImportXml.Parse(BareAmpersand().Replace(text, "&amp;"));
                    warnings.Add("The file has unescaped & characters; they were read as text.");
                    return root;
                }
                catch (XmlException)
                {
                    // The first message is about the file as it is.
                }
            }
            throw new ImportException($"The file is not valid XML: {ImportText.Truncate(e.Message, 200)}");
        }
    }

    private Workout Read(XmlElement root, ImportOptions options)
    {
        if (!root.IsNamed("workout_file"))
        {
            throw new ImportException($"Expected a <workout_file> document but found <{ImportText.Truncate(root.Name, 80)}>.");
        }

        var sportType = TextOf(root.Child("sporttype"));
        if (sportType.Length > 0 && !sportType.Equals("bike", StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportException("WattSmith imports bike workouts only.");
        }
        if (TextOf(root.Child("durationtype")).Equals("distance", StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportException("WattSmith imports time-based bike workouts only; this workout uses distance.");
        }

        var workouts = root.Children.FindAll(child => child.IsNamed("workout"));
        if (workouts.Count == 0) throw new ImportException("The file has no <workout> section.");
        if (workouts.Count > 1) warnings.Add($"The file has {workouts.Count} <workout> sections; imported the first.");

        var blocks = new List<WorkoutStep>();
        var cues = new List<WorkoutCue>();
        var blockNumber = 0;
        foreach (var child in workouts[0].Children)
        {
            if (IsTextEvent(child))
            {
                if (ReadCue(child, "The workout") is { } cue) cues.Add(cue);
            }
            else if (ReadBlock(child, ++blockNumber) is { } block)
            {
                blocks.Add(block);
            }
        }

        var author = TextOf(root.Child("author"));
        var tags = (root.Child("tags")?.Children ?? [])
            .Select(tag => tag.Attributes.Find(a => a.Key.Equals("name", StringComparison.OrdinalIgnoreCase)).Value?.Trim())
            .Where(tag => !string.IsNullOrEmpty(tag))
            .ToList();
        string[] description =
        [
            TextOf(root.Child("description")),
            author.Length > 0 ? $"Author: {author}" : "",
            tags.Count > 0 ? $"Tags: {string.Join(", ", tags)}" : "",
        ];

        var ftpOverride = TextOf(root.Child("ftpoverride"));
        if (ftpOverride.Length > 0) AddUnsupported($"ftpOverride ({ftpOverride} W; set your FTP manually if you want it)");
        if (unsupported.Count > 0) warnings.Add($"Unsupported attributes ignored: {string.Join(", ", unsupported)}.");

        var name = TextOf(root.Child("name"));
        return new()
        {
            Id = options.WorkoutId,
            Name = name.Length > 0 ? name : WorkoutImporter.NameFromFileName(options.FileName),
            Description = string.Join("\n\n", description.Where(part => part.Length > 0)),
            Ftp = options.FallbackFtp,
            Blocks = blocks,
            Cues = cues,
        };
    }

    private WorkoutStep? ReadBlock(XmlElement element, int number)
    {
        var where = $"<{element.Name}> block {number}";
        switch (element.Name.ToLowerInvariant())
        {
            case "intervalst":
                return ReadIntervals(element, where);
            case "warmup":
                return ReadSimple(element, where, WorkoutStepType.Warmup, "Warmup", Pair.Ramp);
            case "cooldown":
                return ReadSimple(element, where, WorkoutStepType.Cooldown, "Cooldown", Pair.Ramp);
            case "ramp":
                return ReadSimple(element, where, WorkoutStepType.Steady, "Ramp", Pair.Ramp);
            case "steadystate" or "solidstate":
                return ReadSimple(element, where, WorkoutStepType.Steady, "Steady", Pair.Range);
            case "freeride":
                return ReadFreeRide(element, where, "Free ride", "free ride block, no ERG target.");
            case "maxeffort":
                return ReadFreeRide(element, where, "Max effort", "max effort has no meaning under ERG; imported as a free ride block with no ERG target.");
            default:
                warnings.Add($"{where}: unsupported element, skipped.");
                return null;
        }
    }

    private WorkoutStep? ReadSimple(XmlElement element, string where, WorkoutStepType type, string label, Pair pair)
    {
        var attributes = AttributesOf(element, "duration", "power", "powerlow", "powerhigh", "zone");
        if (ReadDuration(Number(attributes, "duration"), where) is not { } seconds) return null;
        var step = WithTarget(Step(type, label, seconds), attributes, new("power", "powerlow", "powerhigh", "zone"), where, pair);
        if (step is null)
        {
            warnings.Add($"{where} has no power target; the block was skipped.");
            return null;
        }
        return step with { Cues = ReadBlockCues(element, where) };
    }

    private WorkoutStep? ReadFreeRide(XmlElement element, string where, string label, string note)
    {
        var attributes = AttributesOf(element, "duration");
        if (ReadDuration(Number(attributes, "duration"), where) is not { } seconds) return null;
        warnings.Add($"{where}: {note}");
        return Step(WorkoutStepType.Steady, label, seconds) with
        {
            TargetMode = TargetMode.Single,
            TargetPercentFtp = FreeRidePercent,
            ErgEnabled = false,
            Cues = ReadBlockCues(element, where),
        };
    }

    private WorkoutStep? ReadIntervals(XmlElement element, string where)
    {
        var attributes = AttributesOf(
            element,
            "repeat", "onduration", "offduration", "onpower", "offpower",
            "poweronlow", "poweronhigh", "powerofflow", "poweroffhigh", "poweronzone", "poweroffzone");
        if (ReadDuration(Number(attributes, "onduration"), $"{where} (on)") is not { } onSeconds) return null;

        var repeats = JsMath.Round(Number(attributes, "repeat") ?? 1);
        if (repeats < 1)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture, $"{where} repeats {repeats:0} times; imported as 1."));
            repeats = 1;
        }
        if (repeats > ImportLimits.MaxRepeatCount)
        {
            throw new ImportException(string.Create(CultureInfo.InvariantCulture, $"{where} repeats {repeats} times; WattSmith imports at most {ImportLimits.MaxRepeatCount}."));
        }

        var on = WithTarget(
            Step(WorkoutStepType.Steady, "On", onSeconds), attributes, new("onpower", "poweronlow", "poweronhigh", "poweronzone"), $"{where} (on)", Pair.Ramp);
        if (on is null)
        {
            warnings.Add($"{where} (on) has no power target; the block was skipped.");
            return null;
        }

        var offSeconds = JsMath.Round(Number(attributes, "offduration") ?? 0);
        WorkoutStep? off = null;
        if (offSeconds > 0)
        {
            off = WithTarget(
                Step(WorkoutStepType.Recovery, "Off", offSeconds), attributes, new("offpower", "powerofflow", "poweroffhigh", "poweroffzone"), $"{where} (off)", Pair.Ramp);
            if (off is null) warnings.Add($"{where} (off) has no power target; the off part was dropped.");
        }

        // Zwift repeats a text event's offset in every repetition, which is how a cue on
        // a repeat's child behaves here too.
        List<WorkoutCue> onCues = [], offCues = [], repeatCues = [];
        foreach (var cue in ReadBlockCues(element, where))
        {
            if (cue.AtSeconds < onSeconds)
            {
                onCues.Add(cue);
            }
            else if (offSeconds > 0 && off is null)
            {
                warnings.Add(string.Create(CultureInfo.InvariantCulture, $"{where} text event at {cue.AtSeconds} s was timed against the dropped off part; skipped."));
            }
            else if (off is not null && cue.AtSeconds < onSeconds + offSeconds)
            {
                offCues.Add(cue with { AtSeconds = cue.AtSeconds - onSeconds });
            }
            else
            {
                repeatCues.Add(cue);
            }
        }

        on = on with { Cues = onCues };
        return new()
        {
            Id = "",
            Type = WorkoutStepType.Repeat,
            Label = "Intervals",
            RepeatCount = (int)repeats,
            Children = off is null ? [on] : [on, off with { Cues = offCues }],
            Cues = repeatCues,
        };
    }

    // Ids come once the whole file is read.
    private static WorkoutStep Step(WorkoutStepType type, string label, double seconds) =>
        new() { Id = "", Type = type, Label = label, DurationSeconds = seconds };

    // The step with its target, or null when the block has none.
    private WorkoutStep? WithTarget(WorkoutStep step, Dictionary<string, string> attributes, PowerNames names, string where, Pair pair)
    {
        WorkoutStep Single(double percent) => step with { TargetMode = TargetMode.Single, TargetPercentFtp = percent };

        var low = Number(attributes, names.Low);
        var high = Number(attributes, names.High);
        var single = Number(attributes, names.Single);

        if (pair == Pair.Range && single is { } power)
        {
            if (low is not null || high is not null)
            {
                warnings.Add($"{where} has both Power and PowerLow/PowerHigh; used Power and ignored the pair.");
            }
            return Single(ToPercent(power, where));
        }

        if (low is { } from && high is { } to)
        {
            var start = ToPercent(from, where);
            var end = ToPercent(to, where);
            if (start == end) return Single(start);
            // A ramp is never sorted: PowerLow is where it starts.
            return pair == Pair.Ramp
                ? step with { TargetMode = TargetMode.Ramp, StartPercentFtp = start, EndPercentFtp = end }
                : step with { TargetMode = TargetMode.Range, MinPercentFtp = Math.Min(start, end), MaxPercentFtp = Math.Max(start, end) };
        }

        if ((single ?? low ?? high) is { } only) return Single(ToPercent(only, where));

        if (Number(attributes, names.Zone) is { } zone && ZoneMidpoint(zone) is { } zonePercent)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture, $"{where} uses Zwift zone {zone}; set to {zonePercent}% FTP."));
            return Single(zonePercent);
        }
        return null;
    }

    // Rounded to a whole percent. The open-ended bottom and top zones are bounded at 40 %
    // and 150 % so their midpoints stay rideable.
    private static double? ZoneMidpoint(double zoneNumber)
    {
        var number = JsMath.Round(zoneNumber);
        if (number < 1 || number > ZwiftZoneIds.Length) return null;
        var index = Zones.All.ToList().FindIndex(zone => zone.Id == ZwiftZoneIds[(int)number - 1]);
        var low = index == 0 ? 40 : Math.Ceiling(Zones.All[index - 1].Max);
        var high = double.IsFinite(Zones.All[index].Max) ? JsMath.Round(Zones.All[index].Max) : 150;
        return JsMath.Round((low + high) / 2);
    }

    private double ToPercent(double fraction, string where)
    {
        if (fraction < 0) throw new ImportException($"{where} has a negative power target.");
        if (fraction > 3) warnings.Add($"{where} has a target above 300% FTP; check it before riding.");
        return ImportText.RoundPercent(fraction * 100);
    }

    private double? ReadDuration(double? value, string where)
    {
        var seconds = JsMath.Round(value ?? 0);
        if (seconds > 0) return seconds;
        warnings.Add($"{where} has no duration and was skipped.");
        return null;
    }

    private static bool IsTextEvent(XmlElement element) => element.IsNamed("textevent") || element.IsNamed("textnotification");

    private List<WorkoutCue> ReadBlockCues(XmlElement element, string where) =>
        [.. element.Children.Where(IsTextEvent).Select(child => ReadCue(child, where)).OfType<WorkoutCue>()];

    private WorkoutCue? ReadCue(XmlElement element, string where)
    {
        var attributes = AttributesOf(element, "timeoffset", "message", "duration", "y");
        var text = ImportText.CollapseWhitespace(attributes.GetValueOrDefault("message", ""));
        if (Number(attributes, "timeoffset") is not { } offset || offset < 0 || text.Length == 0)
        {
            warnings.Add($"{where} has a text event without a time offset or message; it was skipped.");
            return null;
        }
        var seconds = JsMath.Round(Number(attributes, "duration") ?? 0);
        return new("", JsMath.Round(offset), ImportText.Truncate(text, ImportLimits.MaxCueTextLength), seconds > 0 ? seconds : DefaultCueSeconds);
    }

    private static string TextOf(XmlElement? element) => element is null ? "" : ImportText.CollapseWhitespace(element.Text);

    // The attributes by lower-case name. Those not in `known` are reported at the end.
    private Dictionary<string, string> AttributesOf(XmlElement element, params ReadOnlySpan<string> known)
    {
        var map = new Dictionary<string, string>();
        foreach (var (name, value) in element.Attributes)
        {
            var lower = name.ToLowerInvariant();
            map[lower] = value;
            if (!known.Contains(lower)) AddUnsupported(name);
        }
        return map;
    }

    private void AddUnsupported(string name)
    {
        if (seenUnsupported.Add(name)) unsupported.Add(name);
    }

    private static double? Number(Dictionary<string, string> attributes, string name) =>
        attributes.TryGetValue(name, out var text) && !string.IsNullOrWhiteSpace(text) && ImportText.Number(text) is var value && double.IsFinite(value)
            ? value
            : null;

    [GeneratedRegex("&(?!(?:[a-zA-Z][a-zA-Z0-9]*|#[0-9]+|#x[0-9a-fA-F]+);)")]
    private static partial Regex BareAmpersand();
}
