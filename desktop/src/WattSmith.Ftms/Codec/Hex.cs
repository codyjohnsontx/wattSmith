using System.Globalization;
using System.Text.RegularExpressions;

namespace WattSmith.Ftms.Codec;

public static partial class Hex
{
    // Lowercase byte pairs separated by spaces: "0a 0b ff".
    public static string ToHex(ReadOnlySpan<byte> bytes)
    {
        var parts = new string[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) parts[i] = bytes[i].ToString("x2", CultureInfo.InvariantCulture);
        return string.Join(' ', parts);
    }

    // Accepts "01 02 ff", "0102ff", "01-02-FF" or "01:02:ff".
    public static byte[] FromHex(string hex)
    {
        var clean = Separators().Replace(hex, "");
        if (clean.Length % 2 != 0 || !HexDigits().IsMatch(clean))
        {
            throw new CodecException($"Invalid hex string: \"{hex}\"");
        }
        return Convert.FromHexString(clean);
    }

    [GeneratedRegex(@"[\s:-]")]
    private static partial Regex Separators();

    [GeneratedRegex("^[0-9a-fA-F]*$")]
    private static partial Regex HexDigits();
}
