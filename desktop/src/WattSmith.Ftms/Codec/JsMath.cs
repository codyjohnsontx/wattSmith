namespace WattSmith.Ftms.Codec;

// Rounding and saturation copied from the TypeScript codec on the fm/ws-pr4-bluetooth branch,
// so this port writes the bytes the copied vectors expect.
internal static class JsMath
{
    // JavaScript's Math.round: halves round toward positive infinity
    // (Math.Round in .NET rounds halves to even).
    public static double Round(double value)
    {
        var floor = Math.Floor(value);
        return value - floor >= 0.5 ? floor + 1 : floor;
    }

    // Rounds, then saturates to [min, max]. NaN becomes 0, as the typed-array
    // conversion does in JavaScript.
    public static int RoundClamped(double value, int min, int max) =>
        double.IsNaN(value) ? 0 : (int)Math.Clamp(Round(value), min, max);
}
