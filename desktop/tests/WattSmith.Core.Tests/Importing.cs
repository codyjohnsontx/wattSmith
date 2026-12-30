using System.Text;
using WattSmith.Core.Formats;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Tests;

// Runs the importer the way the app will: bytes in, a workout with warnings or an error
// out. Files come as bytes so their byte order marks and encodings stay in the test.
internal static class Importing
{
    public static IReadOnlyList<string> ZwoFiles { get; } = Names("import-fixtures/zwo", "*.zwo");

    public static IReadOnlyList<string> ExportFiles { get; } =
        [.. Names("export-fixtures", "*.mrc"), .. Names("export-fixtures", "*.erg")];

    public static byte[] Bytes(params string[] path) => File.ReadAllBytes(Path.Combine([Fixtures.Directory, .. path]));

    public static ImportResult Import(byte[] file, string? fileName, double ftp = 200)
    {
        using var stream = new MemoryStream(file);
        return WorkoutImporter.Import(stream, new() { FileName = fileName, FallbackFtp = ftp, WorkoutId = "imported-workout" });
    }

    public static ImportResult.Imported ImportOk(byte[] file, string? fileName, double ftp = 200) =>
        Import(file, fileName, ftp) switch
        {
            ImportResult.Imported imported => imported,
            ImportResult.Failed failed => throw new InvalidOperationException($"expected import to succeed: {failed.Error}"),
            _ => throw new InvalidOperationException(),
        };

    public static ImportResult.Imported ImportOk(string text, string? fileName, double ftp = 200) =>
        ImportOk(Encoding.UTF8.GetBytes(text), fileName, ftp);

    public static string ImportError(string text, string? fileName) =>
        Assert.IsType<ImportResult.Failed>(Import(Encoding.UTF8.GetBytes(text), fileName)).Error;

    public static ImportResult.Imported ImportZwo(string body) => ImportOk(Zwo(body), "ride.zwo");

    public static string Zwo(string body, string meta = "<name>Test</name>") =>
        $"<workout_file>{meta}<sportType>bike</sportType><workout>{body}</workout></workout_file>";

    public static IEnumerable<WorkoutIssue> Errors(Workout workout) =>
        WorkoutValidator.Validate(workout).Where(issue => issue.Severity == IssueSeverity.Error);

    private static List<string> Names(string folder, string pattern) =>
        [.. Directory.EnumerateFiles(Path.Combine(Fixtures.Directory, folder), pattern).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
}
