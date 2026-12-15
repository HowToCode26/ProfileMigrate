using System.Text.Json.Nodes;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using ProfileMigrate.Models;
using ProfileMigrate.Services;
using Xunit;

namespace ProfileMigrate.Tests;

public class CoreLogicTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreLogicTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "PM_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }

    [Theory]
    [InlineData("Room 204: SSD/Upgrade?", "Room_204_SSD_Upgrade")]
    [InlineData("  Director   Laptop  ", "Director_Laptop")]
    [InlineData("", "")]
    public void SanitizeFileName_CleansInvalidCharacters(string input, string expected)
    {
        Assert.Equal(expected, PathSecurity.SanitizeFileName(input));
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.0", "1.0.0")]
    [InlineData("v2", "2.0.0")]
    [InlineData("1.4.2-beta+abc", "1.4.2")]
    public void NormalizeVersion_ReturnsThreePartSemVer(string raw, string expected)
    {
        Assert.Equal(expected, PathSecurity.NormalizeVersion(raw));
    }

    [Theory]
    [InlineData("01_Work", true)]
    [InlineData("..\\Windows\\System32", false)]
    [InlineData("C:\\Windows", false)]
    [InlineData("foo/bar", false)]
    [InlineData("", false)]
    public void IsSafeRelativeSegment_RejectsTraversalAndRootedPaths(string segment, bool expected)
    {
        Assert.Equal(expected, PathSecurity.IsSafeRelativeSegment(segment));
    }

    [Fact]
    public void SafeCombineUnderRoot_BlocksPathEscape()
    {
        string root = @"C:\Users\jdoe";
        Assert.NotNull(PathSecurity.SafeCombineUnderRoot(root, @"AppData\Local\Google\Chrome\User Data"));
        Assert.Null(PathSecurity.SafeCombineUnderRoot(root, @"..\..\Windows\System32"));
        Assert.Null(PathSecurity.SafeCombineUnderRoot(root, @"C:\Windows\System32"));
    }

    [Fact]
    public void ExpandUserShellFolderPath_ExpandsToTargetProfileNotAdmin()
    {
        string expanded = PathSecurity.ExpandUserShellFolderPath(@"%USERPROFILE%\OneDrive\Desktop", @"C:\Users\director");
        Assert.Equal(@"C:\Users\director\OneDrive\Desktop", expanded);
    }

    [Theory]
    [InlineData("Z:", true)]
    [InlineData("z:", true)]
    [InlineData("ZZ:", false)]
    [InlineData("Z:\\", false)]
    [InlineData("Z: & calc", false)]
    public void IsValidDriveLetter_ValidatesStrictFormat(string drive, bool expected)
    {
        Assert.Equal(expected, PathSecurity.IsValidDriveLetter(drive));
    }

    [Theory]
    [InlineData(@"\\fileserver\Backups", true)]
    [InlineData(@"\\srv\share & whoami", false)]
    [InlineData(@"C:\Local", false)]
    [InlineData(@"\\onlyserver", false)]
    public void IsValidUncPath_ValidatesStrictUnc(string path, bool expected)
    {
        Assert.Equal(expected, PathSecurity.IsValidUncPath(path));
    }

    [Fact]
    public void CryptoBundleService_RoundTripsAndRejectsWrongPassphrase()
    {
        string src = Path.Combine(_tempRoot, "plain.bin");
        string enc = Path.Combine(_tempRoot, "plain.bin.enc");
        string dec = Path.Combine(_tempRoot, "plain_out.bin");

        byte[] original = RandomNumberGenerator.GetBytes(8192);
        File.WriteAllBytes(src, original);

        CryptoBundleService.EncryptFile(src, enc, "SuperSecret!2026");
        Assert.True(File.Exists(enc));

        CryptoBundleService.DecryptFile(enc, dec, "SuperSecret!2026");
        Assert.Equal(original, File.ReadAllBytes(dec));

        Assert.Throws<CryptographicException>(() =>
            CryptoBundleService.DecryptFile(enc, Path.Combine(_tempRoot, "bad.bin"), "WrongPass"));
    }

    [Fact]
    public async Task FileCopyEngine_SafeModeProtectsExisting_AndOverwriteArchivesToReplaced()
    {
        string logDir = Path.Combine(_tempRoot, "logs");
        var log = new AppLog(logDir);
        try
        {
            string srcFile = Path.Combine(_tempRoot, "src.txt");
            string dstFile = Path.Combine(_tempRoot, "dst.txt");
            string replacedDir = Path.Combine(_tempRoot, "_PM_Replaced");

            await File.WriteAllTextAsync(srcFile, "NEW CONTENT FROM BACKUP");
            await File.WriteAllTextAsync(dstFile, "EXISTING USER FILE");
            File.SetLastWriteTimeUtc(dstFile, DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(srcFile, DateTime.UtcNow);

            // 1. Safe mode (SkipExisting) must NOT overwrite existing file
            var statsSkip = new CopyStats();
            await FileCopyEngine.CopySingleFileAsync(
                srcFile, dstFile, "Files/dst.txt", 65536,
                ConflictPolicy.SkipExisting, replacedDir, true, false,
                "Test", statsSkip, null, log, CancellationToken.None);

            Assert.Equal(1, statsSkip.FilesSkipped);
            Assert.Equal("EXISTING USER FILE", await File.ReadAllTextAsync(dstFile));

            // 2. OverwriteOlder replaces older file AND backs up original to _PM_Replaced
            var statsOver = new CopyStats();
            await FileCopyEngine.CopySingleFileAsync(
                srcFile, dstFile, "Files/dst.txt", 65536,
                ConflictPolicy.OverwriteOlder, replacedDir, true, false,
                "Test", statsOver, null, log, CancellationToken.None);

            Assert.Equal(1, statsOver.FilesReplaced);
            Assert.Equal("NEW CONTENT FROM BACKUP", await File.ReadAllTextAsync(dstFile));
            Assert.Equal("EXISTING USER FILE", await File.ReadAllTextAsync(Path.Combine(replacedDir, "Files", "dst.txt")));
            Assert.True(statsOver.Checksums.ContainsKey("Files/dst.txt"));
        }
        finally
        {
            await log.CloseAsync();
        }
    }

    [Fact]
    public async Task VerifyBackupAsync_DetectsValidAndCorruptedFiles()
    {
        string logDir = Path.Combine(_tempRoot, "vlogs");
        string backupDir = Path.Combine(_tempRoot, "backup");
        Directory.CreateDirectory(backupDir);
        var log = new AppLog(logDir);

        try
        {
            string f1 = Path.Combine(backupDir, "doc.txt");
            await File.WriteAllTextAsync(f1, "Important Latvian text: āčēģīķļņšūž");
            string hash = await FileCopyEngine.ComputeFileSha256Async(f1, CancellationToken.None);

            await FileCopyEngine.WriteChecksumsFileAsync(backupDir, new Dictionary<string, string> { ["doc.txt"] = hash }, CancellationToken.None);

            var okRes = await FileCopyEngine.VerifyBackupAsync(backupDir, null, log, CancellationToken.None);
            Assert.True(okRes.IsValid);
            Assert.Equal(1, okRes.Passed);

            // Tamper with 1 byte -> must detect corruption!
            await File.WriteAllTextAsync(f1, "Important Latvian text: āčēģīķļņšūX");
            var badRes = await FileCopyEngine.VerifyBackupAsync(backupDir, null, log, CancellationToken.None);
            Assert.False(badRes.IsValid);
            Assert.Equal(1, badRes.Corrupted);
        }
        finally
        {
            await log.CloseAsync();
        }
    }

    [Fact]
    public async Task AppLog_WritesAndFlushesMultipleLinesWithoutDropping()
    {
        string logDir = Path.Combine(_tempRoot, "applog_regression");
        var log = new AppLog(logDir);

        for (int i = 1; i <= 50; i++)
            log.Info("TestArea", $"Line number {i}");

        await log.CloseAsync();

        Assert.True(File.Exists(log.FilePath));
        var lines = await File.ReadAllLinesAsync(log.FilePath);
        Assert.Equal(50, lines.Length);
        Assert.Contains("Line number 1", lines[0]);
        Assert.Contains("Line number 50", lines[49]);
    }

    [Theory]
    [InlineData(-1978335215, true)]   // 0x8A150011 Hash/Security check failed
    [InlineData(-2145844844, true)]   // 0x80190194 HTTP 404 Not Found
    [InlineData(-1978335189, false)]  // 0x8A15002B Already Installed
    [InlineData(0, false)]
    public void DescribeWingetExitCode_IdentifiesDownloadAndHashErrors(int code, bool expectedDownloadErr)
    {
        var (shortStatus, explanation, isDlErr) = SoftwareInstallerService.DescribeWingetExitCode(code);
        Assert.False(string.IsNullOrWhiteSpace(shortStatus));
        Assert.False(string.IsNullOrWhiteSpace(explanation));
        Assert.Equal(expectedDownloadErr, isDlErr);
    }

    [Fact]
    public void DriveDisconnectGuard_RecognizesDisconnectHResultsAndRemapNoOpWhenUnchanged()
    {
        var guard = new DriveDisconnectGuard(@"E:\Backups\2026-12-08_PC_User", null);
        Assert.Equal(@"E:\Backups\2026-12-08_PC_User\Files\doc.txt", guard.RemapPath(@"E:\Backups\2026-12-08_PC_User\Files\doc.txt"));
        Assert.True(DriveDisconnectGuard.IsDeviceDisconnectHResult(unchecked((int)0x80070015)));
        Assert.True(DriveDisconnectGuard.IsDeviceDisconnectHResult(unchecked((int)0x8007048F)));
        Assert.False(DriveDisconnectGuard.IsDeviceDisconnectHResult(0));
    }

    [Fact]
    public async Task AppLog_CopyCurrentLogToAsync_IncludesFinalSummaryLine()
    {
        string logDir = Path.Combine(_tempRoot, "flush_logs");
        string copiedPath = Path.Combine(_tempRoot, "copied_restore.log");
        var log = new AppLog(logDir);

        log.Info("Restore", "Step 1 done");
        log.Info("Restore", "=== RESTORE SUMMARY: Completed in 00:01 ===");
        await log.CopyCurrentLogToAsync(copiedPath);
        await log.CloseAsync();

        Assert.True(File.Exists(copiedPath));
        string content = await File.ReadAllTextAsync(copiedPath);
        Assert.Contains("Step 1 done", content);
        Assert.Contains("=== RESTORE SUMMARY: Completed in 00:01 ===", content);
    }

    [Fact]
    public void ChromiumStateHelper_StripsOsCryptAndMergesProfilesSafely()
    {
        string oldPcLocalState = """
        {
          "os_crypt": { "encrypted_key": "OLD_PC_DPAPI_SECRET" },
          "profile": {
            "info_cache": {
              "Default": { "name": "Old Default" },
              "Profile 1": { "name": "Work Profile" }
            }
          }
        }
        """;

        string targetPcLocalState = """
        {
          "os_crypt": { "encrypted_key": "NEW_PC_DPAPI_SECRET" },
          "profile": {
            "info_cache": {
              "Default": { "name": "New Default" }
            }
          }
        }
        """;

        string? sanitized = ChromiumStateHelper.ExtractSanitizedProfileStateJson(oldPcLocalState);
        Assert.NotNull(sanitized);
        Assert.DoesNotContain("OLD_PC_DPAPI_SECRET", sanitized!);
        Assert.Contains("Profile 1", sanitized!);

        var (merged, added) = ChromiumStateHelper.MergeProfileStateIntoTarget(targetPcLocalState, sanitized!, overwriteExistingInfoCache: false);
        Assert.Equal(1, added);
        Assert.Contains("NEW_PC_DPAPI_SECRET", merged);
        Assert.DoesNotContain("OLD_PC_DPAPI_SECRET", merged);

        var parsed = JsonNode.Parse(merged)!.AsObject();
        var cache = parsed["profile"]!["info_cache"]!.AsObject();
        Assert.Equal("New Default", cache["Default"]!["name"]!.GetValue<string>());
        Assert.Equal("Work Profile", cache["Profile 1"]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("S-1-5-21-548163607-507163572-30685228-1110:OneNote for Windows 10", true)]
    [InlineData("Canon LBP6020", false)]
    [InlineData("Microsoft Print to PDF", false)]
    [InlineData("Send To OneNote 2016", false)]
    public void IsVirtualPerUserOneNotePrinter_FiltersOnlySidPrefixedOneNote(string name, bool expected)
    {
        Assert.Equal(expected, RegistryProfileHelper.IsVirtualPerUserOneNotePrinter(name));
    }

    [Fact]
    public void BackupOptions_SelectionFingerprint_DetectsFolderChanges()
    {
        var opts = new BackupOptions
        {
            SourceProfile = new UserProfileInfo { ProfilePath = @"C:\Users\TestUser" },
            IncludeDesktop = true,
            IncludeVideos = false
        };
        string fp1 = opts.ComputeSelectionFingerprint();
        opts.IncludeVideos = true;
        string fp2 = opts.ComputeSelectionFingerprint();
        Assert.NotEqual(fp1, fp2);
    }

    [Fact]
    public void DriveDisconnectGuard_RemapsAcrossMultipleLetterChanges()
    {
        var guard = new DriveDisconnectGuard(@"E:\Backups\Job1", null);
        guard.UpdateActiveRoot(@"F:\Backups\Job1");
        Assert.Equal(@"F:\Backups\Job1\Files\a.txt", guard.RemapPath(@"E:\Backups\Job1\Files\a.txt"));

        // Second disconnect moves USB from F: to G:
        guard.UpdateActiveRoot(@"G:\Backups\Job1");
        Assert.Equal(@"G:\Backups\Job1\Files\b.txt", guard.RemapPath(@"E:\Backups\Job1\Files\b.txt"));
        Assert.Equal(@"G:\Backups\Job1\Files\c.txt", guard.RemapPath(@"F:\Backups\Job1\Files\c.txt"));
    }

    [Fact]
    public async Task FileCopyEngine_ForceOverwrite_ReplacesNewerFileAndArchivesOriginal()
    {
        var log = new AppLog(Path.Combine(_tempRoot, "force_logs"));
        try
        {
            string src = Path.Combine(_tempRoot, "Bookmarks_old");
            string dst = Path.Combine(_tempRoot, "Bookmarks_target");
            string replacedDir = Path.Combine(_tempRoot, "_PM_Replaced_Force");

            await File.WriteAllTextAsync(src, "OLD PC BOOKMARKS");
            await File.WriteAllTextAsync(dst, "FRESH EMPTY CHROME BOOKMARKS");
            // Make target NEWER than source (simulates freshly opened Chrome on new PC!)
            File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddDays(-5));
            File.SetLastWriteTimeUtc(dst, DateTime.UtcNow);

            var stats = new CopyStats();
            await FileCopyEngine.CopySingleFileAsync(
                src, dst, "Browsers/Chrome/Default/Bookmarks", 65536,
                ConflictPolicy.ForceOverwrite, replacedDir, false, false,
                "Chrome", stats, null, log, CancellationToken.None, null, logSkipDetails: true);

            Assert.Equal(1, stats.FilesReplaced);
            Assert.Equal("OLD PC BOOKMARKS", await File.ReadAllTextAsync(dst));
            Assert.Equal("FRESH EMPTY CHROME BOOKMARKS", await File.ReadAllTextAsync(Path.Combine(replacedDir, "Browsers", "Chrome", "Default", "Bookmarks")));
        }
        finally
        {
            await log.CloseAsync();
        }
    }

    [Fact]
    public void InvariantFormatting_IsIndependentOfRegionalCulture()
    {
        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("lv-LV");
            Assert.Equal("16.07 GB", HeavyFileInfo.FormatSize(17_255_030_784L));
            var jr = new JobResult { TotalFilesCopied = 2799, TotalBytesCopied = 17_255_030_784L };
            Assert.Contains("Copied: 2,799 (16.07 GB)", jr.SummaryLine);
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void App_ParseInternalArgs_StripsShadowFlagsAndKeepsCliArgs()
    {
        var (isShadow, originDir, originExe, userArgs) = App.ParseInternalArgs(new[]
        {
            "--pm-shadow",
            "--pm-origin-dir=E:\\Dist",
            "--pm-origin-exe=E:\\Dist\\ProfileMigrate.exe",
            "/verify",
            "/src:E:\\Dist\\Backups\\Job1"
        });

        Assert.True(isShadow);
        Assert.Equal(@"E:\Dist", originDir);
        Assert.Equal(@"E:\Dist\ProfileMigrate.exe", originExe);
        Assert.Equal(2, userArgs.Length);
        Assert.Equal("/verify", userArgs[0]);
    }

    [Fact]
    public void ChromiumStateHelper_ForceOverwrite_PromotesLastUsedProfile()
    {
        string backupState = """
        {
          "profile": {
            "last_used": "Profile 10",
            "last_active_profiles": ["Profile 10"],
            "info_cache": {
              "Profile 10": { "name": "Geografija" }
            }
          }
        }
        """;

        string targetState = """
        {
          "os_crypt": { "encrypted_key": "KEEP_ME" },
          "profile": {
            "last_used": "Default",
            "last_active_profiles": ["Default"],
            "info_cache": {
              "Default": { "name": "Empty Default" }
            }
          }
        }
        """;

        var (merged, added) = ChromiumStateHelper.MergeProfileStateIntoTarget(targetState, backupState, overwriteExistingInfoCache: true);
        Assert.Equal(1, added);
        var parsed = JsonNode.Parse(merged)!.AsObject();
        Assert.Equal("Profile 10", parsed["profile"]!["last_used"]!.GetValue<string>());
        Assert.Equal("KEEP_ME", parsed["os_crypt"]!["encrypted_key"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(unchecked((int)0x800703EE), true)] // ERROR_FILE_INVALID (volume dismounted)
    [InlineData(unchecked((int)0x8007048F), true)] // ERROR_DEVICE_NOT_CONNECTED
    [InlineData(unchecked((int)0x80070015), true)] // ERROR_NOT_READY
    [InlineData(unchecked((int)0x80070005), false)] // E_ACCESSDENIED (not disconnect)
    public void DriveDisconnectGuard_RecognizesUsbDisconnectHResults(int hresult, bool expected)
    {
        Assert.Equal(expected, DriveDisconnectGuard.IsDeviceDisconnectHResult(hresult));
    }

    [Fact]
    public void DesktopLayoutService_MapIconPosition_PreservesExactOnSameResolution()
    {
        var (x, y) = DesktopLayoutService.MapIconPosition(240, 520, 1920, 1040, 1920, 1040);
        Assert.Equal(240, x);
        Assert.Equal(520, y);
    }

    [Fact]
    public void DesktopLayoutService_MapIconPosition_KeepsLeftCompactAndAnchorsRightOnLargerScreen()
    {
        // Moving from 1366x728 laptop to 1920x1040 desktop monitor
        var (leftX, leftY) = DesktopLayoutService.MapIconPosition(20, 110, 1366, 728, 1920, 1040);
        Assert.Equal(20, leftX);
        Assert.Equal(110, leftY);

        // Right-bottom corner icon (e.g. Recycle Bin at 1280, 640 on 1366x728 -> anchored to right/bottom on 1920x1040)
        var (rightX, bottomY) = DesktopLayoutService.MapIconPosition(1280, 640, 1366, 728, 1920, 1040);
        Assert.Equal(1920 - (1366 - 1280), rightX);
        Assert.Equal(1040 - (728 - 640), bottomY);
    }

    [Fact]
    public void DesktopLayoutService_MapIconPosition_ScalesAndClampsOnSmallerScreen()
    {
        // Moving from 2560x1400 monitor down to 1366x728 laptop: must stay strictly on-screen!
        var (x, y) = DesktopLayoutService.MapIconPosition(2500, 1360, 2560, 1400, 1366, 728);
        Assert.InRange(x, 0, 1366 - 64);
        Assert.InRange(y, 0, 728 - 64);
    }

    [Fact]
    public void DesktopLayoutService_MatchIconLabel_HandlesExactLocalizedAndHiddenExtensions()
    {
        var saved = new List<DesktopIconPosition>
        {
            new() { Name = "Miskaste", X = 1800, Y = 900 },
            new() { Name = "Erasmus+.docx", X = 20, Y = 120 },
            new() { Name = "Report.pdf", X = 20, Y = 220 },
            new() { Name = "Report.docx", X = 20, Y = 320 }
        };
        var used = new HashSet<int>();

        // Localized Latvian -> English system icon match
        Assert.Equal(0, DesktopLayoutService.MatchIconLabel("Recycle Bin", saved, used));
        // Localized Russian -> Latvian system icon match
        Assert.Equal(0, DesktopLayoutService.MatchIconLabel("Корзина", saved, used));

        // Unambiguous stem match when target hides file extensions ("Erasmus+" matches "Erasmus+.docx")
        Assert.Equal(1, DesktopLayoutService.MatchIconLabel("Erasmus+", saved, used));

        // Ambiguous stem ("Report" could match Report.pdf or Report.docx) must NOT guess wrong
        Assert.Equal(-1, DesktopLayoutService.MatchIconLabel("Report", saved, used));
        // Exact match still resolves Report.docx cleanly
        Assert.Equal(3, DesktopLayoutService.MatchIconLabel("Report.docx", saved, used));
    }

    [Theory]
    [InlineData(@"C:\Users\TEMP", true)]
    [InlineData(@"C:\Users\TEMP.DVG", true)]
    [InlineData(@"C:\Users\TEMP.DOMAIN.001", true)]
    [InlineData(@"C:\Users\valerijs.dudenics", false)]
    [InlineData(@"C:\Users\Geografija", false)]
    public void ProfileScanner_IsTemporaryProfilePath_DetectsTempProfiles(string path, bool expected)
    {
        Assert.Equal(expected, ProfileScannerService.IsTemporaryProfilePath(path, sid: null));
    }

    [Theory]
    [InlineData(@"C:\Users\Geografija\Desktop\Map.docx", @"C:\Users\Geografija", @"C:\Users\valerijs.dudenics", @"C:\Users\valerijs.dudenics\Desktop\Map.docx")]
    [InlineData(@"C:\Users\Geografija", @"C:\Users\Geografija", @"C:\Users\valerijs.dudenics", @"C:\Users\valerijs.dudenics")]
    [InlineData(@"C:\Program Files\App\app.exe", @"C:\Users\Geografija", @"C:\Users\valerijs.dudenics", null)]
    [InlineData(@"C:\Users\Geografija2\file.txt", @"C:\Users\Geografija", @"C:\Users\valerijs.dudenics", null)]
    public void ShortcutFixer_TryRewriteProfilePrefix_RewritesSafely(string val, string oldP, string newP, string? expected)
    {
        Assert.Equal(expected, ShortcutFixerService.TryRewriteProfilePrefix(val, oldP, newP));
    }

    [Fact]
    public void DiskHealthService_EvaluateDiskStatus_FlagsHealthyWarningAndCritical()
    {
        var ok = new DiskHealthEntry { HealthStatus = "Healthy", TemperatureC = 36, WearPercent = 12, ReadErrorsTotal = 0 };
        Assert.Equal(DiskHealthLevel.Healthy, DiskHealthService.EvaluateDiskStatus(ok).Level);

        var worn = new DiskHealthEntry { HealthStatus = "Healthy", TemperatureC = 40, WearPercent = 91 };
        Assert.Equal(DiskHealthLevel.Warning, DiskHealthService.EvaluateDiskStatus(worn).Level);

        var failing = new DiskHealthEntry { HealthStatus = "Unhealthy", OperationalStatus = "Predictive Failure" };
        Assert.Equal(DiskHealthLevel.Critical, DiskHealthService.EvaluateDiskStatus(failing).Level);
    }

    [Fact]
    public void BrowserBackupExtras_ConvertsChromiumBookmarksToNetscapeHtml()
    {
        string json = """
        {
          "roots": {
            "bookmark_bar": {
              "type": "folder",
              "name": "Bookmarks bar",
              "children": [
                { "type": "url", "name": "E-klase & School", "url": "https://www.eklase.lv/" }
              ]
            }
          }
        }
        """;

        string? html = BrowserBackupExtrasService.ConvertChromiumBookmarksJsonToNetscapeHtml(json, "Chrome Test");
        Assert.NotNull(html);
        Assert.Contains("NETSCAPE-Bookmark-file-1", html);
        Assert.Contains("https://www.eklase.lv/", html);
        Assert.Contains("E-klase &amp; School", html);
    }

    [Fact]
    public void HistoryLogService_FormatCsvRow_EscapesCommasAndQuotes()
    {
        var row = HistoryLogService.FormatCsvRow(new HistoryEntry
        {
            TimestampLocal = new DateTime(2026, 12, 9, 10, 30, 0),
            Operation = "Restore",
            SourcePc = "317-1",
            TargetPc = "DESKTOP-L2F2ORR",
            UserName = "valerijs.dudenics",
            TotalBytes = 1024 * 1024,
            FilesCopied = 42,
            Errors = 0,
            Status = "Completed",
            Duration = TimeSpan.FromMinutes(3),
            Note = "Room 317, \"Geografija\" PC"
        });

        Assert.Contains("\"Room 317, \"\"Geografija\"\" PC\"", row);
        Assert.StartsWith("2026-12-09 10:30:00,Restore,317-1,DESKTOP-L2F2ORR", row);
    }

    [Theory]
    [InlineData(true, 20.0, 100L * 1024 * 1024, 12.0 * 1024 * 1024, true)]
    [InlineData(true, 20.0, 100L * 1024 * 1024, 45.0 * 1024 * 1024, false)]
    [InlineData(false, 20.0, 100L * 1024 * 1024, 10.0 * 1024 * 1024, false)]
    [InlineData(true, 5.0, 100L * 1024 * 1024, 10.0 * 1024 * 1024, false)]
    public void ProgressTracker_ShouldWarnSlowUsb_EvaluatesCorrectly(bool checkUsb, double elapsed, long doneBytes, double speed, bool expected)
    {
        Assert.Equal(expected, ProgressTracker.ShouldWarnSlowUsb(checkUsb, elapsed, doneBytes, speed));
    }

    [Theory]
    [InlineData("Windows", true)]
    [InlineData("$Recycle.Bin", true)]
    [InlineData("Program Files (x86)", true)]
    [InlineData("Skolas_Dokumenti", false)]
    public void OffProfileScanner_IsIgnoredSystemRootFolder_FiltersSystemDirs(string name, bool expected)
    {
        Assert.Equal(expected, OffProfileScannerService.IsIgnoredSystemRootFolder(name));
    }

    [Fact]
    public void CryptoBundleService_ChunkedV2_RoundTripAndTamperDetection()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pm_test_crypto_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string plainIn = Path.Combine(dir, "in.bin");
            string encOut = Path.Combine(dir, "out.enc");
            string plainOut = Path.Combine(dir, "dec.bin");

            // 15 KB payload with 4 KB chunk size -> spans 4 chunks (3 full + 1 partial)
            byte[] data = new byte[15 * 1024 + 137];
            Random.Shared.NextBytes(data);
            File.WriteAllBytes(plainIn, data);

            CryptoBundleService.EncryptFile(plainIn, encOut, "SuperSecretPassphrase123!", chunkSize: 4096);
            CryptoBundleService.DecryptFile(encOut, plainOut, "SuperSecretPassphrase123!");
            Assert.Equal(data, File.ReadAllBytes(plainOut));

            // Wrong passphrase must fail
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                CryptoBundleService.DecryptFile(encOut, plainOut, "WrongPassphrase123!"));

            // Truncated bundle must fail (even if truncated cleanly between chunks!)
            byte[] encBytes = File.ReadAllBytes(encOut);
            string truncFile = Path.Combine(dir, "trunc.enc");
            File.WriteAllBytes(truncFile, encBytes[..(encBytes.Length - 200)]);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                CryptoBundleService.DecryptFile(truncFile, plainOut, "SuperSecretPassphrase123!"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  ProfileMigrate.exe", true)]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", true)]
    [InlineData("<html>404 Not Found</html>", false)]
    [InlineData("abcd1234", false)]
    [InlineData("", false)]
    public void UpdateService_TryParseStrictSha256_FailsClosedOnInvalidInput(string content, bool expected)
    {
        bool ok = UpdateService.TryParseStrictSha256(content, out string hex);
        Assert.Equal(expected, ok);
        if (expected) Assert.Equal(64, hex.Length);
    }

    [Fact]
    public void FileCopyEngine_IsCloudOnlyPlaceholder_DoesNotFlagPlainUnpinned()
    {
        const FileAttributes unpinned = (FileAttributes)0x00100000;
        const FileAttributes recallOnData = (FileAttributes)0x00400000;
        const FileAttributes recallOnOpen = (FileAttributes)0x00040000;

        Assert.False(FileCopyEngine.IsCloudOnlyPlaceholder(FileAttributes.Archive));
        Assert.False(FileCopyEngine.IsCloudOnlyPlaceholder(unpinned));
        Assert.True(FileCopyEngine.IsCloudOnlyPlaceholder(FileAttributes.Offline));
        Assert.True(FileCopyEngine.IsCloudOnlyPlaceholder(recallOnData));
        Assert.True(FileCopyEngine.IsCloudOnlyPlaceholder(recallOnOpen));
    }

    [Fact]
    public void PathSecurity_ExpandUserShellFolderPath_DoesNotLeakAdminEnvVars()
    {
        var volatileEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HOMESHARE"] = @"\\fileserver\users\teacher1"
        };
        var unknowns = new List<string>();

        string p1 = PathSecurity.ExpandUserShellFolderPath(@"%USERPROFILE%\Documents", @"C:\Users\teacher1", "DVG\\teacher1", volatileEnv, u => unknowns.Add(u));
        Assert.Equal(@"C:\Users\teacher1\Documents", p1);

        string p2 = PathSecurity.ExpandUserShellFolderPath(@"%HOMESHARE%\Desktop", @"C:\Users\teacher1", "DVG\\teacher1", volatileEnv, u => unknowns.Add(u));
        Assert.Equal(@"\\fileserver\users\teacher1\Desktop", p2);

        string p3 = PathSecurity.ExpandUserShellFolderPath(@"%APPDATA%\Test\%USERNAME%", @"C:\Users\teacher1", "DVG\\teacher1", volatileEnv, u => unknowns.Add(u));
        Assert.Equal(@"C:\Users\teacher1\AppData\Roaming\Test\teacher1", p3);
        Assert.Empty(unknowns);

        string p4 = PathSecurity.ExpandUserShellFolderPath(@"%UNKNOWN_CUSTOM_VAR%\Docs", @"C:\Users\teacher1", "DVG\\teacher1", volatileEnv, u => unknowns.Add(u));
        Assert.Equal(@"%UNKNOWN_CUSTOM_VAR%\Docs", p4);
        Assert.Contains("UNKNOWN_CUSTOM_VAR", unknowns);
    }

    [Theory]
    [InlineData("Google Chrome.lnk", true)]
    [InlineData("desktop.ini", true)]
    [InlineData("Schedule_2026.docx", false)]
    [InlineData("Map.pdf", false)]
    public void ProfileScanner_IsPublicDesktopSkippedFile_SkipsLnkAndDesktopIni(string fileName, bool expected)
    {
        Assert.Equal(expected, ProfileScannerService.IsPublicDesktopSkippedFile(fileName));
    }

    [Fact]
    public void CliRunner_ResolvePassphraseFromFlags_ReadsPassFileCleanly()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "pm_pass_" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        try
        {
            File.WriteAllText(tmp, "MySuperSecretPass123!\r\n");
            var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["passfile"] = tmp };
            Assert.Equal("MySuperSecretPass123!", CliRunner.ResolvePassphraseFromFlags(flags));
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public async Task AppLog_WriteCrashSync_WritesToPrimaryLogWhileWriterIsActive()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pm_logtest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var log = new AppLog(dir);
            log.Info("Test", "Normal startup line");
            await log.FlushAsync();

            log.WriteCrashSync("Crash", "Simulated unhandled exception", new InvalidOperationException("Boom"));
            await log.CloseAsync();

            Assert.False(log.IsUsingTempFallback);
            string text = File.ReadAllText(log.PrimaryFilePath);
            Assert.Contains("Simulated unhandled exception", text);
            Assert.Contains("Boom", text);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void DesktopLayoutService_ResolveDesktopIconPlacements_EvacuatesCollidingDomainIconsAndTracksMissing()
    {
        var current = new List<(int Index, string Label, int CurX, int CurY)>
        {
            (0, "Company Portal", 20, 10),    // Pre-existing domain icon occupying top-left cell
            (1, "Google Chrome", 20, 110),    // Saved user icon
            (2, "Work Folder", 95, 10),       // Saved user icon
            (3, "Corp VPN", 95, 110)          // Pre-existing domain icon in free cell (should stay put)
        };

        var saved = new List<DesktopIconPosition>
        {
            new() { Name = "Google Chrome", X = 20, Y = 10 }, // Wants the exact slot occupied by Company Portal!
            new() { Name = "Work Folder", X = 20, Y = 110 },
            new() { Name = "DeletedApp", X = 20, Y = 210 }    // Missing on target PC
        };

        var placements = DesktopLayoutService.ResolveDesktopIconPlacements(
            current, saved,
            srcWorkW: 1920, srcWorkH: 1040,
            dstWorkLeft: 0, dstWorkTop: 0, dstWorkW: 1920, dstWorkH: 1040,
            cellW: 75, cellH: 100,
            out var missing);

        // DeletedApp must be reported in missing
        Assert.Single(missing);
        Assert.Equal("DeletedApp", missing[0]);

        // Phase 1 must relocate "Company Portal" FIRST before placing matched icons
        Assert.Equal(3, placements.Count); // 1 relocated + 2 matched ("Corp VPN" had no collision -> untouched)
        Assert.True(placements[0].IsRelocatedUnmatched);
        Assert.Equal("Company Portal", placements[0].Label);
        Assert.True(placements[0].X > 200); // Moved to free right-side column

        // Phase 2 places matched user icons at exact restored coordinates without colliding with Company Portal
        var chrome = placements.Single(p => p.Label == "Google Chrome");
        Assert.False(chrome.IsRelocatedUnmatched);
        Assert.Equal(20, chrome.X);
        Assert.Equal(10, chrome.Y);

        var folder = placements.Single(p => p.Label == "Work Folder");
        Assert.False(folder.IsRelocatedUnmatched);
        Assert.Equal(20, folder.X);
        Assert.Equal(110, folder.Y);
    }

    [Theory]
    [InlineData(@"%LOCALAPPDATA%\Programs\App\app.exe", @"C:\Users\Geografija", @"C:\Users\ViesisDVG", @"C:\Users\eduards.pavlovs", null)]
    [InlineData(@"C:\Users\Geografija\AppData\Roaming\Zoom\bin\Zoom.exe", @"C:\Users\Geografija", @"C:\Users\ViesisDVG", @"C:\Users\eduards.pavlovs", @"C:\Users\ViesisDVG\AppData\Roaming\Zoom\bin\Zoom.exe")]
    [InlineData(@"C:\Users\eduards.pavlovs\AppData\Local\Programs\Promethean\App.exe", @"C:\Users\Geografija", @"C:\Users\ViesisDVG", @"C:\Users\eduards.pavlovs", @"C:\Users\ViesisDVG\AppData\Local\Programs\Promethean\App.exe")]
    [InlineData(@"C:\Program Files\7-Zip\7zFM.exe", @"C:\Users\Geografija", @"C:\Users\ViesisDVG", @"C:\Users\eduards.pavlovs", null)]
    public void ShortcutFixer_TryRewriteShortcutPath_PreservesEnvVarsAndFixesAdminProfileLeak(
        string val, string oldP, string newP, string procP, string? expected)
    {
        Assert.Equal(expected, ShortcutFixerService.TryRewriteShortcutPath(val, oldP, newP, procP));
    }

    [Theory]
    [InlineData("~$Normal.dotm", true)]
    [InlineData("~$maiņas sarakstā 22_02.docx", true)]
    [InlineData("151PaRe3.jpg.pmtmp_e43b7d", true)]
    [InlineData("manifest.json.pmtmp", true)]
    [InlineData(".DS_Store", true)]
    [InlineData("._Photo.jpg", true)]
    [InlineData("151PaRe3.jpg", false)]
    [InlineData("Normal.dotm", false)]
    public void ProfileScanner_IsExcludedTransientFile_FiltersOfficeLocksAndOrphanedPmtmp(string fileName, bool expected)
    {
        Assert.Equal(expected, ProfileScannerService.IsExcludedTransientFile(fileName));
    }

    [Fact]
    public void DriveDisconnectGuard_CleanupAllPartialTempFiles_RemovesNestedOrphanedPmtmp()
    {
        string root = Path.Combine(_tempRoot, "orphan_cleanup");
        string sub = Path.Combine(root, "Files", "Desktop", "Photos");
        Directory.CreateDirectory(sub);

        string goodFile = Path.Combine(sub, "151PaRe3.jpg");
        string orphan1 = Path.Combine(sub, "151PaRe3.jpg.pmtmp_e43b7d");
        string orphan2 = Path.Combine(root, "Files", "Documents", "doc.docx.pmtmp_11aa22");
        Directory.CreateDirectory(Path.GetDirectoryName(orphan2)!);

        File.WriteAllText(goodFile, "valid");
        File.WriteAllText(orphan1, "partial1");
        File.WriteAllText(orphan2, "partial2");

        int removed = DriveDisconnectGuard.CleanupAllPartialTempFiles(root);
        Assert.Equal(2, removed);
        Assert.True(File.Exists(goodFile));
        Assert.False(File.Exists(orphan1));
        Assert.False(File.Exists(orphan2));
    }

    [Theory]
    [InlineData(true, 25.0, 200L * 1024 * 1024, 15.0 * 1024 * 1024, 14.0 * 1024 * 1024, true)]
    [InlineData(true, 25.0, 200L * 1024 * 1024, 19.4 * 1024 * 1024, 52.0 * 1024 * 1024, false)] // Brief dip when overall average is USB 3.0!
    [InlineData(true, 10.0, 200L * 1024 * 1024, 12.0 * 1024 * 1024, 12.0 * 1024 * 1024, false)] // Too early
    [InlineData(false, 25.0, 200L * 1024 * 1024, 10.0 * 1024 * 1024, 10.0 * 1024 * 1024, false)]
    public void ProgressTracker_ShouldWarnSlowUsbSustained_IgnoresBriefCacheDipWhenAverageIsFast(
        bool checkUsb, double elapsed, long doneBytes, double windowSpeed, double avgSpeed, bool expected)
    {
        Assert.Equal(expected, ProgressTracker.ShouldWarnSlowUsbSustained(checkUsb, elapsed, doneBytes, windowSpeed, avgSpeed));
    }

    [Fact]
    public void ProgressTracker_ComputeSmoothedEta_ReturnsNullWhenStalledOrFlushing()
    {
        // Stalled at 0.1 MB/s during flash cache flush -> must NOT output 3422:11
        Assert.Null(ProgressTracker.ComputeSmoothedEta(10_000_000_000L, 1_000_000_000L, 100_000.0, 20_000_000.0));

        // Normal transfer at 50 MB/s -> valid ETA
        var eta = ProgressTracker.ComputeSmoothedEta(2_000_000_000L, 1_000_000_000L, 50_000_000.0, 50_000_000.0);
        Assert.NotNull(eta);
        Assert.InRange(eta!.Value.TotalSeconds, 19.0, 21.0);
    }
}
