using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using WattSmith.Core.Formats;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.Importing;

namespace WattSmith.Core.Tests;

// The first part is ported from src/lib/ride/formats/detect.test.ts. The rest is about
// files that are hostile, damaged or saved in another encoding, and about computers set
// to another language.
public class WorkoutImporterTests
{
    private const string Block = "<SteadyState Duration=\"60\" Power=\"0.7\"/>";

    private static readonly byte[] ZwoFile = Bytes("import-fixtures", "zwo", "vo2_5x3.zwo");
    private static readonly byte[] MrcFile = Bytes("export-fixtures", "fixture_steady_blocks.mrc");
    private static readonly byte[] ErgFile = Bytes("export-fixtures", "fixture_steady_blocks.erg");

    [Fact]
    public void PicksTheParserFromTheExtension()
    {
        Assert.Equal(WorkoutFileFormat.Zwo, ImportOk(ZwoFile, "a.zwo").Format);
        Assert.Equal(WorkoutFileFormat.Mrc, ImportOk(MrcFile, "a.mrc").Format);
        Assert.Equal(WorkoutFileFormat.Erg, ImportOk(ErgFile, "a.ERG").Format);
    }

    [Fact]
    public void RecognizesMisnamedFilesAndWarns()
    {
        var zwoAsErg = ImportOk(ZwoFile, "a.erg");
        Assert.Equal(WorkoutFileFormat.Zwo, zwoAsErg.Format);
        Assert.Equal("The file is named .erg but contains a .zwo workout; read it as .zwo.", zwoAsErg.Warnings[0]);
        var ergAsZwo = ImportOk(ErgFile, "a.zwo");
        Assert.Equal(WorkoutFileFormat.Erg, ergAsZwo.Format);
        Assert.Contains("named .zwo", ergAsZwo.Warnings[0]);
        Assert.Contains("named .erg but contains a .mrc", ImportOk(MrcFile, "a.erg").Warnings[0]);
    }

    [Fact]
    public void RecognizesFilesWithNoOrAnUnknownExtension()
    {
        Assert.Equal(WorkoutFileFormat.Zwo, ImportOk(ZwoFile, "download.txt").Format);
        Assert.Equal(WorkoutFileFormat.Mrc, ImportOk(MrcFile, null).Format);
    }

    [Theory]
    [InlineData("", "The file is empty.")]
    [InlineData(" \n\t ", "The file is empty.")]
    [InlineData("hello world", "does not look like a .zwo, .erg or .mrc")]
    public void RejectsAFileThatIsNoWorkout(string text, string message) => Assert.Contains(message, ImportError(text, "a.txt"));

    [Fact]
    public void ReadsAFileAtTheSizeLimitAndRejectsOneByteMore()
    {
        var file = Zwo(Block);
        file += new string(' ', ImportLimits.MaxBytes - file.Length);
        Assert.Single(ImportOk(file, "a.zwo").Workout.Blocks);
        Assert.Contains("too large", ImportError(file + " ", "a.zwo"));
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException), "The file could not be read as a workout.")]
    [InlineData(typeof(IOException), "The file could not be read.")]
    [InlineData(typeof(UnauthorizedAccessException), "The file could not be read.")]
    public void TurnsAnUnexpectedFailureIntoAReadableError(Type failure, string message)
    {
        using var stream = new FailingStream((Exception)Activator.CreateInstance(failure)!);
        Assert.Equal(new ImportResult.Failed(message), WorkoutImporter.Import(stream, new() { FallbackFtp = 200, WorkoutId = "x" }));
    }

    // Truncation, single changed bytes and splices, from a fixed seed.
    [Fact]
    public void ReturnsAValidWorkoutOrAnErrorFor1500DamagedFiles()
    {
        byte[][] sources = [.. ExportFiles.Select(file => Bytes("export-fixtures", file)), .. ZwoFiles.Select(file => Bytes("import-fixtures", "zwo", file))];
        var random = new Random(42);
        byte[] Damage(byte[] file)
        {
            var at = random.Next(file.Length + 1);
            return random.Next(3) switch
            {
                0 => file[..at],
                1 when at < file.Length => [.. file[..at], (byte)random.Next(256), .. file[(at + 1)..]],
                _ => [.. file[..at], .. file[random.Next(file.Length + 1)..]],
            };
        }

        var imported = 0;
        for (var round = 0; round < 1500; round++)
        {
            switch (Import(Damage(Damage(sources[round % sources.Length])), round % 2 == 1 ? "a.zwo" : "a.mrc"))
            {
                case ImportResult.Imported result:
                    imported++;
                    Assert.Empty(Errors(result.Workout));
                    break;
                case ImportResult.Failed failed:
                    Assert.NotEmpty(failed.Error);
                    break;
            }
        }
        Assert.InRange(imported, 100, 1400);
    }

    // The importer refuses a document type before the XML reader sees it; the reader must
    // refuse one by itself as well.
    [Theory]
    [InlineData("<!DOCTYPE x [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><x>&b;</x>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>")]
    [InlineData("<!DOCTYPE x SYSTEM \"http://127.0.0.1:9/x.dtd\"><x/>")]
    public void TheXmlReaderRefusesEveryDocumentType(string text) => Assert.Throws<XmlException>(() => ImportXml.Parse(text));

    [Fact]
    public void TheXmlReaderStopsAtItsLimits()
    {
        static string Nested(int levels) => string.Concat(Enumerable.Repeat("<a>", levels)) + string.Concat(Enumerable.Repeat("</a>", levels));
        static string Siblings(int count) => $"<a>{string.Concat(Enumerable.Repeat("<b/>", count))}</a>";

        // The root is at depth 0.
        Assert.Equal("a", ImportXml.Parse(Nested(ImportLimits.MaxXmlDepth + 1)).Name);
        Assert.Throws<XmlException>(() => ImportXml.Parse(Nested(ImportLimits.MaxXmlDepth + 2)));
        Assert.Equal(ImportLimits.MaxXmlElements - 1, ImportXml.Parse(Siblings(ImportLimits.MaxXmlElements - 1)).Children.Count);
        Assert.Throws<XmlException>(() => ImportXml.Parse(Siblings(ImportLimits.MaxXmlElements)));
        Assert.Throws<XmlException>(() => ImportXml.Parse($"<a>{new string('x', 5 * ImportLimits.MaxBytes)}</a>"));
    }

    // Files at the size limit that would keep a careless reader busy for hours, take the
    // stack down or fill the memory.
    public static TheoryData<string, string, string> Exhausting => new()
    {
        { "nesting without end", "a.zwo", "<workout_file>" + Filled("<a>") },
        { "one block with very many attributes", "a.zwo", Zwo($"<SteadyState Duration=\"60\" Power=\"0.7\" {string.Join(' ', Enumerable.Range(0, 60_000).Select(i => $"a{i}=\"\""))}/>") },
        { "nothing but ampersands", "a.zwo", "<workout_file>" + Filled("&") },
        { "one long line of spaces in brackets", "a.mrc", "[course data]\n[a" + Filled(" ") + "b" },
        { "one long header line of spaces", "a.mrc", "[course header]\na" + Filled(" ") + "b" },
        { "one long text row of spaces", "a.mrc", "[course data]\n0 50\n5 50\n[course text]\n1" + Filled(" ") + "b" },
        { "very many data rows", "a.mrc", "[course data]\n" + Filled("0 1\n") },
        { "very many sections", "a.mrc", "[course data]\n0 50\n5 50\n" + string.Concat(Enumerable.Range(0, 80_000).Select(i => $"[{i}]\n")) },
        { "a text event in every one of 500 repetitions", "a.zwo", Zwo($"<IntervalsT Repeat=\"500\" OnDuration=\"60\" OnPower=\"1\">{string.Concat(Enumerable.Repeat("<textevent timeoffset=\"1\" message=\"x\"/>", 15_000))}</IntervalsT>") },
    };

    private static string Filled(string part) => string.Concat(Enumerable.Repeat(part, 990_000 / part.Length));

    [Theory]
    [MemberData(nameof(Exhausting))]
    public void AnExhaustingFileIsAnsweredQuickly(string what, string fileName, string text)
    {
        Assert.InRange(text.Length, 0, ImportLimits.MaxBytes);
        var started = Stopwatch.GetTimestamp();
        var result = Import(Encoding.UTF8.GetBytes(text), fileName);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5), what);
        if (result is ImportResult.Imported imported) Assert.Empty(Errors(imported.Workout));
    }

    [Fact]
    public void RejectsMoreTextEventsThanTheLimitCountingEveryRepetition()
    {
        static string Intervals(int events) =>
            Zwo($"<IntervalsT Repeat=\"500\" OnDuration=\"60\" OnPower=\"1\">{string.Concat(Enumerable.Repeat("<textevent timeoffset=\"1\" message=\"x\"/>", events))}</IntervalsT>");
        Assert.Equal(ImportLimits.MaxCues, Cues.Collect(ImportOk(Intervals(10), "a.zwo").Workout).Count);
        Assert.Contains("5500 text events", ImportError(Intervals(11), "a.zwo"));
    }

    [Theory]
    [InlineData("1e999")]
    [InlineData("Infinity")]
    [InlineData("NaN")]
    [InlineData("1,5")]
    [InlineData("0x10")]
    public void ANumberThatIsNoneIsNoTarget(string power)
    {
        var (_, workout, warnings) = ImportZwo($"<SteadyState Duration=\"60\" Power=\"{power}\"/>{Block}");
        Assert.Equal(70, Assert.Single(workout.Blocks).TargetPercentFtp);
        Assert.Contains("<SteadyState> block 1 has no power target; the block was skipped.", warnings);
    }

    [Fact]
    public void ShortensLongTextsWithoutCuttingACharacterInHalf()
    {
        // Each of these takes two chars, so the cut falls inside one.
        var bikes = string.Concat(Enumerable.Repeat("🚴", 2_000));
        var (_, workout, warnings) = ImportOk(
            Zwo($"<SteadyState Duration=\"60\" Power=\"0.7\"><textevent timeoffset=\"0\" message=\"x{bikes}\"/></SteadyState>", $"<name>{bikes}</name><description>{bikes}</description>"),
            "a.zwo");
        string[] texts = [workout.Name, workout.Description, workout.Blocks[0].Cues[0].Text];
        Assert.Equal([119, 1_999, 199], texts.Select(text => text.Length));
        Assert.All(texts, text => Assert.Equal(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text))));
        Assert.Equal(
            ["The workout name was longer than 120 characters and was shortened.", "The description was longer than 2000 characters and was shortened."],
            warnings);
    }

    public static TheoryData<string> MarkedEncodings => ["utf-8", "utf-16", "utf-16BE", "utf-32"];

    [Theory]
    [MemberData(nameof(MarkedEncodings))]
    public void ReadsAFileWithAByteOrderMark(string encodingName)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        byte[] Marked(string text) => [.. encoding.Preamble, .. encoding.GetBytes(text)];

        // The declaration names another encoding than the file is saved in.
        var zwo = ImportOk(Marked("<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>\n" + Zwo(Block, "<name>Café für 4 °C</name>")), "a.zwo");
        Assert.Equal("Café für 4 °C", zwo.Workout.Name);
        Assert.Empty(zwo.Warnings);

        var mrc = ImportOk(Marked("[COURSE HEADER]\nDESCRIPTION = Café\nMINUTES PERCENT\n[COURSE DATA]\n0 50.5\n5 50.5\n"), "a.mrc");
        Assert.Equal(("Café", 50.5), (mrc.Workout.Description, mrc.Workout.Blocks[0].TargetPercentFtp));
        Assert.Empty(mrc.Warnings);
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void ReadsUtf16WithoutAByteOrderMark(string encodingName)
    {
        var bytes = Encoding.GetEncoding(encodingName).GetBytes(Zwo(Block, "<name>Café</name>"));
        Assert.Equal("Café", ImportOk(bytes, "a.zwo").Workout.Name);
    }

    [Fact]
    public void ReadsAnOldWindowsFileAndWarns()
    {
        // é is E9 and a curly apostrophe is 92 in Windows-1252; neither is valid UTF-8 here.
        byte[] bytes = [.. Encoding.ASCII.GetBytes("<workout_file><name>Caf"), 0xE9, 0x20, (byte)'a', 0x92, (byte)'s', .. Encoding.ASCII.GetBytes($"</name><workout>{Block}</workout></workout_file>")];
        var (_, workout, warnings) = ImportOk(bytes, "a.zwo");
        Assert.Equal("Café a’s", workout.Name);
        Assert.Contains("read as Windows-1252", Assert.Single(warnings));
    }

    // German writes 1,5 for one and a half, Turkish has another lower case for I, and
    // Arabic (Saudi Arabia) another calendar and signs.
    [Theory]
    [InlineData("de-DE")]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public void ReadsAndWritesTheSameOnAComputerSetToAnotherLanguage(string language)
    {
        // Fractions in durations, targets, zones, minutes and the FTP, also inside messages.
        var files = new List<(string Name, byte[] Bytes)>
        {
            ("fractions.zwo", Encoding.UTF8.GetBytes(Zwo("<SteadyState Duration=\"90.5\" Power=\"0.755\"/><SteadyState Duration=\"60\" Zone=\"1.5\"/><INTERVALST REPEAT=\"-1.5\" ONDURATION=\"60\" ONPOWER=\"1.5\"/>"))),
            ("fractions.erg", Encoding.UTF8.GetBytes("[course header]\nminutes watts\n[course data]\n1.5 100.5\n2.5 100.5\n2.5 3000.5\n4 3000.5\n")),
        };
        files.AddRange(ZwoFiles.Select(file => (file, Bytes("import-fixtures", "zwo", file))));
        files.AddRange(ExportFiles.Select(file => (file, Bytes("export-fixtures", file))));

        List<string> Results() =>
        [
            .. files.Select(file =>
            {
                var result = ImportOk(file.Bytes, file.Name, 212.5);
                return string.Join('\n', [JsonSerializer.Serialize(result.Workout), .. result.Warnings, CourseWriter.WriteErg(result.Workout), CourseWriter.WriteMrc(result.Workout)]);
            }),
        ];

        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var expected = Results();
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(expected, Results());
            Assert.Equal(75.5, ImportOk(files[0].Bytes, files[0].Name).Workout.Blocks[0].TargetPercentFtp);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private sealed class FailingStream(Exception failure) : MemoryStream
    {
        public override int Read(Span<byte> buffer) => throw failure;
    }
}
