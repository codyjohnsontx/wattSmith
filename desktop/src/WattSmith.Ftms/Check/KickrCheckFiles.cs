using System.Globalization;
using WattSmith.Ftms.Capture;

namespace WattSmith.Ftms.Check;

public sealed record SavedCheck(string Folder, string ReportPath, string? CapturePath);

public static class KickrCheckFiles
{
    public const string ReportFileName = "kickr-check-report.txt";

    // Makes a new folder named after the time, under root, and writes a
    // placeholder report in it. Called before the run, so a folder that cannot
    // be written is known before the rider starts pedaling.
    public static string CreateFolder(string root, DateTimeOffset now)
    {
        var stamp = now.ToLocalTime().ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        var folder = Path.Combine(root, stamp);
        for (var n = 2; Directory.Exists(folder); n++) folder = Path.Combine(root, $"{stamp} ({n})");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ReportFileName), "The check has not finished.\n");
        return folder;
    }

    // Saves the report and, when anything was recorded, the byte capture.
    public static SavedCheck Save(KickrCheckResult result, string folder)
    {
        Directory.CreateDirectory(folder);
        var reportPath = Path.Combine(folder, ReportFileName);
        File.WriteAllText(reportPath, result.Report);
        string? capturePath = null;
        if (result.Capture is { } capture)
        {
            capturePath = Path.Combine(folder, CaptureFile.FileName(capture.DeviceInformation?.Firmware));
            File.WriteAllText(capturePath, capture.ToJson() + "\n");
        }
        return new SavedCheck(folder, reportPath, capturePath);
    }
}
