using System.IO;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class OffProfileScannerService
{
    private static readonly HashSet<string> SystemRootFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users",
        "PerfLogs", "Recovery", "Intel", "AMD", "NVIDIA", "Drivers", "MSOCache",
        "System Volume Information", "$Recycle.Bin", "$WINDOWS.~BT", "$WinREAgent",
        "Documents and Settings", "OneDriveTemp", "Config.Msi", "Boot", "EFI",
        "inetpub", "Temp", "TMP", "Windows.old", "ESD"
    };

    public static bool IsIgnoredSystemRootFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return true;
        if (folderName.StartsWith('$') || folderName.StartsWith('.')) return true;
        return SystemRootFolders.Contains(folderName);
    }

    public static List<OffProfileFolderCandidate> ScanFixedDrives(AppLog? log, CancellationToken ct)
    {
        var results = new List<OffProfileFolderCandidate>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                foreach (var dir in Directory.GetDirectories(drive.RootDirectory.FullName))
                {
                    ct.ThrowIfCancellationRequested();
                    string name = IOPath.GetFileName(dir);
                    if (IsIgnoredSystemRootFolder(name)) continue;

                    try
                    {
                        var di = new DirectoryInfo(dir);
                        if ((di.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                            continue;

                        var (bytes, count) = ProfileScannerService.GetDirectoryStatsFast(dir);
                        if (count > 0)
                        {
                            results.Add(new OffProfileFolderCandidate
                            {
                                FullPath = dir,
                                SizeBytes = bytes,
                                FileCount = count,
                                IsSelected = false
                            });
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                log?.Debug("OffProfileScan", $"Could not scan drive {drive.Name}: {ex.Message}");
            }
        }

        return results.OrderByDescending(c => c.SizeBytes).ToList();
    }
}
