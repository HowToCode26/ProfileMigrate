using System.Globalization;
using System.IO;
using System.Text;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class HistoryLogService
{
    public static string HistoryCsvPath => IOPath.Combine(SettingsService.AppDir, "history.csv");

    private const string HeaderLine = "Timestamp,Operation,SourcePC,TargetPC,User,Size,Bytes,FilesCopied,Errors,Status,Duration,Note";

    public static string FormatCsvRow(HistoryEntry e)
    {
        static string Esc(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string clean = s.Replace("\r", " ").Replace("\n", " ");
            if (clean.Contains(',') || clean.Contains('"') || clean.Contains(';'))
                return "\"" + clean.Replace("\"", "\"\"") + "\"";
            return clean;
        }

        return string.Join(",",
            Esc(e.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            Esc(e.Operation),
            Esc(e.SourcePc),
            Esc(e.TargetPc),
            Esc(e.UserName),
            Esc(HeavyFileInfo.FormatSize(e.TotalBytes)),
            e.TotalBytes.ToString(CultureInfo.InvariantCulture),
            e.FilesCopied.ToString(CultureInfo.InvariantCulture),
            e.Errors.ToString(CultureInfo.InvariantCulture),
            Esc(e.Status),
            Esc(e.Duration.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)),
            Esc(e.Note));
    }

    public static void AppendEntry(HistoryEntry entry, AppLog? log = null)
    {
        try
        {
            string path = HistoryCsvPath;
            string? dir = IOPath.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            bool needHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var sw = new StreamWriter(fs, utf8Bom);
            if (needHeader)
                sw.WriteLine(HeaderLine);
            sw.WriteLine(FormatCsvRow(entry));
            sw.Flush();
            fs.Flush(flushToDisk: true);
            log?.FileOnly(LogLevel.Info, "History", $"Recorded {entry.Operation} entry in {path}");
        }
        catch (Exception ex)
        {
            log?.Warn("History", "Could not append to history.csv", ex);
        }
    }
}
