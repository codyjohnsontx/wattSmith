using System.Text.RegularExpressions;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Formats;

// Reads .zwo, .erg and .mrc workout files. Ported from src/lib/ride/formats and
// src/lib/ride/importFile.ts.
public static partial class WorkoutImporter
{
    // Picks a parser by file content first and extension second, because files arrive
    // misnamed. Never throws: every failure is a readable error.
    public static ImportResult Import(Stream file, ImportOptions options)
    {
        try
        {
            return Read(file, options);
        }
        catch (ImportException e)
        {
            return new ImportResult.Failed(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ImportResult.Failed("The file could not be read.");
        }
        catch (Exception)
        {
            return new ImportResult.Failed("The file could not be read as a workout.");
        }
    }

    private static ImportResult.Imported Read(Stream file, ImportOptions options)
    {
        var warnings = new List<string>();
        // One byte more than allowed tells a file at the limit from one over it.
        var buffer = new byte[ImportLimits.MaxBytes + 1];
        var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length > ImportLimits.MaxBytes) throw new ImportException("The file is too large to be a workout (limit 1 MB).");

        var text = ImportText.Decode(buffer.AsSpan(0, length), warnings);
        if (string.IsNullOrWhiteSpace(text)) throw new ImportException("The file is empty.");

        var extension = ExtensionOf(options.FileName);
        var head = text[..Math.Min(text.Length, 4096)];
        var isZwo = ZwoRoot().IsMatch(head);
        if (!isZwo && !CourseSection().IsMatch(head))
        {
            if (extension is null) throw new ImportException("This does not look like a .zwo, .erg or .mrc workout file.");
            isZwo = extension == WorkoutFileFormat.Zwo;
        }

        var (format, draft) = isZwo
            ? (WorkoutFileFormat.Zwo, ZwoImporter.Parse(text, options, warnings))
            : CourseImporter.Parse(text, options, extension, warnings);
        var workout = Finish(draft, warnings);
        if (extension is { } named && named != format)
        {
            warnings.Insert(0, $"The file is named {Suffix(named)} but contains a {Suffix(format)} workout; read it as {Suffix(format)}.");
        }
        return new ImportResult.Imported(format, workout, warnings);
    }

    // "fixture_long_ride.erg" -> "fixture long ride"
    internal static string NameFromFileName(string? fileName)
    {
        if (fileName is null) return "";
        var name = fileName[(fileName.LastIndexOfAny(['/', '\\']) + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1) name = name[..dot];
        return Underscores().Replace(name, " ").Trim();
    }

    private static WorkoutFileFormat? ExtensionOf(string? fileName) =>
        Path.GetExtension(fileName?.Trim())?.ToLowerInvariant() switch
        {
            ".zwo" => WorkoutFileFormat.Zwo,
            ".erg" => WorkoutFileFormat.Erg,
            ".mrc" => WorkoutFileFormat.Mrc,
            _ => null,
        };

    private static string Suffix(WorkoutFileFormat format) => format switch
    {
        WorkoutFileFormat.Zwo => ".zwo",
        WorkoutFileFormat.Erg => ".erg",
        _ => ".mrc",
    };

    // Checks a parser's draft against the caps, gives its steps and cues ids, and
    // validates it. A workout that is still not valid is an error, never handed on.
    private static Workout Finish(Workout draft, List<string> warnings)
    {
        if (draft.Blocks.Count == 0) throw new ImportException("The file has no workout blocks with a duration.");

        var segments = draft.Blocks.Sum(SegmentCount);
        if (segments > ImportLimits.MaxSegments)
        {
            throw new ImportException($"The workout expands to {segments} segments; WattSmith imports at most {ImportLimits.MaxSegments}.");
        }
        var cues = draft.Cues.Count + draft.Blocks.Sum(CueCount);
        if (cues > ImportLimits.MaxCues)
        {
            throw new ImportException($"The workout has {cues} text events; WattSmith imports at most {ImportLimits.MaxCues}.");
        }
        var seconds = draft.Blocks.Sum(Seconds);
        if (seconds > ImportLimits.MaxSeconds)
        {
            throw new ImportException("The workout is longer than 24 hours, which WattSmith does not import.");
        }
        if (seconds > ImportLimits.LongWorkoutSeconds) warnings.Add("The workout is longer than 8 hours.");

        var nextId = 0;
        string Id(string prefix) => $"imported-{prefix}-{++nextId}";
        List<WorkoutCue> WithCueIds(IReadOnlyList<WorkoutCue> from) => [.. from.Select(cue => cue with { Id = Id("cue") })];
        WorkoutStep WithIds(WorkoutStep step) => step with
        {
            Id = Id("step"),
            Children = [.. step.Children.Select(WithIds)],
            Cues = WithCueIds(step.Cues),
        };

        var name = draft.Name.Trim();
        var workout = draft with
        {
            Name = Shorten(name.Length > 0 ? name : "Imported workout", ImportLimits.MaxNameLength, "The workout name", warnings),
            Description = Shorten(draft.Description.Trim(), ImportLimits.MaxDescriptionLength, "The description", warnings),
            Ftp = JsMath.Round(draft.Ftp),
            Blocks = [.. draft.Blocks.Select(WithIds)],
            Cues = WithCueIds(draft.Cues),
        };
        if (WorkoutValidator.Validate(workout).FirstOrDefault(issue => issue.Severity == IssueSeverity.Error) is { } error)
        {
            throw new ImportException($"The imported workout is not valid: {error.Message}");
        }
        return workout;
    }

    private static long SegmentCount(WorkoutStep step) =>
        step.Type == WorkoutStepType.Repeat ? step.Children.Sum(SegmentCount) * Flattener.RepeatCountOf(step) : 1;

    private static long CueCount(WorkoutStep step) =>
        step.Cues.Count + step.Children.Sum(CueCount) * Flattener.RepeatCountOf(step);

    private static double Seconds(WorkoutStep step) =>
        step.Type == WorkoutStepType.Repeat
            ? step.Children.Sum(Seconds) * Flattener.RepeatCountOf(step)
            : step.DurationSeconds ?? 0;

    private static string Shorten(string text, int max, string what, List<string> warnings)
    {
        if (text.Length <= max) return text;
        warnings.Add($"{what} was longer than {max} characters and was shortened.");
        return $"{ImportText.Truncate(text, max - 1).TrimEnd()}…";
    }

    [GeneratedRegex(@"<\s*workout_file[\s>]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ZwoRoot();

    [GeneratedRegex(@"\[\s*course\s+(header|data)\s*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CourseSection();

    [GeneratedRegex("_+")]
    private static partial Regex Underscores();
}
