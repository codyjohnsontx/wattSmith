using WattSmith.Core.Workouts;

namespace WattSmith.Core.Formats;

public enum WorkoutFileFormat
{
    Zwo,
    Erg,
    Mrc,
}

public sealed record ImportOptions
{
    public string? FileName { get; init; }

    // The rider's FTP: the workout's FTP for files in % of FTP, and the scale for watt
    // files that carry no FTP of their own.
    public required double FallbackFtp { get; init; }
    public required string WorkoutId { get; init; }
}

public abstract record ImportResult
{
    private ImportResult()
    {
    }

    // Warnings name everything that was skipped, changed or guessed.
    public sealed record Imported(WorkoutFileFormat Format, Workout Workout, IReadOnlyList<string> Warnings) : ImportResult;

    public sealed record Failed(string Error) : ImportResult;
}

// Imported files are untrusted input. These caps keep a hostile file from exhausting
// memory in the parser or when the workout is flattened afterwards.
public static class ImportLimits
{
    public const int MaxBytes = 1_000_000;
    public const int MaxSegments = 5_000;
    public const int MaxSeconds = 24 * 60 * 60;
    public const int LongWorkoutSeconds = 8 * 60 * 60;
    public const int MaxRepeatCount = 500;

    // Text events, counted once per repetition.
    public const int MaxCues = 5_000;
    public const int MaxNameLength = 120;
    public const int MaxDescriptionLength = 2_000;
    public const int MaxCueTextLength = 200;
    public const int MaxXmlElements = 20_000;
    public const int MaxXmlDepth = 32;
}

// A file that cannot be imported, with a message for the rider.
internal sealed class ImportException(string message) : Exception(message);
