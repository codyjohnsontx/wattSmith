using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace WattSmith.Core.Formats;

// Text and number reading shared by the importers. Nothing here depends on the
// computer's language: 1.5 is one and a half on a German Windows too.
internal static partial class ImportText
{
    // UTF-32 comes first because its byte order mark begins with the UTF-16 one.
    private static readonly Encoding[] MarkedEncodings =
        [Encoding.UTF8, Encoding.UTF32, Encoding.Unicode, Encoding.BigEndianUnicode];

    // The byte order mark decides, then the look of the bytes. An XML declaration is
    // not asked: hand-edited files often name an encoding they are not saved in.
    public static string Decode(ReadOnlySpan<byte> bytes, List<string> warnings)
    {
        foreach (var encoding in MarkedEncodings)
        {
            if (bytes.StartsWith(encoding.Preamble)) return encoding.GetString(bytes[encoding.Preamble.Length..]);
        }

        // UTF-16 without a mark: these files start with an ASCII character.
        if (bytes is [not 0, 0, ..]) return Encoding.Unicode.GetString(bytes);
        if (bytes is [0, not 0, ..]) return Encoding.BigEndianUnicode.GetString(bytes);

        if (Utf8.IsValid(bytes)) return Encoding.UTF8.GetString(bytes);
        warnings.Add("The file is not UTF-8 text; it was read as Windows-1252. Check the name and the texts.");
        return CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes);
    }

    // JavaScript's Number() for decimal text: blank is 0, and anything that is not a
    // number is NaN. A decimal comma is not a number, so "1,5" never becomes 15.
    public static double Number(string? text)
    {
        if (text is null) return double.NaN;
        if (string.IsNullOrWhiteSpace(text)) return 0;
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        return double.TryParse(text.Trim(), style, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;
    }

    public static string CollapseWhitespace(string text) => Whitespace().Replace(text, " ").Trim();

    public static double RoundPercent(double value) => JsMath.Round(value * 100) / 100;

    // At most `max` characters, never half of a surrogate pair.
    public static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }

    // A line of the file inside a message, which has to stay readable.
    public static string Quote(string line) => line.Length <= 80 ? $"\"{line}\"" : $"\"{Truncate(line, 79)}…\"";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
