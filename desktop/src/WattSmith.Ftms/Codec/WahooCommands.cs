namespace WattSmith.Ftms.Codec;

// Wahoo proprietary trainer characteristic (fallback, off by default).
//
// Not a SIG specification. Op codes as documented by open-source trainer apps
// (GoldenCheetah, qdomyos-zwift, KickrShiftr): 0x20 unlock with payload EE FC,
// 0x42 ERG with a uint16 little-endian watts target. Unverified on a KICKR CORE.
public static class WahooCommands
{
    public const byte Unlock = 0x20;
    public const byte SetResistanceMode = 0x40;
    public const byte SetStandardMode = 0x41;
    public const byte SetErgMode = 0x42;
    public const byte SetSimMode = 0x43;

    public static byte[] EncodeUnlock() => [Unlock, 0xEE, 0xFC];

    public static byte[] EncodeSetErg(double watts)
    {
        var value = JsMath.RoundClamped(watts, 0, 0xFFFF);
        return [SetErgMode, (byte)(value & 0xFF), (byte)(value >> 8)];
    }

    public static byte[] EncodeStandardMode() => [SetStandardMode];
}
