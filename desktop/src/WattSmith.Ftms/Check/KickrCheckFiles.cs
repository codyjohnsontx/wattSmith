using System.Globalization;
using WattSmith.Ftms.Capture;

namespace WattSmith.Ftms.Check;

public sealed record SavedCheck(string Folder, string ReportPath, string? CapturePath);

public static class KickrCheckFiles
{
    public const string ReportFileName = "kickr-check-report.txt";

    // Saves the report and, when anything was recorded, the byte capture in a
    // new folder named after the time, under root.
    public static SavedCheck Save(KickrCheckResult result, string root, DateTimeOffset now)
    {
        var stamp = now.ToLocalTime().ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        var folder = Path.Combine(root, stamp);
        for (var n = 2; Directory.Exists(folder); n++) folder = Path.Combine(root, $"{stamp} ({n})");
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
