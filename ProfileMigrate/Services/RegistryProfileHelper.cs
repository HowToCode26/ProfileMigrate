using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class RegistryProfileHelper
{
    private static readonly (string Category, string ValueName, string DefaultSubFolder)[] ShellFolderMap =
    {
        ("Desktop",   "Desktop",                                  "Desktop"),
        ("Documents", "Personal",                                 "Documents"),
        ("Downloads", "{374DE290-123F-4565-9164-39C4925E467B}",   "Downloads"),
        ("Pictures",  "My Pictures",                              "Pictures"),
        ("Videos",    "My Video",                                 "Videos"),
        ("Music",     "My Music",                                 "Music")
    };

    /// <summary>Filters out per-SID virtual UWP OneNote printers that accumulate on multi-user domain machines.</summary>
    public static bool IsVirtualPerUserOneNotePrinter(string? printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName)) return false;
        return printerName.StartsWith("S-1-5-", StringComparison.OrdinalIgnoreCase) &&
               printerName.Contains(":OneNote", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetProfilesDirectory()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            var dir = key?.GetValue("ProfilesDirectory")?.ToString();
            if (!string.IsNullOrWhiteSpace(dir))
                return Environment.ExpandEnvironmentVariables(dir);
        }
        catch { }
        return @"C:\Users";
    }

    public static List<(string Sid, string ProfilePath, string AccountName)> EnumerateProfileListEntries(AppLog? log = null)
    {
        var list = new List<(string Sid, string ProfilePath, string AccountName)>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key == null) return list;

            foreach (var sidStr in key.GetSubKeyNames())
            {
                if (!sidStr.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) &&
                    !sidStr.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    using var sub = key.OpenSubKey(sidStr);
                    var rawPath = sub?.GetValue("ProfileImagePath")?.ToString();
                    if (string.IsNullOrWhiteSpace(rawPath)) continue;

                    string expanded = Environment.ExpandEnvironmentVariables(rawPath).TrimEnd('\\');
                    if (!Directory.Exists(expanded)) continue;

                    string accountName = TryTranslateSid(sidStr) ?? IOPath.GetFileName(expanded);
                    list.Add((sidStr, expanded, accountName));
                }
                catch (Exception ex)
                {
                    log?.Debug("Registry", $"Skipped ProfileList entry {sidStr}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Warn("Registry", "Could not enumerate ProfileList", ex);
        }
        return list;
    }

    public static string? TryTranslateSid(string sidString)
    {
        try
        {
            var sid = new SecurityIdentifier(sidString);
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch
        {
            return null;
        }
    }

    public static string? FindSidByProfilePath(string profilePath)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key == null) return null;

            string normalized = profilePath.TrimEnd('\\');
            foreach (var subName in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(subName);
                var raw = sub?.GetValue("ProfileImagePath")?.ToString();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var imgPath = Environment.ExpandEnvironmentVariables(raw).TrimEnd('\\');
                if (string.Equals(imgPath, normalized, StringComparison.OrdinalIgnoreCase))
                    return subName;
            }
        }
        catch { }
        return null;
    }

    private sealed class ActiveHiveContext
    {
        public string ProfilePath { get; init; } = string.Empty;
        public RegistryKey RootKey { get; init; } = null!;
        public bool Writable { get; init; }
        public string? MountedHiveName { get; init; }
        public bool OwnsRootKey { get; init; }
    }

    private static readonly AsyncLocal<ActiveHiveContext?> CurrentHiveSession = new();

    private sealed class HiveSessionScope : IDisposable
    {
        private readonly ActiveHiveContext? _previous;
        private readonly ActiveHiveContext? _active;
        private readonly string _userName;
        private readonly AppLog? _log;
        private bool _disposed;

        public HiveSessionScope(ActiveHiveContext? previous, ActiveHiveContext? active, string userName, AppLog? log)
        {
            _previous = previous;
            _active = active;
            _userName = userName;
            _log = log;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentHiveSession.Value = _previous;
            if (_active == null) return;
            if (_active.OwnsRootKey) { try { _active.RootKey.Dispose(); } catch { } }
            if (!string.IsNullOrEmpty(_active.MountedHiveName))
                UnloadTempHive(_active.MountedHiveName, _userName, _log);
        }
    }

    public static IDisposable BeginHiveSession(UserProfileInfo profile, bool writable, AppLog? log = null)
    {
        var previous = CurrentHiveSession.Value;
        string cleanTarget = profile.ProfilePath.TrimEnd('\\');
        string currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');

        if (string.Equals(cleanTarget, currentProfile, StringComparison.OrdinalIgnoreCase))
        {
            var ctx = new ActiveHiveContext { ProfilePath = cleanTarget, RootKey = Registry.CurrentUser, Writable = true, OwnsRootKey = false };
            CurrentHiveSession.Value = ctx;
            return new HiveSessionScope(previous, ctx, profile.UserName, log);
        }

        string? sid = profile.Sid ?? FindSidByProfilePath(profile.ProfilePath);
        if (!string.IsNullOrEmpty(sid))
        {
            try
            {
                var loadedKey = Registry.Users.OpenSubKey(sid, writable);
                if (loadedKey != null)
                {
                    var ctx = new ActiveHiveContext { ProfilePath = cleanTarget, RootKey = loadedKey, Writable = writable, OwnsRootKey = true };
                    CurrentHiveSession.Value = ctx;
                    return new HiveSessionScope(previous, ctx, profile.UserName, log);
                }
            }
            catch (Exception ex) { log?.Debug("Registry", $"HKU\\{sid} not openable directly ({ex.Message}); attempting single-session reg load."); }
        }

        string ntuser = IOPath.Combine(profile.ProfilePath, "NTUSER.DAT");
        if (!File.Exists(ntuser))
            return new HiveSessionScope(previous, null, profile.UserName, log);

        string hiveName = "PM_HIVE_" + Guid.NewGuid().ToString("N")[..10];
        if (!RunRegCommand($"load HKU\\{hiveName} \"{ntuser}\"", log))
        {
            log?.Warn("Registry", $"Could not mount NTUSER.DAT for '{profile.UserName}' (hive may be locked by Windows).");
            return new HiveSessionScope(previous, null, profile.UserName, log);
        }

        var tempKey = Registry.Users.OpenSubKey(hiveName, writable);
        if (tempKey == null)
        {
            UnloadTempHive(hiveName, profile.UserName, log);
            return new HiveSessionScope(previous, null, profile.UserName, log);
        }

        log?.FileOnly(LogLevel.Debug, "Registry", $"Mounted single-session hive HKU\\{hiveName} for '{profile.UserName}'.");
        var mountedCtx = new ActiveHiveContext { ProfilePath = cleanTarget, RootKey = tempKey, Writable = writable, MountedHiveName = hiveName, OwnsRootKey = true };
        CurrentHiveSession.Value = mountedCtx;
        return new HiveSessionScope(previous, mountedCtx, profile.UserName, log);
    }

    private static void UnloadTempHive(string hiveName, string userName, AppLog? log)
    {
        bool unloaded = false;
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (RunRegCommand($"unload HKU\\{hiveName}", log)) { unloaded = true; break; }
            Thread.Sleep(250 * attempt);
        }
        if (!unloaded)
            log?.Error("Registry", $"CRITICAL: Failed to unload temporary hive HKU\\{hiveName} for '{userName}'. Run 'reg unload HKU\\{hiveName}' manually before the user signs in!");
        else
            log?.FileOnly(LogLevel.Debug, "Registry", $"Unloaded temporary hive HKU\\{hiveName} cleanly.");
    }

    public static bool WithUserHive(UserProfileInfo profile, bool writable, Action<RegistryKey> action, AppLog? log = null)
    {
        string cleanTarget = profile.ProfilePath.TrimEnd('\\');
        var active = CurrentHiveSession.Value;
        if (active != null && string.Equals(active.ProfilePath, cleanTarget, StringComparison.OrdinalIgnoreCase) && (!writable || active.Writable))
        {
            action(active.RootKey);
            return true;
        }

        using var scope = BeginHiveSession(profile, writable, log);
        var scoped = CurrentHiveSession.Value;
        if (scoped == null || !string.Equals(scoped.ProfilePath, cleanTarget, StringComparison.OrdinalIgnoreCase))
            return false;

        action(scoped.RootKey);
        return true;
    }

    public static void BackupRegistryKeyToReplaced(RegistryKey userKey, string subPath, string? replacedBackupRoot, AppLog? log = null)
    {
        if (string.IsNullOrWhiteSpace(replacedBackupRoot)) return;
        try
        {
            using var sub = userKey.OpenSubKey(subPath, writable: false);
            if (sub == null) return;

            var snapshot = new Dictionary<string, object?>();
            foreach (var name in sub.GetValueNames())
            {
                var val = sub.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                snapshot[name] = val is byte[] bytes ? Convert.ToBase64String(bytes) : val;
            }
            if (snapshot.Count == 0) return;

            string regDir = IOPath.Combine(replacedBackupRoot, "Registry");
            Directory.CreateDirectory(regDir);
            string safeName = PathSecurity.SanitizeFileName(subPath.Replace('\\', '_')) + ".json";
            File.WriteAllText(IOPath.Combine(regDir, safeName), JsonSerializer.Serialize(snapshot, SettingsService.JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception ex) { log?.Debug("Registry", $"Could not archive registry snapshot for '{subPath}': {ex.Message}"); }
    }

    private static bool RunRegCommand(string args, AppLog? log)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return false;

            if (!p.WaitForExit(10000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                log?.Warn("Registry", $"reg.exe timed out after 10s: {args}");
                return false;
            }
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            log?.Warn("Registry", $"reg.exe execution failed ({args})", ex);
            return false;
        }
    }

    public static Dictionary<string, string> ResolveUserShellFolders(UserProfileInfo profile, AppLog? log = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cat, _, defSub) in ShellFolderMap)
            result[cat] = IOPath.Combine(profile.ProfilePath, defSub);

        WithUserHive(profile, writable: false, userKey =>
        {
            try
            {
                var volatileEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using var ve = userKey.OpenSubKey("Volatile Environment", writable: false);
                    if (ve != null)
                    {
                        foreach (var vn in ve.GetValueNames())
                        {
                            string? vv = ve.GetValue(vn)?.ToString();
                            if (!string.IsNullOrWhiteSpace(vv)) volatileEnv[vn] = vv;
                        }
                    }
                }
                catch { }

                using var usf = userKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                if (usf == null) return;

                foreach (var (cat, valName, _) in ShellFolderMap)
                {
                    var raw = usf.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    bool hadUnknown = false;
                    string expanded = PathSecurity.ExpandUserShellFolderPath(
                        raw, profile.ProfilePath, profile.AccountName, volatileEnv,
                        unknownVar =>
                        {
                            hadUnknown = true;
                            log?.Warn("Registry", $"Unrecognized environment variable '%{unknownVar}%' in User Shell Folder '{cat}' for '{profile.UserName}'; keeping default path.");
                        });
                    if (!hadUnknown && !string.IsNullOrWhiteSpace(expanded))
                        result[cat] = expanded.TrimEnd('\\');
                }
            }
            catch (Exception ex)
            {
                log?.Warn("Registry", $"Could not read User Shell Folders for '{profile.UserName}'", ex);
            }
        }, log);

        return result;
    }

    public static List<InstalledAppEntry> GetCurrentPcInstalledApps(AppLog? log = null)
    {
        var appSet = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);
        CollectUninstallApps(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", appSet, log);
        CollectUninstallApps(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", appSet, log);
        CollectUninstallApps(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", appSet, log);
        return appSet.Values.OrderBy(a => a.Name).ToList();
    }

    /// <summary>Returns local + per-machine + user-connected printer names currently available on this PC.</summary>
    public static HashSet<string> GetInstalledPrinterNames(UserProfileInfo targetProfile, AppLog? log = null)
    {
        var printers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var localKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Print\Printers");
            if (localKey != null)
            {
                foreach (var name in localKey.GetSubKeyNames())
                {
                    if (!IsVirtualPerUserOneNotePrinter(name))
                        printers.Add(name);
                }
            }

            using var globalConn = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Print\Connections");
            if (globalConn != null)
            {
                foreach (var sub in globalConn.GetSubKeyNames())
                {
                    using var sk = globalConn.OpenSubKey(sub);
                    var pName = sk?.GetValue("Printer")?.ToString();
                    if (!string.IsNullOrWhiteSpace(pName))
                        printers.Add(pName);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Debug("Printers", $"Could not enumerate HKLM printers: {ex.Message}");
        }

        WithUserHive(targetProfile, writable: false, userKey =>
        {
            try
            {
                using var conn = userKey.OpenSubKey(@"Printers\Connections");
                if (conn != null)
                {
                    foreach (var sub in conn.GetSubKeyNames())
                        printers.Add(sub.Replace(',', '\\'));
                }
            }
            catch { }
        }, log);

        return printers;
    }

    public static ProfileSystemMeta CollectSystemMeta(UserProfileInfo profile, AppLog? log = null)
    {
        var meta = new ProfileSystemMeta
        {
            MachineName = Environment.MachineName
        };

        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            meta.Manufacturer = bios?.GetValue("SystemManufacturer")?.ToString() ?? "";
            meta.ProductModel = bios?.GetValue("SystemProductName")?.ToString() ?? "";

            using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string prod = cv?.GetValue("ProductName")?.ToString() ?? "Windows";
            string disp = cv?.GetValue("DisplayVersion")?.ToString() ?? "";
            string build = cv?.GetValue("CurrentBuildNumber")?.ToString() ?? "";
            if (int.TryParse(build, out int bNum) && bNum >= 22000 && prod.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                prod = prod.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
            meta.WindowsVersion = $"{prod} {disp} (Build {build})".Trim();
        }
        catch (Exception ex)
        {
            log?.Warn("SystemMeta", "Failed reading OS/BIOS metadata", ex);
        }

        try
        {
            using var printersKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Print\Printers");
            if (printersKey != null)
            {
                foreach (var name in printersKey.GetSubKeyNames())
                {
                    if (IsVirtualPerUserOneNotePrinter(name))
                        continue;

                    using var pk = printersKey.OpenSubKey(name);
                    if (pk == null) continue;
                    meta.Printers.Add(new PrinterEntry
                    {
                        Name = name,
                        PortOrPath = pk.GetValue("Port")?.ToString() ?? "",
                        Driver = pk.GetValue("Printer Driver")?.ToString() ?? "",
                        IsNetworkConnection = false
                    });
                }
            }
        }
        catch (Exception ex)
        {
            log?.Warn("SystemMeta", "Failed enumerating local printers", ex);
        }

        var appSet = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);
        CollectUninstallApps(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", appSet, log);
        CollectUninstallApps(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", appSet, log);

        WithUserHive(profile, writable: false, userKey =>
        {
            try
            {
                using var preload = userKey.OpenSubKey(@"Keyboard Layout\Preload");
                if (preload != null)
                {
                    foreach (var valName in preload.GetValueNames().OrderBy(n => int.TryParse(n, out int i) ? i : 999))
                    {
                        var v = preload.GetValue(valName)?.ToString();
                        if (!string.IsNullOrWhiteSpace(v))
                            meta.KeyboardPreload.Add(v);
                    }
                }

                using var subs = userKey.OpenSubKey(@"Keyboard Layout\Substitutes");
                if (subs != null)
                {
                    foreach (var valName in subs.GetValueNames())
                    {
                        var v = subs.GetValue(valName)?.ToString();
                        if (!string.IsNullOrWhiteSpace(v))
                            meta.KeyboardSubstitutes[valName] = v;
                    }
                }

                using var toggle = userKey.OpenSubKey(@"Keyboard Layout\Toggle");
                if (toggle != null)
                {
                    meta.KeyboardHotkey = toggle.GetValue("Hotkey")?.ToString();
                    meta.KeyboardLanguageHotkey = toggle.GetValue("Language Hotkey")?.ToString();
                }
            }
            catch (Exception ex)
            {
                log?.Warn("SystemMeta", "Failed reading keyboard layout settings", ex);
            }

            try
            {
                using var win = userKey.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Windows");
                var dev = win?.GetValue("Device")?.ToString();
                if (!string.IsNullOrWhiteSpace(dev))
                    meta.DefaultPrinter = dev.Split(',')[0];
            }
            catch (Exception ex)
            {
                log?.Warn("SystemMeta", "Failed reading default printer", ex);
            }

            try
            {
                using var conn = userKey.OpenSubKey(@"Printers\Connections");
                if (conn != null)
                {
                    foreach (var sub in conn.GetSubKeyNames())
                    {
                        string unc = sub.Replace(',', '\\');
                        if (!meta.Printers.Any(p => string.Equals(p.PortOrPath, unc, StringComparison.OrdinalIgnoreCase)))
                        {
                            meta.Printers.Add(new PrinterEntry
                            {
                                Name = unc,
                                PortOrPath = unc,
                                Driver = "Network Printer",
                                IsNetworkConnection = true
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Warn("SystemMeta", "Failed reading user network printers", ex);
            }

            try
            {
                using var net = userKey.OpenSubKey(@"Network");
                if (net != null)
                {
                    foreach (var letter in net.GetSubKeyNames())
                    {
                        using var dk = net.OpenSubKey(letter);
                        var remote = dk?.GetValue("RemotePath")?.ToString();
                        if (!string.IsNullOrWhiteSpace(remote))
                        {
                            meta.NetworkDrives.Add(new NetworkDriveEntry
                            {
                                DriveLetter = letter.TrimEnd(':').ToUpperInvariant() + ":",
                                RemotePath = remote
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Warn("SystemMeta", "Failed reading mapped network drives", ex);
            }

            CollectUninstallApps(userKey, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", appSet, log);

            try
            {
                using var fontsKey = userKey.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts", writable: false);
                if (fontsKey != null)
                {
                    foreach (var fontName in fontsKey.GetValueNames())
                    {
                        string? fontVal = fontsKey.GetValue(fontName)?.ToString();
                        if (string.IsNullOrWhiteSpace(fontVal)) continue;
                        string fileName = IOPath.GetFileName(fontVal);
                        if (!string.IsNullOrWhiteSpace(fileName))
                            meta.UserFonts[fontName] = fileName;
                    }
                }
            }
            catch (Exception ex) { log?.Debug("SystemMeta", $"Per-user fonts registry read skipped: {ex.Message}"); }
        }, log);

        meta.InstalledApps = appSet.Values.OrderBy(a => a.Name).ToList();
        return meta;
    }

    private static void CollectUninstallApps(RegistryKey root, string subPath, Dictionary<string, InstalledAppEntry> map, AppLog? log)
    {
        try
        {
            using var key = root.OpenSubKey(subPath);
            if (key == null) return;
            foreach (var subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sk = key.OpenSubKey(subName);
                    if (sk == null) continue;
                    var name = sk.GetValue("DisplayName")?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (sk.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (sk.GetValue("ParentKeyName") != null) continue;

                    if (!map.ContainsKey(name))
                    {
                        map[name] = new InstalledAppEntry
                        {
                            Name = name,
                            Version = sk.GetValue("DisplayVersion")?.ToString() ?? "",
                            Publisher = sk.GetValue("Publisher")?.ToString() ?? ""
                        };
                    }
                }
                catch (Exception ex)
                {
                    log?.Debug("SystemMeta", $"Skipped uninstall subkey {subName}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Debug("SystemMeta", $"Could not read {subPath}: {ex.Message}");
        }
    }

    public static bool RestoreKeyboardLayouts(
        UserProfileInfo targetProfile,
        ProfileSystemMeta meta,
        AppLog log,
        ConflictPolicy policy = ConflictPolicy.OverwriteOlder,
        string? replacedBackupRoot = null)
    {
        if (meta.KeyboardPreload.Count == 0 && meta.KeyboardSubstitutes.Count == 0 && string.IsNullOrEmpty(meta.KeyboardHotkey))
            return false;

        bool safeMode = policy == ConflictPolicy.SkipExisting;
        return WithUserHive(targetProfile, writable: true, userKey =>
        {
            if (meta.KeyboardPreload.Count > 0)
            {
                if (!safeMode) BackupRegistryKeyToReplaced(userKey, @"Keyboard Layout\Preload", replacedBackupRoot, log);
                using var preload = userKey.CreateSubKey(@"Keyboard Layout\Preload");

                if (safeMode)
                {
                    var existingValues = preload.GetValueNames()
                        .Select(n => preload.GetValue(n)?.ToString() ?? "")
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .ToList();
                    var existingSet = new HashSet<string>(existingValues, StringComparer.OrdinalIgnoreCase);
                    int nextIdx = preload.GetValueNames()
                        .Select(n => int.TryParse(n, out int k) ? k : 0)
                        .DefaultIfEmpty(0).Max() + 1;

                    int added = 0;
                    foreach (var code in meta.KeyboardPreload)
                    {
                        if (existingSet.Add(code))
                        {
                            preload.SetValue((nextIdx++).ToString(), code, RegistryValueKind.String);
                            added++;
                        }
                    }
                    log.Info("Restore", $"Safe Mode keyboard layouts: preserved existing entries, appended {added} missing layout(s).");
                }
                else
                {
                    foreach (var oldVal in preload.GetValueNames())
                        preload.DeleteValue(oldVal, false);
                    for (int i = 0; i < meta.KeyboardPreload.Count; i++)
                        preload.SetValue((i + 1).ToString(), meta.KeyboardPreload[i], RegistryValueKind.String);
                    log.Info("Restore", $"Restored keyboard layouts ({meta.KeyboardPreload.Count} preload entries).");
                }
            }

            if (meta.KeyboardSubstitutes.Count > 0)
            {
                if (!safeMode) BackupRegistryKeyToReplaced(userKey, @"Keyboard Layout\Substitutes", replacedBackupRoot, log);
                using var subs = userKey.CreateSubKey(@"Keyboard Layout\Substitutes");
                int written = 0;
                foreach (var kv in meta.KeyboardSubstitutes)
                {
                    if (safeMode && subs.GetValue(kv.Key) != null) continue;
                    subs.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                    written++;
                }
                log.Info("Restore", $"Restored keyboard layout Substitutes ({written}/{meta.KeyboardSubstitutes.Count} entries).");
            }

            if (!string.IsNullOrEmpty(meta.KeyboardHotkey) || !string.IsNullOrEmpty(meta.KeyboardLanguageHotkey))
            {
                if (!safeMode) BackupRegistryKeyToReplaced(userKey, @"Keyboard Layout\Toggle", replacedBackupRoot, log);
                using var toggle = userKey.CreateSubKey(@"Keyboard Layout\Toggle");
                if (!string.IsNullOrEmpty(meta.KeyboardHotkey) && (!safeMode || toggle.GetValue("Hotkey") == null))
                    toggle.SetValue("Hotkey", meta.KeyboardHotkey, RegistryValueKind.String);
                if (!string.IsNullOrEmpty(meta.KeyboardLanguageHotkey) && (!safeMode || toggle.GetValue("Language Hotkey") == null))
                    toggle.SetValue("Language Hotkey", meta.KeyboardLanguageHotkey, RegistryValueKind.String);
                log.Info("Restore", "Restored keyboard language switch hotkey.");
            }
        }, log);
    }

    public static (int RestoredCount, int RejectedCount) RestoreNetworkDrivesToHive(
        UserProfileInfo targetProfile,
        List<NetworkDriveEntry> drives,
        AppLog log,
        ConflictPolicy policy = ConflictPolicy.OverwriteOlder,
        string? replacedBackupRoot = null)
    {
        int restored = 0, rejected = 0;
        bool safeMode = policy == ConflictPolicy.SkipExisting;

        WithUserHive(targetProfile, writable: true, userKey =>
        {
            using var netRoot = userKey.CreateSubKey(@"Network");
            foreach (var d in drives)
            {
                if (!PathSecurity.IsValidDriveLetter(d.DriveLetter) || !PathSecurity.IsValidUncPath(d.RemotePath))
                {
                    rejected++;
                    log.Warn("Restore", $"Rejected invalid network drive entry: '{d.DriveLetter}' -> '{d.RemotePath}'");
                    continue;
                }

                string letter = d.DriveLetter.Trim()[0].ToString().ToUpperInvariant();
                using (var existing = netRoot.OpenSubKey(letter, writable: false))
                {
                    if (existing != null && safeMode)
                    {
                        log.Info("Restore", $"Skipped mapped drive {letter}: (Safe Mode — drive letter already mapped in target hive).");
                        continue;
                    }
                    if (existing != null && !safeMode)
                        BackupRegistryKeyToReplaced(userKey, $@"Network\{letter}", replacedBackupRoot, log);
                }

                using var drvKey = netRoot.CreateSubKey(letter);
                drvKey.SetValue("RemotePath", d.RemotePath.Trim(), RegistryValueKind.String);
                drvKey.SetValue("UserName", "", RegistryValueKind.String);
                drvKey.SetValue("ProviderName", "Microsoft Windows Network", RegistryValueKind.String);
                drvKey.SetValue("ProviderType", 0x00020000, RegistryValueKind.DWord);
                drvKey.SetValue("ConnectionType", 1, RegistryValueKind.DWord);
                drvKey.SetValue("DeferFlags", 4, RegistryValueKind.DWord);
                restored++;
                log.Info("Restore", $"Registered mapped drive {letter}: -> {d.RemotePath} in user hive (connects at sign-in).");
            }
        }, log);

        return (restored, rejected);
    }

    public static bool SetDefaultPrinterInHive(
        UserProfileInfo targetProfile,
        string printerName,
        AppLog log,
        ConflictPolicy policy = ConflictPolicy.OverwriteOlder,
        string? replacedBackupRoot = null)
    {
        if (!PathSecurity.IsValidPrinterName(printerName))
        {
            log.Warn("Restore", $"Rejected invalid default printer name: '{printerName}'");
            return false;
        }

        bool safeMode = policy == ConflictPolicy.SkipExisting;
        return WithUserHive(targetProfile, writable: true, userKey =>
        {
            using var win = userKey.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Windows");
            string? existingDev = win.GetValue("Device")?.ToString();
            if (safeMode && !string.IsNullOrWhiteSpace(existingDev))
            {
                string existingName = existingDev.Split(',')[0].Trim();
                if (!string.IsNullOrWhiteSpace(existingName) && !IsVirtualPerUserOneNotePrinter(existingName) &&
                    !existingName.Contains("Print to PDF", StringComparison.OrdinalIgnoreCase) &&
                    !existingName.Contains("XPS Document", StringComparison.OrdinalIgnoreCase))
                {
                    log.Info("Restore", $"Skipped changing default printer (Safe Mode — target already has '{existingName}').");
                    return;
                }
            }
            if (!safeMode)
                BackupRegistryKeyToReplaced(userKey, @"Software\Microsoft\Windows NT\CurrentVersion\Windows", replacedBackupRoot, log);

            win.SetValue("LegacyDefaultPrinterMode", 1, RegistryValueKind.DWord);
            win.SetValue("Device", $"{printerName},winspool,Ne00:", RegistryValueKind.String);
            log.Info("Restore", $"Set default printer in target hive (LegacyDefaultPrinterMode=1): {printerName}");
        }, log);
    }

    public static bool SetWallpaperInHive(
        UserProfileInfo targetProfile,
        string wallpaperPath,
        AppLog log,
        string? wallpaperStyle = null,
        string? tileWallpaper = null,
        string? backgroundColor = null,
        ConflictPolicy policy = ConflictPolicy.OverwriteOlder,
        string? replacedBackupRoot = null)
    {
        bool safeMode = policy == ConflictPolicy.SkipExisting;
        return WithUserHive(targetProfile, writable: true, userKey =>
        {
            using var desktop = userKey.CreateSubKey(@"Control Panel\Desktop");
            string? existingWp = desktop.GetValue("Wallpaper")?.ToString();
            if (safeMode && !string.IsNullOrWhiteSpace(existingWp) &&
                !existingWp.Contains(@"Windows\Web\Wallpaper", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(existingWp))
            {
                log.Info("Restore", $"Skipped overwriting existing custom desktop wallpaper in Safe Mode ({existingWp}).");
                return;
            }
            if (!safeMode)
                BackupRegistryKeyToReplaced(userKey, @"Control Panel\Desktop", replacedBackupRoot, log);

            desktop.SetValue("Wallpaper", wallpaperPath, RegistryValueKind.String);
            desktop.SetValue("WallpaperStyle", string.IsNullOrWhiteSpace(wallpaperStyle) ? "10" : wallpaperStyle, RegistryValueKind.String);
            desktop.SetValue("TileWallpaper", string.IsNullOrWhiteSpace(tileWallpaper) ? "0" : tileWallpaper, RegistryValueKind.String);
            if (!string.IsNullOrWhiteSpace(backgroundColor))
            {
                using var colors = userKey.CreateSubKey(@"Control Panel\Colors");
                colors.SetValue("Background", backgroundColor, RegistryValueKind.String);
            }
            log.Info("Restore", $"Configured desktop wallpaper in target hive: {wallpaperPath}");
        }, log);
    }

    public static int RestorePerUserFontsRegistry(
        UserProfileInfo targetProfile,
        Dictionary<string, string> savedUserFonts,
        string targetFontsDir,
        ConflictPolicy policy,
        AppLog log)
    {
        if (savedUserFonts.Count == 0 && !Directory.Exists(targetFontsDir)) return 0;
        bool safeMode = policy == ConflictPolicy.SkipExisting;
        int registered = 0;

        WithUserHive(targetProfile, writable: true, userKey =>
        {
            using var fontsKey = userKey.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts");
            var byFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in savedUserFonts)
            {
                if (!PathSecurity.IsSafeRelativeSegment(kv.Value)) continue;
                string fullFontPath = IOPath.Combine(targetFontsDir, kv.Value);
                if (!File.Exists(fullFontPath)) continue;
                byFile.Add(kv.Value);
                if (safeMode && fontsKey.GetValue(kv.Key) != null) continue;
                fontsKey.SetValue(kv.Key, fullFontPath, RegistryValueKind.String);
                registered++;
            }

            if (Directory.Exists(targetFontsDir))
            {
                foreach (var f in Directory.EnumerateFiles(targetFontsDir))
                {
                    string ext = IOPath.GetExtension(f);
                    if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string fn = IOPath.GetFileName(f);
                    if (byFile.Contains(fn)) continue;
                    string label = IOPath.GetFileNameWithoutExtension(fn) + (ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) ? " (OpenType)" : " (TrueType)");
                    if (safeMode && fontsKey.GetValue(label) != null) continue;
                    fontsKey.SetValue(label, f, RegistryValueKind.String);
                    registered++;
                }
            }
        }, log);

        if (registered > 0)
            log.Info("Restore", $"Registered {registered} per-user font(s) in HKCU\\...\\CurrentVersion\\Fonts.");
        return registered;
    }
}
