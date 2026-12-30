using System.Globalization;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Formats;

// Reader for the .erg (watts) and .mrc (% of FTP) course formats. Behavior follows the
// most permissive reader in the wild, GoldenCheetah's ErgFile.cpp: rows are points on a
// piecewise-linear power line, so two rows at the same minute are a step and rows at
// different minutes are a ramp. The website's exporters write exactly that shape.
internal static class CourseImporter
{
    private const double DefaultCueSeconds = 10;
    private const double MaxWatts = 3000;
    private const double MaxPercent = 300;
    private const int MaxRows = ImportLimits.MaxSegments * 2;

    private static readonly string[] DistanceAxes = ["MILES", "KM", "KILOMETERS", "METERS", "DISTANCE"];

    private enum Section
    {
        None,
        Header,
        Data,
        Text,
        Unknown,
    }

    private enum Units
    {
        Watts,
        Percent,
    }

    private readonly record struct Row(double Minutes, double Value, int Line, double Seconds = 0);

    private sealed class Sections
    {
        public string Description { get; set; } = "";
        public Units? Units { get; set; }
        public double? Ftp { get; set; }
        public bool HasData { get; set; }
        public List<Row> Data { get; } = [];
        public List<(int Line, string Raw)> Text { get; } = [];
    }

    // The extension tells the units when the file does not.
    public static (WorkoutFileFormat Format, Workout Workout) Parse(
        string text,
        ImportOptions options,
        WorkoutFileFormat? extension,
        List<string> warnings)
    {
        var sections = ReadSections(text.TrimStart('\uFEFF'), warnings);
        if (!sections.HasData) throw new ImportException("No [COURSE DATA] section was found.");

        var units = sections.Units ?? GuessUnits(sections, extension, warnings);
        var ftp = options.FallbackFtp;
        if (units == Units.Watts)
        {
            if (sections.Ftp is { } fileFtp)
            {
                ftp = fileFtp;
            }
            else
            {
                warnings.Add(Invariant($"This file has watt targets and no FTP; scaled using your FTP of {ftp} W. Check the targets before riding."));
            }
        }

        var points = CleanPoints(sections.Data, warnings);
        var blocks = Classify(ReadBlocks(points, units, ftp, warnings));
        var name = WorkoutImporter.NameFromFileName(options.FileName);
        return (units == Units.Watts ? WorkoutFileFormat.Erg : WorkoutFileFormat.Mrc, new()
        {
            Id = options.WorkoutId,
            Name = name.Length > 0 ? name : sections.Description,
            Description = sections.Description,
            Ftp = ftp,
            Blocks = blocks,
            Cues = ReadCues(sections.Text, JsMath.Round(sections.Data[0].Minutes * 60), warnings),
        });
    }

    private static Units GuessUnits(Sections sections, WorkoutFileFormat? extension, List<string> warnings)
    {
        var fromExtension = extension is WorkoutFileFormat.Erg or WorkoutFileFormat.Mrc;
        var watts = fromExtension ? extension == WorkoutFileFormat.Erg : sections.Ftp is not null;
        var source = fromExtension ? $" from the {(watts ? ".erg" : ".mrc")} extension" : "";
        warnings.Add($"The file has no unit line; read targets as {(watts ? "watts" : "% of FTP")}{source}.");
        return watts ? Units.Watts : Units.Percent;
    }

    private static Sections ReadSections(string text, List<string> warnings)
    {
        var result = new Sections();
        var section = Section.None;
        var unknown = new HashSet<string>();
        var number = 0;
        foreach (var raw in text.Split(["\r\n", "\r", "\n"], StringSplitOptions.None))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == ';') continue;

            if (line.Length > 2 && line[0] == '[' && line[^1] == ']')
            {
                var name = ImportText.CollapseWhitespace(line[1..^1]).ToUpperInvariant();
                section = name switch
                {
                    _ when name.StartsWith("END", StringComparison.Ordinal) => Section.None,
                    "COURSE HEADER" => Section.Header,
                    "COURSE DATA" => Section.Data,
                    "COURSE TEXT" => Section.Text,
                    _ => Section.Unknown,
                };
                result.HasData |= section == Section.Data;
                if (section == Section.Unknown) unknown.Add(name);
                continue;
            }

            switch (section)
            {
                case Section.Header:
                    ReadHeaderLine(line, number, result);
                    break;
                case Section.Data:
                    if (result.Data.Count >= MaxRows) throw new ImportException($"The file has more than {MaxRows} data rows.");
                    result.Data.Add(ReadRow(line, number));
                    break;
                case Section.Text:
                    result.Text.Add((number, raw));
                    break;
            }
        }

        if (unknown.Count > 0) warnings.Add($"Ignored unknown sections: {string.Join(", ", unknown)}.");
        return result;
    }

    private static void ReadHeaderLine(string line, int number, Sections result)
    {
        var equals = line.IndexOf('=');
        if (equals > 0)
        {
            var value = line[(equals + 1)..].Trim();
            switch (line[..equals].TrimEnd().ToUpperInvariant())
            {
                case "DESCRIPTION":
                    result.Description = value;
                    break;
                case "FTP" when ImportText.Number(value) is var ftp && double.IsFinite(ftp) && ftp > 0:
                    result.Ftp = ftp;
                    break;
            }
            return;
        }

        // The unit line, such as "MINUTES WATTS". Other bare header lines are ignored.
        var words = line.ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 2) return;
        if (DistanceAxes.Contains(words[0]))
        {
            throw new ImportException($"Line {number}: {ImportText.Quote(line)} is a distance-based course. WattSmith imports time-based workouts only.");
        }
        if (words[0] != "MINUTES") return;
        result.Units = words.ElementAtOrDefault(1) switch
        {
            "WATTS" => Units.Watts,
            "PERCENT" or "FTP" => Units.Percent,
            _ => throw new ImportException($"Line {number}: unknown unit line {ImportText.Quote(line)}."),
        };
    }

    private static Row ReadRow(string line, int number)
    {
        var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (columns.Length > 2)
        {
            throw new ImportException($"Line {number}: {ImportText.Quote(line)} has more than two columns. WattSmith reads \"minutes value\" rows only.");
        }
        var minutes = ImportText.Number(columns[0]);
        var value = columns.Length == 2 ? ImportText.Number(columns[1].EndsWith('%') ? columns[1][..^1] : columns[1]) : double.NaN;
        if (!double.IsFinite(minutes) || !double.IsFinite(value))
        {
            throw new ImportException($"Line {number}: expected \"minutes value\" but found {ImportText.Quote(line)}.");
        }
        return new(minutes, value, number);
    }

    // Collapses the rows into ordered points in seconds, dropping duplicate rows the way
    // GoldenCheetah does.
    private static List<Row> CleanPoints(List<Row> rows, List<string> warnings)
    {
        if (rows.Count < 2) throw new ImportException("The [COURSE DATA] section needs at least two rows.");

        var shift = rows[0].Minutes;
        if (shift != 0)
        {
            warnings.Add(Invariant($"Line {rows[0].Line}: the first row starts at {shift} minutes; the workout was shifted to start at 0."));
        }

        var cleaned = new List<Row>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (i > 0 && row.Minutes < rows[i - 1].Minutes)
            {
                throw new ImportException(Invariant($"Line {row.Line}: time goes backwards ({row.Minutes} after {rows[i - 1].Minutes} minutes)."));
            }

            // Rows at one minute: the first closes the previous block and the last opens
            // the next one; anything in between is noise.
            if (i > 0 && i < rows.Count - 1 && row.Minutes == rows[i - 1].Minutes && row.Minutes == rows[i + 1].Minutes)
            {
                warnings.Add(Invariant($"Line {row.Line}: more than two rows at {row.Minutes} minutes; the middle row was ignored."));
                continue;
            }
            cleaned.Add(row with { Seconds = JsMath.Round((row.Minutes - shift) * 60) });
        }

        if (cleaned.Count > 1 && cleaned[^1].Minutes == cleaned[^2].Minutes)
        {
            warnings.Add($"Line {cleaned[^1].Line}: the last row starts a block with no end time and was dropped.");
            cleaned.RemoveAt(cleaned.Count - 1);
        }
        return cleaned;
    }

    private static List<WorkoutStep> ReadBlocks(List<Row> points, Units units, double ftp, List<string> warnings)
    {
        var limit = units == Units.Watts ? MaxWatts : MaxPercent;
        var unit = units == Units.Watts ? " W" : "%";
        double Percent(double value) => ImportText.RoundPercent(units == Units.Watts ? value / ftp * 100 : value);

        var blocks = new List<WorkoutStep>();
        foreach (var (start, end) in points.Zip(points.Skip(1)))
        {
            var seconds = end.Seconds - start.Seconds;
            if (seconds <= 0)
            {
                // Two rows at one minute are a step change, not a block.
                if (end.Minutes > start.Minutes) warnings.Add($"Line {end.Line}: a block shorter than one second was dropped.");
                continue;
            }

            foreach (var point in new[] { start, end })
            {
                if (point.Value < 0) throw new ImportException(Invariant($"Line {point.Line}: negative target {point.Value}{unit}."));
                if (point.Value > limit)
                {
                    warnings.Add(Invariant($"Line {point.Line}: target {point.Value}{unit} is unusually high; check it before riding."));
                }
            }

            var (from, to) = (Percent(start.Value), Percent(end.Value));
            // The id comes once the whole file is read, type and label from Classify.
            var step = new WorkoutStep { Id = "", Type = WorkoutStepType.Steady, Label = "", DurationSeconds = seconds };
            blocks.Add(from == to
                ? step with { TargetMode = TargetMode.Single, TargetPercentFtp = from }
                : step with { TargetMode = TargetMode.Ramp, StartPercentFtp = from, EndPercentFtp = to });
        }
        return blocks;
    }

    // Guesses warmup, recovery and cooldown from the shape, because the formats do not
    // name their blocks.
    private static List<WorkoutStep> Classify(List<WorkoutStep> blocks) =>
    [
        .. blocks.Select((step, index) =>
        {
            var isFirst = index == 0;
            var isLast = index == blocks.Count - 1 && blocks.Count > 1;
            var isRamp = step.TargetMode == TargetMode.Ramp;
            var average = isRamp ? (step.StartPercentFtp + step.EndPercentFtp) / 2 : step.TargetPercentFtp;

            var type = WorkoutStepType.Steady;
            if (isFirst && isRamp && step.EndPercentFtp > step.StartPercentFtp && average < 76) type = WorkoutStepType.Warmup;
            else if (isLast && ((isRamp && step.EndPercentFtp < step.StartPercentFtp) || average < 60)) type = WorkoutStepType.Cooldown;
            else if (!isFirst && !isLast && average < 60) type = WorkoutStepType.Recovery;

            return step with { Type = type, Label = type == WorkoutStepType.Steady && isRamp ? "Ramp" : type.ToString() };
        }),
    ];

    private static List<WorkoutCue> ReadCues(List<(int Line, string Raw)> rows, double shiftSeconds, List<string> warnings)
    {
        var cues = new List<WorkoutCue>();
        foreach (var (number, raw) in rows)
        {
            // Tab separated: seconds, text, duration. Without tabs everything after the
            // time is text.
            var line = raw.Trim();
            var hasTab = raw.Contains('\t');
            var space = line.AsSpan().IndexOfAny(" \u00A0\v\f");
            string[] columns = hasTab ? raw.Split('\t', StringSplitOptions.TrimEntries)
                : space > 0 ? [line[..space], line[space..]]
                : [];

            var atSeconds = ImportText.Number(columns.ElementAtOrDefault(0));
            var text = ImportText.CollapseWhitespace(columns.ElementAtOrDefault(1) ?? "");
            if (!double.IsFinite(atSeconds) || text.Length == 0)
            {
                warnings.Add($"Line {number}: text event {ImportText.Quote(line)} could not be read and was skipped.");
                continue;
            }
            atSeconds = JsMath.Round(atSeconds - shiftSeconds);
            if (atSeconds < 0)
            {
                warnings.Add($"Line {number}: text event before the workout start was skipped.");
                continue;
            }

            var seconds = JsMath.Round(ImportText.Number(columns.ElementAtOrDefault(2)));
            if (!double.IsFinite(seconds) || seconds <= 0)
            {
                warnings.Add(hasTab
                    ? $"Line {number}: text event has no duration; showing it for {DefaultCueSeconds} s."
                    : $"Line {number}: text event has no tab between its columns; read the rest of the line as text and showing it for {DefaultCueSeconds} s.");
                seconds = DefaultCueSeconds;
            }
            cues.Add(new("", atSeconds, ImportText.Truncate(text, ImportLimits.MaxCueTextLength), seconds));
        }
        return cues;
    }

    private static string Invariant(FormattableString message) => message.ToString(CultureInfo.InvariantCulture);
}
