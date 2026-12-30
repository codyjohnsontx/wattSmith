namespace WattSmith.Core.Workouts;

public sealed record Zone(string Id, string Label, string Range, double Max);

public static class Zones
{
    // Ordered ascending: a percentage belongs to the first zone whose Max it does
    // not exceed, so the bands are contiguous with no gaps.
    public static IReadOnlyList<Zone> All { get; } =
    [
        new("recovery", "Recovery", "<55%", 54.999),
        new("endurance", "Endurance", "55-75%", 75),
        new("tempo", "Tempo", "76-87%", 87),
        new("sweet-spot", "Sweet Spot", "88-94%", 94),
        new("threshold", "Threshold", "95-105%", 105),
        new("vo2", "VO2", "106-120%", 120),
        new("anaerobic", "Anaerobic", ">120%", double.PositiveInfinity),
    ];

    public static Zone ForPercent(double percent) => All.FirstOrDefault(zone => percent <= zone.Max) ?? All[^1];
}
