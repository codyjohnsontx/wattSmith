using System.Globalization;

namespace WattSmith.Core.Tests;

internal sealed record CoursePoint(double Seconds, double Value);

// The rows of a committed .erg or .mrc export, read in the plainest way so the tests
// have something to compare against that shares no code with the app.
internal static class CourseFile
{
    public static IReadOnlyList<CoursePoint> ReadPoints(string fileName) =>
    [
        .. Section(fileName, "COURSE DATA").Select(line =>
        {
            var columns = line.Split('\t');
            return new CoursePoint(JsMath.Round(Number(columns[0]) * 60), Number(columns[1]));
        }),
    ];

    // Tab separated: seconds, text, duration.
    public static IReadOnlyList<(double AtSeconds, string Text, double DurationSeconds)> ReadCues(string fileName) =>
    [
        .. Section(fileName, "COURSE TEXT").Select(line =>
        {
            var columns = line.Split('\t');
            return (Number(columns[0]), columns[1], Number(columns[2]));
        }),
    ];

    private static IEnumerable<string> Section(string fileName, string name) =>
        Fixtures.Read("export-fixtures", fileName).ReplaceLineEndings("\n").Split('\n')
            .SkipWhile(line => line != $"[{name}]").Skip(1)
            .TakeWhile(line => line != $"[END {name}]");

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
