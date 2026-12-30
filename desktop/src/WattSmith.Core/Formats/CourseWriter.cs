using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Formats;

// Writes a workout as .erg (watts) or .mrc (% of FTP), the same bytes as the website's
// export. Ported from src/lib/workout/exportErg.ts and exportMrc.ts.
public static partial class CourseWriter
{
    public static string WriteErg(Workout workout, RangeStrategy rangeStrategy = RangeStrategy.Midpoint) =>
        Write(workout, rangeStrategy, "erg", [Invariant($"FTP = {workout.Ftp}"), "MINUTES\tWATTS"], s => (s.StartWatts, s.EndWatts));

    public static string WriteMrc(Workout workout, RangeStrategy rangeStrategy = RangeStrategy.Midpoint) =>
        Write(workout, rangeStrategy, "mrc", ["MINUTES PERCENT"], s => (JsMath.Round(s.StartPercentFtp), JsMath.Round(s.EndPercentFtp)));

    // The workout's name as a file name without extension.
    public static string FileNameFor(Workout workout)
    {
        var name = NotInFileNames().Replace(workout.Name.Normalize(NormalizationForm.FormKD), "").Trim();
        name = Separators().Replace(name, "_");
        return name.Length > 0 ? name : "wattsmith_workout";
    }

    private static string Write(
        Workout workout,
        RangeStrategy rangeStrategy,
        string extension,
        string[] units,
        Func<FlattenedSegment, (double Start, double End)> valuesOf)
    {
        List<string> lines =
        [
            "[COURSE HEADER]",
            "VERSION = 2",
            "UNITS = ENGLISH",
            $"DESCRIPTION = {(workout.Description.Length > 0 ? workout.Description : workout.Name)}",
            $"FILE NAME = {FileNameFor(workout).ToLowerInvariant()}.{extension}",
            .. units,
            "[END COURSE HEADER]",
            "[COURSE DATA]",
        ];
        foreach (var segment in Flattener.Flatten(workout, rangeStrategy))
        {
            var (start, end) = valuesOf(segment);
            lines.Add(Invariant($"{segment.StartSeconds / 60:F3}\t{start}"));
            lines.Add(Invariant($"{segment.EndSeconds / 60:F3}\t{end}"));
        }
        lines.Add("[END COURSE DATA]");

        var cues = Cues.Collect(workout);
        if (cues.Count > 0)
        {
            lines.Add("[COURSE TEXT]");
            foreach (var cue in cues)
            {
                lines.Add(Invariant($"{JsMath.Round(cue.AtSeconds)}\t{ImportText.CollapseWhitespace(cue.Text)}\t{Math.Max(1, JsMath.Round(cue.DurationSeconds))}"));
            }
            lines.Add("[END COURSE TEXT]");
        }
        return string.Join('\n', lines) + "\n";
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"[^a-zA-Z0-9_\s-]")]
    private static partial Regex NotInFileNames();

    // Runs of spaces become one underscore, and so do runs of underscores.
    [GeneratedRegex(@"[\s_]+")]
    private static partial Regex Separators();
}
