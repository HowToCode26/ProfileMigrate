using Microsoft.Win32;
using System.IO;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public record KnownBrowserDef(
    string Id,
    string Name,
    string RelativeProfilePath,
    bool IsChromium,
    string ProcessName,
    string? PasswordManagerUrl);

public static class ProfileScannerService
{
    private static readonly HashSet<string> ExcludedProfileFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public", "Default", "Default User", "All Users", "defaultuser0", "WDAGUtilityAccount"
    };

    public static readonly KnownBrowserDef[] KnownBrowsers =
    {
        new("Chrome",   "Google Chrome",   @"AppData\Local\Google\Chrome\User Data",               true,  "chrome",  "chrome://password-manager/passwords"),
        new("Edge",     "Microsoft Edge",  @"AppData\Local\Microsoft\Edge\User Data",              true,  "msedge",  "edge://wallet/passwords"),
        new("Firefox",  "Mozilla Firefox", @"AppData\Roaming\Mozilla\Firefox",                     false, "firefox", null),
        new("Opera",    "Opera",           @"AppData\Roaming\Opera Software\Opera Stable",         true,  "opera",   "opera://password-manager/passwords"),
        new("OperaGX",  "Opera GX",        @"AppData\Roaming\Opera Software\Opera GX Stable",      true,  "opera",   "opera://password-manager/passwords"),
        new("Brave",    "Brave",           @"AppData\Local\BraveSoftware\Brave-Browser\User Data", true,  "brave",   "brave://password-manager/passwords"),
        new("Vivaldi",  "Vivaldi",         @"AppData\Local\Vivaldi\User Data",                     true,  "vivaldi", "vivaldi://password-manager/passwords"),
        new("Yandex",   "Yandex Browser",  @"AppData\Local\Yandex\YandexBrowser\User Data",        true,  "browser", "browser://passwords")
    };

    public static KnownBrowserDef? FindKnownBrowserById(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : KnownBrowsers.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool IsTemporaryProfilePath(string? profilePath, string? sid = null)
    {
        if (string.IsNullOrWhiteSpace(profilePath)) return false;
        string folderName = IOPath.GetFileName(profilePath.TrimEnd('\\'));
        if (string.Equals(folderName, "TEMP", StringComparison.OrdinalIgnoreCase) ||
            folderName.StartsWith("TEMP.", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(sid))
        {
            try
            {
                using var profKey = Registry.LocalMachine.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", writable: false);
                if (profKey != null && profKey.GetValue("State") is int st && (st & 0x00000001) != 0)
                    return true;
                using var bakKey = Registry.LocalMachine.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}.bak", writable: false);
                if (bakKey != null)
                    return true;
            }
            catch { }
        }
        return false;
    }

    public static List<UserProfileInfo> GetUserProfiles(AppLog? log = null)
    {
        var result = new List<UserProfileInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        string? desktopUserSid = ProcessHelper.TryGetInteractiveDesktopUserSid(log);

        foreach (var (sid, path, accountName) in RegistryProfileHelper.EnumerateProfileListEntries(log))
        {
            string folderName = IOPath.GetFileName(path);
            if (ExcludedProfileFolders.Contains(folderName)) continue;
            if (!seenPaths.Add(path)) continue;

            string? oneDrive = FindOneDriveFolder(path);
            bool isProcUser = string.Equals(path, currentProfile, StringComparison.OrdinalIgnoreCase);
            bool isDesktopUser = !string.IsNullOrEmpty(desktopUserSid)
                ? string.Equals(sid, desktopUserSid, StringComparison.OrdinalIgnoreCase)
                : isProcUser;

            var info = new UserProfileInfo
            {
                UserName = folderName,
                AccountName = accountName,
                ProfilePath = path,
                Sid = sid,
                HasOneDrive = oneDrive != null,
                OneDrivePath = oneDrive,
                IsCurrentSessionProfile = isProcUser,
                IsDesktopSessionProfile = isDesktopUser,
                IsTemporaryProfile = IsTemporaryProfilePath(path, sid)
            };
            info.ResolvedKnownFolders = RegistryProfileHelper.ResolveUserShellFolders(info, log);
            result.Add(info);
        }

        string profilesRoot = RegistryProfileHelper.GetProfilesDirectory();
        if (Directory.Exists(profilesRoot))
        {
            foreach (var dir in Directory.GetDirectories(profilesRoot))
            {
                string cleanDir = dir.TrimEnd('\\');
                string name = IOPath.GetFileName(cleanDir);
                if (ExcludedProfileFolders.Contains(name)) continue;
                if (!seenPaths.Add(cleanDir)) continue;

                bool hasNtUser = File.Exists(IOPath.Combine(cleanDir, "NTUSER.DAT"));
                bool hasDesktop = Directory.Exists(IOPath.Combine(cleanDir, "Desktop"));
                if (!hasNtUser && !hasDesktop) continue;

                string? oneDrive = FindOneDriveFolder(cleanDir);
                string? sid = RegistryProfileHelper.FindSidByProfilePath(cleanDir);
                bool isProcUser = string.Equals(cleanDir, currentProfile, StringComparison.OrdinalIgnoreCase);
                bool isDesktopUser = !string.IsNullOrEmpty(desktopUserSid) && !string.IsNullOrEmpty(sid)
                    ? string.Equals(sid, desktopUserSid, StringComparison.OrdinalIgnoreCase)
                    : isProcUser;

                var info = new UserProfileInfo
                {
                    UserName = name,
                    AccountName = name,
                    ProfilePath = cleanDir,
                    Sid = sid,
                    HasOneDrive = oneDrive != null,
                    OneDrivePath = oneDrive,
                    IsCurrentSessionProfile = isProcUser,
                    IsDesktopSessionProfile = isDesktopUser,
                    IsTemporaryProfile = IsTemporaryProfilePath(cleanDir, sid)
                };
                info.ResolvedKnownFolders = RegistryProfileHelper.ResolveUserShellFolders(info, log);
                result.Add(info);
            }
        }

        // Prioritize interactive desktop user FIRST (fixes UAC over-the-shoulder admin elevation picking admin account!)
        return result
            .OrderByDescending(p => p.IsDesktopSessionProfile)
            .ThenByDescending(p => p.IsCurrentSessionProfile)
            .ThenBy(p => p.UserName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? FindOneDriveFolder(string profilePath)
    {
        try
        {
            string direct = IOPath.Combine(profilePath, "OneDrive");
            if (Directory.Exists(direct)) return direct;

            string? business = Directory.GetDirectories(profilePath, "OneDrive - *").FirstOrDefault();
            if (!string.IsNullOrEmpty(business)) return business;
        }
        catch { }
        return null;
    }

    public static List<BrowserDetection> DetectBrowsers(string profilePath, AppLog? log = null)
    {
        var found = new List<BrowserDetection>();

        foreach (var b in KnownBrowsers)
        {
            string full = IOPath.Combine(profilePath, b.RelativeProfilePath);
            if (!Directory.Exists(full)) continue;

            int count = 0;
            try
            {
                if (!b.IsChromium)
                {
                    string profilesDir = IOPath.Combine(full, "Profiles");
                    count = Directory.Exists(profilesDir) ? Directory.GetDirectories(profilesDir).Length : 1;
                }
                else if (b.Id is "Opera" or "OperaGX")
                {
                    count = File.Exists(IOPath.Combine(full, "Bookmarks")) || File.Exists(IOPath.Combine(full, "Preferences")) ? 1 : 0;
                }
                else
                {
                    if (Directory.Exists(IOPath.Combine(full, "Default"))) count++;
                    count += Directory.GetDirectories(full, "Profile *").Length;
                }
            }
            catch (Exception ex)
            {
                log?.Warn("Scanner", $"Could not inspect browser folder {full}", ex);
            }

            if (count > 0)
            {
                found.Add(new BrowserDetection
                {
                    Id = b.Id,
                    Name = b.Name,
                    RelativeProfilePath = b.RelativeProfilePath,
                    FullPath = full,
                    IsChromium = b.IsChromium,
                    ProcessName = b.ProcessName,
                    PasswordManagerUrl = b.PasswordManagerUrl,
                    ProfileCount = count,
                    IsSelected = true
                });
            }
        }

        return found;
    }

    public static string GetResolvedStandardFolder(UserProfileInfo profile, string category)
    {
        if (profile.ResolvedKnownFolders.TryGetValue(category, out var resolved) && !string.IsNullOrWhiteSpace(resolved))
            return resolved;
        return IOPath.Combine(profile.ProfilePath, category);
    }

    public static bool IsPublicDesktopSkippedFile(string fileName)
        => string.IsNullOrWhiteSpace(fileName) ||
           fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
           fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Identifies transient lock/temporary files that should never be backed up or restored:
    /// MS Office lock files (~$*), orphaned ProfileMigrate temp files (*.pmtmp*), and macOS metadata files.
    /// </summary>
    public static bool IsExcludedTransientFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        if (fileName.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (fileName.Contains(".pmtmp", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.StartsWith("._", StringComparison.Ordinal) ||
            fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static BackupScanPlan BuildBackupScanPlan(BackupOptions opts, AppLog? log, CancellationToken ct)
    {
        var plan = new BackupScanPlan
        {
            ProfilePath = opts.SourceProfile.ProfilePath,
            SelectionFingerprint = opts.ComputeSelectionFingerprint(),
            ScannedAt = DateTime.UtcNow
        };

        var scannedRealPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "desktop.ini", "thumbs.db", "ntuser.dat", "ntuser.dat.log1", "ntuser.dat.log2"
        };
        var excludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$RECYCLE.BIN", "System Volume Information"
        };

        void ScanCategory(string category, string rootFolder, bool skipPstFiles, bool skipLnkFiles = false)
        {
            if (!plan.CategorySizes.ContainsKey(category))
                plan.CategorySizes[category] = 0;
            if (!plan.FilesByCategory.ContainsKey(category))
                plan.FilesByCategory[category] = new List<PlannedFileEntry>();

            if (string.IsNullOrWhiteSpace(rootFolder)) return;
            string extRoot = PathSecurity.ToExtendedPath(rootFolder);
            if (!Directory.Exists(extRoot)) return;

            var stack = new Stack<string>();
            stack.Push(rootFolder);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string current = stack.Pop();
                string extCurrent = PathSecurity.ToExtendedPath(current);

                try
                {
                    var dirInfo = new DirectoryInfo(extCurrent);
                    if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    foreach (var file in dirInfo.EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            string cleanFull = PathSecurity.StripExtendedPrefix(file.FullName);
                            if (excludedNames.Contains(file.Name) || IsExcludedTransientFile(file.Name)) continue;
                            if (skipPstFiles && file.Extension.Equals(".pst", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!scannedRealPaths.Add(cleanFull)) continue;

                            if (skipLnkFiles && IsPublicDesktopSkippedFile(file.Name))
                                continue;

                            var attr = file.Attributes;
                            bool isOneDrivePath = !string.IsNullOrEmpty(opts.SourceProfile.OneDrivePath) &&
                                                  PathSecurity.IsPathSameOrUnder(cleanFull, opts.SourceProfile.OneDrivePath);
                            if (opts.SkipCloudOnlyOneDrive && isOneDrivePath && FileCopyEngine.IsCloudOnlyPlaceholder(attr))
                            {
                                plan.SkippedCloudOnlyCount++;
                                continue;
                            }

                            long len = file.Length;
                            string rel = IOPath.GetRelativePath(rootFolder, cleanFull);

                            plan.FilesByCategory[category].Add(new PlannedFileEntry
                            {
                                Category = category,
                                SourcePath = cleanFull,
                                RelativePath = rel,
                                SizeBytes = len,
                                LastWriteTimeUtc = file.LastWriteTimeUtc
                            });

                            plan.CategorySizes[category] += len;
                            plan.TotalBytes += len;
                            plan.TotalFiles++;
                            if (len > plan.MaxSingleFileBytes)
                                plan.MaxSingleFileBytes = len;

                            if (len >= 500L * 1024 * 1024)
                            {
                                plan.HeavyFiles.Add(new HeavyFileInfo { FullPath = cleanFull, SizeBytes = len });
                            }
                        }
                        catch (Exception ex)
                        {
                            log?.Debug("Scanner", $"Skipped file during scan ({file.Name}): {ex.Message}");
                        }
                    }

                    foreach (var sub in dirInfo.EnumerateDirectories())
                    {
                        if (excludedDirs.Contains(sub.Name)) continue;
                        if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                            stack.Push(PathSecurity.StripExtendedPrefix(sub.FullName));
                    }
                }
                catch (Exception ex)
                {
                    log?.Warn("Scanner", $"Could not scan directory '{current}'", ex);
                }
            }
        }

        if (opts.IncludeDesktop)   ScanCategory("Desktop",   GetResolvedStandardFolder(opts.SourceProfile, "Desktop"),   skipPstFiles: false);
        if (opts.IncludeDocuments) ScanCategory("Documents", GetResolvedStandardFolder(opts.SourceProfile, "Documents"), skipPstFiles: opts.IncludeOutlookPst);
        if (opts.IncludeDownloads) ScanCategory("Downloads", GetResolvedStandardFolder(opts.SourceProfile, "Downloads"), skipPstFiles: false);
        if (opts.IncludePictures)  ScanCategory("Pictures",  GetResolvedStandardFolder(opts.SourceProfile, "Pictures"),  skipPstFiles: false);
        if (opts.IncludeVideos)    ScanCategory("Videos",    GetResolvedStandardFolder(opts.SourceProfile, "Videos"),    skipPstFiles: false);
        if (opts.IncludeMusic)     ScanCategory("Music",     GetResolvedStandardFolder(opts.SourceProfile, "Music"),     skipPstFiles: false);

        if (opts.IncludeOneDriveLocal && !string.IsNullOrEmpty(opts.SourceProfile.OneDrivePath))
            ScanCategory("OneDrive_Local", opts.SourceProfile.OneDrivePath, skipPstFiles: opts.IncludeOutlookPst);

        int idx = 1;
        foreach (var custom in opts.CustomFolders)
        {
            ScanCategory($"Custom_{idx:00}", custom, skipPstFiles: false);
            idx++;
        }

        // Outlook .pst discovery using EnumerationOptions to safely ignore system junctions like Documents\My Music
        if (opts.IncludeOutlookPst)
        {
            var pstEntries = new List<PlannedFileEntry>();
            long pstBytes = 0;
            var pstSearchRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                GetResolvedStandardFolder(opts.SourceProfile, "Documents"),
                IOPath.Combine(opts.SourceProfile.ProfilePath, "Documents"),
                IOPath.Combine(opts.SourceProfile.ProfilePath, @"AppData\Local\Microsoft\Outlook")
            };

            var pstEnumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (var pRoot in pstSearchRoots.Where(Directory.Exists))
            {
                try
                {
                    foreach (var pst in Directory.EnumerateFiles(PathSecurity.ToExtendedPath(pRoot), "*.pst", pstEnumOpts))
                    {
                        ct.ThrowIfCancellationRequested();
                        string cleanPst = PathSecurity.StripExtendedPrefix(pst);
                        if (!scannedRealPaths.Add(cleanPst)) continue;

                        var fi = new FileInfo(pst);
                        if (opts.SkipCloudOnlyOneDrive && FileCopyEngine.IsCloudOnlyPlaceholder(fi.Attributes))
                            continue;

                        pstEntries.Add(new PlannedFileEntry
                        {
                            Category = "Office_PST",
                            SourcePath = cleanPst,
                            RelativePath = fi.Name,
                            SizeBytes = fi.Length,
                            LastWriteTimeUtc = fi.LastWriteTimeUtc
                        });
                        pstBytes += fi.Length;
                        plan.TotalBytes += fi.Length;
                        plan.TotalFiles++;
                        if (fi.Length > plan.MaxSingleFileBytes)
                            plan.MaxSingleFileBytes = fi.Length;
                        if (fi.Length >= 500L * 1024 * 1024)
                            plan.HeavyFiles.Add(new HeavyFileInfo { FullPath = cleanPst, SizeBytes = fi.Length });
                    }
                }
                catch (Exception ex)
                {
                    log?.Warn("Scanner", $"Error searching for .pst archives in '{pRoot}'", ex);
                }
            }

            plan.FilesByCategory["Office_PST"] = pstEntries;
            plan.CategorySizes["Office_PST"] = pstBytes;
        }

        plan.HeavyFiles = plan.HeavyFiles.OrderByDescending(f => f.SizeBytes).Take(15).ToList();
        if (opts.IncludePublicDesktop)
        {
            string pubDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (!string.IsNullOrWhiteSpace(pubDesktop) && Directory.Exists(pubDesktop))
                ScanCategory("PublicDesktop", pubDesktop, skipPstFiles: false, skipLnkFiles: true);
        }

        return plan;
    }

    public static (long TotalBytes, int FileCount) GetDirectoryStatsFast(string path)
    {
        string ext = PathSecurity.ToExtendedPath(path);
        if (!Directory.Exists(ext)) return (0, 0);

        long total = 0;
        int count = 0;
        var stack = new Stack<string>();
        stack.Push(ext);

        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            try
            {
                var di = new DirectoryInfo(cur);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var f in di.EnumerateFiles())
                {
                    if (IsExcludedTransientFile(f.Name)) continue;
                    try { total += f.Length; count++; } catch { }
                }
                foreach (var d in di.EnumerateDirectories())
                    stack.Push(d.FullName);
            }
            catch { }
        }
        return (total, count);
    }
}
