using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class DesktopLayoutService
{
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessQueryLimitedInfo = 0x1000;

    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;

    private const int GwlStyle = -16;
    private const int LvsAutoArrange = 0x0100;
    private const int LvsExSnapToGrid = 0x00080000;
    private const uint WmCommand = 0x0111;
    private const int CmdToggleAutoArrange = 0x7071;
    private const int CmdToggleAlignToGrid = 0x7074;
    private const int FwfAutoArrange = 0x00000001;
    private const int FwfSnapToGrid = 0x00080000;

    private const uint LvmGetItemCount = 0x1004;
    private const uint LvmGetItemPosition = 0x1010;
    private const uint LvmSetItemPosition32 = 0x1031;
    private const uint LvmGetItemSpacing = 0x1033;
    private const uint LvmGetExtendedListViewStyle = 0x1037;
    private const uint LvmGetItemTextW = 0x1073;
    private const uint LvifText = 0x0001;

    private const uint SpiGetWorkArea = 0x0030;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private const uint ShcneUpdateDir = 0x00001000;
    private const uint ShcneAssocChanged = 0x08000000;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfIdList = 0x0000;
    private const uint ShcnfFlush = 0x1000;

    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    private static readonly string[] PersonalizeAllowList =
    {
        "AppsUseLightTheme", "SystemUsesLightTheme", "EnableTransparency", "ColorPrevalence"
    };

    private static readonly string[] ExplorerAdvancedAllowList =
    {
        "HideFileExt", "Hidden", "ShowSuperHidden", "LaunchTo",
        "TaskbarAl", "TaskbarSi", "ShowTaskViewButton", "TaskbarDa", "TaskbarMn",
        "NavPaneShowAllFolders", "NavPaneExpandToCurrentFolder"
    };

    private static readonly string[] MouseAllowList =
    {
        "MouseSensitivity", "SwapMouseButtons", "MouseSpeed", "MouseThreshold1", "MouseThreshold2"
    };

    private static readonly string[] DwmAllowList =
    {
        "AccentColor", "ColorPrevalence"
    };

    private static readonly string[] AccessibilityAllowList =
    {
        "TextScaleFactor", "CursorSize", "CursorType", "CursorColor"
    };

    private static readonly string[] CursorsAllowList =
    {
        "CursorBaseSize", "Scheme Source"
    };

    private static readonly string[][] CanonicalSystemIconAliases =
    {
        new[] { "Recycle Bin", "Miskaste", "Корзина" },
        new[] { "This PC", "Šis dators", "Этот компьютер", "Computer", "Dators", "Компьютер" },
        new[] { "Control Panel", "Vadības panelis", "Панель управления" },
        new[] { "Network", "Tīkls", "Сеть" }
    };

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LVITEMW
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
        public int iIndent;
        public int iGroupId;
        public uint cColumns;
        public IntPtr puColumns;
        public IntPtr piColFmt;
        public int iGroup;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? lclassName, string? windowTitle);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesRead);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string? dwItem1, IntPtr dwItem2);

    // ================= CAPTURE =================

    public static (DesktopLayoutSnapshot Layout, UserUiPreferencesSnapshot Prefs) CaptureProfileWorkspace(
        UserProfileInfo profile,
        AppLog log)
    {
        var layout = new DesktopLayoutSnapshot();
        var prefs = new UserUiPreferencesSnapshot();

        // 1. Live Desktop SysListView32 positions (only when capturing the active interactive desktop user)
        if (profile.IsDesktopSessionProfile)
        {
            TryCaptureLiveDesktopIcons(profile, layout, log);
        }
        else
        {
            log.Info("DesktopLayout", $"Profile '{profile.UserName}' is offline/not active desktop user; saving registry Bags\\1\\Desktop fallback.");
        }

        // 2. Registry Desktop Bags + Taskband + Personalization + Explorer Advanced + Mouse
        RegistryProfileHelper.WithUserHive(profile, writable: false, userKey =>
        {
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Windows\Shell\Bags\1\Desktop", layout.DesktopBagsValues, allowNames: null, log);
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband", prefs.TaskbandValues, allowNames: null, log);
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", prefs.HideDesktopIconsValues, allowNames: null, log);
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", prefs.PersonalizeValues, PersonalizeAllowList, log);
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", prefs.ExplorerAdvancedValues, ExplorerAdvancedAllowList, log);
            ReadAllRegistryValues(userKey, @"Control Panel\Mouse", prefs.MouseValues, MouseAllowList, log);
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Windows\DWM", prefs.DwmValues, DwmAllowList, log);
            ReadAllRegistryValues(userKey, @"Software\Microsoft\Accessibility", prefs.AccessibilityValues, AccessibilityAllowList, log);
            ReadAllRegistryValues(userKey, @"Control Panel\Cursors", prefs.CursorValues, CursorsAllowList, log);

            try
            {
                using var bags = userKey.OpenSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop", writable: false);
                if (bags?.GetValue("IconSize") is int iconSz && iconSz > 0)
                    layout.IconSize = iconSz;
            }
            catch { }

            try
            {
                using var desk = userKey.OpenSubKey(@"Control Panel\Desktop");
                prefs.WallpaperStyle = desk?.GetValue("WallpaperStyle")?.ToString();
                prefs.TileWallpaper = desk?.GetValue("TileWallpaper")?.ToString();

                using var colors = userKey.OpenSubKey(@"Control Panel\Colors");
                prefs.BackgroundColor = colors?.GetValue("Background")?.ToString();
            }
            catch (Exception ex)
            {
                log.Debug("DesktopLayout", $"Could not read wallpaper style/color: {ex.Message}");
            }
        }, log);

        return (layout, prefs);
    }

    private static void TryCaptureLiveDesktopIcons(UserProfileInfo profile, DesktopLayoutSnapshot layout, AppLog log)
    {
        if (!Environment.Is64BitProcess)
        {
            log.Warn("DesktopLayout", "Live icon capture requires 64-bit process; skipping live read.");
            return;
        }

        var (defView, listView, pid) = FindDesktopListViewHandle();
        if (listView == IntPtr.Zero || pid == 0)
        {
            log.Warn("DesktopLayout", "Desktop SysListView32 window not found; using registry fallback only.");
            return;
        }

        if (!VerifyProcessMatchesProfileSid(pid, profile.Sid, log))
        {
            log.Warn("DesktopLayout", $"Desktop explorer.exe (PID {pid}) does not belong to '{profile.UserName}'; skipping live capture.");
            return;
        }

        var (scrW, scrH, workRect) = GetMonitorMetrics();
        layout.ScreenWidth = scrW;
        layout.ScreenHeight = scrH;
        layout.WorkAreaLeft = workRect.Left;
        layout.WorkAreaTop = workRect.Top;
        layout.WorkAreaWidth = Math.Max(0, workRect.Right - workRect.Left);
        layout.WorkAreaHeight = Math.Max(0, workRect.Bottom - workRect.Top);

        long style = GetWindowLongPtr(listView, GwlStyle).ToInt64();
        long exStyle = SendMessage(listView, LvmGetExtendedListViewStyle, IntPtr.Zero, IntPtr.Zero).ToInt64();
        layout.AutoArrange = (style & LvsAutoArrange) != 0;
        layout.AlignToGrid = (exStyle & LvsExSnapToGrid) != 0;

        IntPtr hProc = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInfo, false, pid);
        if (hProc == IntPtr.Zero)
        {
            log.Warn("DesktopLayout", $"OpenProcess failed for explorer.exe PID {pid} (error {Marshal.GetLastWin32Error()}).");
            return;
        }

        const int maxChars = 512;
        int lvSize = Marshal.SizeOf<LVITEMW>();
        int ptSize = Marshal.SizeOf<POINT>();
        int textBytes = maxChars * 2;
        int totalAlloc = 256 + textBytes + ptSize; // aligned layout: [0..lvSize) LVITEMW, [128..136) POINT, [256..) UTF-16 text

        IntPtr remoteMem = IntPtr.Zero;
        try
        {
            if (IsWow64Process(hProc, out bool isWow64) && isWow64)
            {
                log.Warn("DesktopLayout", "Target explorer.exe is 32-bit; skipping live capture.");
                return;
            }

            remoteMem = VirtualAllocEx(hProc, IntPtr.Zero, (UIntPtr)totalAlloc, MemCommit | MemReserve, PageReadWrite);
            if (remoteMem == IntPtr.Zero)
            {
                log.Warn("DesktopLayout", $"VirtualAllocEx failed (error {Marshal.GetLastWin32Error()}).");
                return;
            }

            IntPtr remoteLvPtr = remoteMem;
            IntPtr remotePtPtr = IntPtr.Add(remoteMem, 128);
            IntPtr remoteTextPtr = IntPtr.Add(remoteMem, 256);

            int count = (int)SendMessage(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero);
            var lvBytes = new byte[lvSize];
            var textBuf = new byte[textBytes];
            var ptBuf = new byte[ptSize];

            for (int i = 0; i < count; i++)
            {
                var lvItem = new LVITEMW
                {
                    mask = LvifText,
                    iItem = i,
                    iSubItem = 0,
                    pszText = remoteTextPtr,
                    cchTextMax = maxChars
                };

                StructToBytes(lvItem, lvBytes);
                if (!WriteProcessMemory(hProc, remoteLvPtr, lvBytes, (UIntPtr)lvSize, out _))
                    continue;

                int charsRead = (int)SendMessage(listView, LvmGetItemTextW, (IntPtr)i, remoteLvPtr);
                if (charsRead <= 0) continue;

                int bytesToRead = Math.Min(charsRead * 2, textBytes);
                if (!ReadProcessMemory(hProc, remoteTextPtr, textBuf, (UIntPtr)bytesToRead, out _))
                    continue;

                string label = Encoding.Unicode.GetString(textBuf, 0, bytesToRead).TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(label)) continue;

                if (SendMessage(listView, LvmGetItemPosition, (IntPtr)i, remotePtPtr) == IntPtr.Zero)
                    continue;

                if (!ReadProcessMemory(hProc, remotePtPtr, ptBuf, (UIntPtr)ptSize, out _))
                    continue;

                var pt = BytesToStruct<POINT>(ptBuf);
                layout.Icons.Add(new DesktopIconPosition { Name = label, X = pt.X, Y = pt.Y });
            }

            layout.CapturedLive = true;
            log.Info("DesktopLayout", $"Captured {layout.Icons.Count} live desktop icon position(s) ({layout.ScreenWidth}x{layout.ScreenHeight}, AutoArrange={layout.AutoArrange}, AlignToGrid={layout.AlignToGrid}).");
        }
        catch (Exception ex)
        {
            log.Warn("DesktopLayout", "Live desktop icon capture failed", ex);
        }
        finally
        {
            if (remoteMem != IntPtr.Zero)
                VirtualFreeEx(hProc, remoteMem, UIntPtr.Zero, MemRelease);
            CloseHandle(hProc);
        }
    }

    // ================= RESTORE =================

    public static async Task<(int PositionedIcons, int TotalSavedIcons, int RestoredRegistryValues, string Detail)> RestoreProfileWorkspaceAsync(
        UserProfileInfo targetProfile,
        string targetDesktopPath,
        DesktopLayoutSnapshot? layout,
        UserUiPreferencesSnapshot? prefs,
        bool dryRun,
        AppLog log,
        CancellationToken ct,
        ConflictPolicy policy = ConflictPolicy.OverwriteOlder,
        string? replacedBackupRoot = null)
    {
        int totalSavedIcons = layout?.Icons.Count ?? 0;
        int regTotal = CountPrefsValues(prefs) + (!targetProfile.IsDesktopSessionProfile ? (layout?.DesktopBagsValues.Count ?? 0) : 0);

        bool safeMode = policy == ConflictPolicy.SkipExisting;
        if (dryRun)
        {
            string modeHint = safeMode ? " (Safe Mode: existing values kept)" : "";
            string dryDetail = $"Would position up to {totalSavedIcons} desktop icon(s) and apply up to {regTotal} UI/Taskbar registry value(s){modeHint}";
            log.Info("DryRun", $"Desktop Layout & UI -> {dryDetail}.");
            return (totalSavedIcons, totalSavedIcons, regTotal, dryDetail);
        }

        int regWritten = 0;

        // 1. Write allowlisted UI preferences + Taskband + HideDesktopIcons (+ offline Bags\1\Desktop if user isn't logged in)
        RegistryProfileHelper.WithUserHive(targetProfile, writable: true, userKey =>
        {
            if (prefs != null)
            {
                regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", prefs.HideDesktopIconsValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", prefs.PersonalizeValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", prefs.ExplorerAdvancedValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Control Panel\Mouse", prefs.MouseValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Windows\DWM", prefs.DwmValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Accessibility", prefs.AccessibilityValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Control Panel\Cursors", prefs.CursorValues, safeMode, replacedBackupRoot, log);
                regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband", prefs.TaskbandValues, safeMode, replacedBackupRoot, log);
            }

            if (layout != null)
            {
                if (layout.DesktopBagsValues.Count > 0 && !targetProfile.IsDesktopSessionProfile)
                {
                    regWritten += WriteRegistryValues(userKey, @"Software\Microsoft\Windows\Shell\Bags\1\Desktop", layout.DesktopBagsValues, safeMode, replacedBackupRoot, log);
                    log.Info("Restore", $"Wrote {layout.DesktopBagsValues.Count} Bags\\1\\Desktop values to offline profile '{targetProfile.UserName}'.");
                }

                try
                {
                    using var bags = userKey.CreateSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop", writable: true);
                    if (layout.IconSize.HasValue && layout.IconSize.Value > 0)
                    {
                        bags.SetValue("IconSize", layout.IconSize.Value, RegistryValueKind.DWord);
                        regWritten++;
                    }
                    if (layout.Icons.Count > 0)
                    {
                        int curFlags = bags.GetValue("FFlags") is int f ? f : 0x40200220;
                        int nextFlags = curFlags & ~FwfAutoArrange;
                        if (layout.AlignToGrid) nextFlags |= FwfSnapToGrid;
                        else nextFlags &= ~FwfSnapToGrid;
                        bags.SetValue("FFlags", nextFlags, RegistryValueKind.DWord);
                        regWritten++;
                    }
                }
                catch (Exception ex)
                {
                    log.Debug("DesktopLayout", $"Could not sync Bags\\1\\Desktop IconSize/FFlags: {ex.Message}");
                }
            }
        }, log);

        // Notify shell of Desktop folder & personalization changes
        try
        {
            if (!string.IsNullOrWhiteSpace(targetDesktopPath) && Directory.Exists(targetDesktopPath))
                SHChangeNotify(ShcneUpdateDir, ShcnfPathW | ShcnfFlush, targetDesktopPath, IntPtr.Zero);
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, null, IntPtr.Zero);
            SendMessageTimeout(HwndBroadcast, WmSettingChange, IntPtr.Zero, "ImmersiveColorSet", SmtoAbortIfHung, 2000, out _);
            SendMessageTimeout(HwndBroadcast, WmSettingChange, IntPtr.Zero, "ShellState", SmtoAbortIfHung, 2000, out _);
        }
        catch (Exception ex)
        {
            log.Debug("DesktopLayout", $"Shell notification warning: {ex.Message}");
        }

        // 2. Live Desktop icon positioning when target user is signed in on the desktop
        int positioned = 0;
        if (layout != null && layout.Icons.Count > 0 && targetProfile.IsDesktopSessionProfile)
        {
            positioned = await ApplyLiveDesktopIconsAsync(targetProfile, layout, log, ct).ConfigureAwait(false);
        }
        else if (layout != null && !targetProfile.IsDesktopSessionProfile)
        {
            log.Info("Restore", "Target user is not currently signed in; desktop icon layout restored via registry Bags\\1\\Desktop.");
        }

        string detail = targetProfile.IsDesktopSessionProfile && totalSavedIcons > 0
            ? $"Positioned {positioned}/{totalSavedIcons} desktop icons; applied {regWritten} UI/Taskbar setting(s)"
            : $"Applied {regWritten} UI/Taskbar & offline desktop layout setting(s)";

        return (positioned, totalSavedIcons, regWritten, detail);
    }

    private static async Task<int> ApplyLiveDesktopIconsAsync(
        UserProfileInfo targetProfile,
        DesktopLayoutSnapshot layout,
        AppLog log,
        CancellationToken ct)
    {
        if (!Environment.Is64BitProcess)
            return 0;

        var (defView, listView, pid) = FindDesktopListViewHandle();
        if (listView == IntPtr.Zero || pid == 0)
        {
            log.Warn("DesktopLayout", "Could not locate Desktop SysListView32 to position icons live.");
            return 0;
        }

        if (!VerifyProcessMatchesProfileSid(pid, targetProfile.Sid, log))
        {
            log.Warn("DesktopLayout", $"Desktop explorer.exe (PID {pid}) does not belong to '{targetProfile.UserName}'; skipping live icon positioning.");
            return 0;
        }

        // Wait briefly for Explorer to finish indexing newly restored Desktop files
        int prevCount = -1;
        int stableTicks = 0;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int curCount = (int)SendMessage(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero);
            if (curCount > 0 && curCount == prevCount)
            {
                stableTicks++;
                if (stableTicks >= 2) break;
            }
            else
            {
                stableTicks = 0;
            }
            prevCount = curCount;
            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        long style = GetWindowLongPtr(listView, GwlStyle).ToInt64();
        if ((style & LvsAutoArrange) != 0 && defView != IntPtr.Zero)
        {
            log.Info("DesktopLayout", "Target PC has 'Auto arrange icons' enabled — disabling it before positioning icons...");
            SendMessage(defView, WmCommand, (IntPtr)CmdToggleAutoArrange, IntPtr.Zero);
            await Task.Delay(250, ct).ConfigureAwait(false);
            long afterStyle = GetWindowLongPtr(listView, GwlStyle).ToInt64();
            if ((afterStyle & LvsAutoArrange) == 0)
                log.Info("DesktopLayout", "Disabled live 'Auto arrange icons' successfully.");
            else
                log.Warn("DesktopLayout", "Could not toggle live 'Auto arrange icons' via shell command (registry FFlags updated for next sign-in).");
        }

        // Temporarily disable Snap-to-Grid during batch positioning so Explorer does not bounce
        // restored user icons away from cells occupied by pre-existing domain / Public Desktop shortcuts.
        long exStyle = SendMessage(listView, LvmGetExtendedListViewStyle, IntPtr.Zero, IntPtr.Zero).ToInt64();
        bool curSnap = (exStyle & LvsExSnapToGrid) != 0;
        if (curSnap && defView != IntPtr.Zero)
        {
            SendMessage(defView, WmCommand, (IntPtr)CmdToggleAlignToGrid, IntPtr.Zero);
            await Task.Delay(150, ct).ConfigureAwait(false);
            log.FileOnly(LogLevel.Debug, "DesktopLayout", "Temporarily disabled live 'Align icons to grid' for collision-free placement.");
        }

        long spacingRaw = SendMessage(listView, LvmGetItemSpacing, IntPtr.Zero, IntPtr.Zero).ToInt64();
        int cellW = (int)(spacingRaw & 0xFFFF);
        int cellH = (int)((spacingRaw >> 16) & 0xFFFF);
        if (cellW < 48 || cellW > 220) cellW = 75;
        if (cellH < 48 || cellH > 220) cellH = 100;

        var (dstScrW, dstScrH, dstWork) = GetMonitorMetrics();
        int dstWorkW = Math.Max(320, dstWork.Right - dstWork.Left);
        int dstWorkH = Math.Max(240, dstWork.Bottom - dstWork.Top);
        int srcWorkW = layout.WorkAreaWidth > 0 ? layout.WorkAreaWidth : (layout.ScreenWidth > 0 ? layout.ScreenWidth : dstWorkW);
        int srcWorkH = layout.WorkAreaHeight > 0 ? layout.WorkAreaHeight : (layout.ScreenHeight > 0 ? layout.ScreenHeight : dstWorkH);

        IntPtr hProc = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInfo, false, pid);
        if (hProc == IntPtr.Zero)
        {
            log.Warn("DesktopLayout", $"OpenProcess failed for explorer.exe PID {pid} (error {Marshal.GetLastWin32Error()}).");
            if (layout.AlignToGrid && defView != IntPtr.Zero)
                SendMessage(defView, WmCommand, (IntPtr)CmdToggleAlignToGrid, IntPtr.Zero);
            return 0;
        }

        const int maxChars = 512;
        int lvSize = Marshal.SizeOf<LVITEMW>();
        int ptSize = Marshal.SizeOf<POINT>();
        int textBytes = maxChars * 2;
        int totalAlloc = 256 + textBytes + ptSize;

        IntPtr remoteMem = IntPtr.Zero;
        try
        {
            if (IsWow64Process(hProc, out bool isWow64) && isWow64)
                return 0;

            remoteMem = VirtualAllocEx(hProc, IntPtr.Zero, (UIntPtr)totalAlloc, MemCommit | MemReserve, PageReadWrite);
            if (remoteMem == IntPtr.Zero)
                return 0;

            IntPtr remoteLvPtr = remoteMem;
            IntPtr remotePtPtr = IntPtr.Add(remoteMem, 128);
            IntPtr remoteTextPtr = IntPtr.Add(remoteMem, 256);

            int currentCount = (int)SendMessage(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero);
            var currentItems = new List<(int Index, string Label, int CurX, int CurY)>(currentCount);
            var lvBytes = new byte[lvSize];
            var textBuf = new byte[textBytes];
            var ptBuf = new byte[ptSize];

            for (int i = 0; i < currentCount; i++)
            {
                var lvItem = new LVITEMW
                {
                    mask = LvifText,
                    iItem = i,
                    iSubItem = 0,
                    pszText = remoteTextPtr,
                    cchTextMax = maxChars
                };

                StructToBytes(lvItem, lvBytes);
                if (!WriteProcessMemory(hProc, remoteLvPtr, lvBytes, (UIntPtr)lvSize, out _))
                    continue;

                int charsRead = (int)SendMessage(listView, LvmGetItemTextW, (IntPtr)i, remoteLvPtr);
                if (charsRead <= 0) continue;

                int bytesToRead = Math.Min(charsRead * 2, textBytes);
                if (!ReadProcessMemory(hProc, remoteTextPtr, textBuf, (UIntPtr)bytesToRead, out _))
                    continue;

                string label = Encoding.Unicode.GetString(textBuf, 0, bytesToRead).TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(label)) continue;

                int curX = 0, curY = 0;
                if (SendMessage(listView, LvmGetItemPosition, (IntPtr)i, remotePtPtr) != IntPtr.Zero &&
                    ReadProcessMemory(hProc, remotePtPtr, ptBuf, (UIntPtr)ptSize, out _))
                {
                    var curPt = BytesToStruct<POINT>(ptBuf);
                    curX = curPt.X;
                    curY = curPt.Y;
                }

                currentItems.Add((i, label, curX, curY));
            }

            // Two-phase collision-free placement:
            // Phase 1 evacuates colliding pre-existing domain/Public Desktop icons to free right-side grid slots.
            // Phase 2 places matched user icons onto their restored coordinates.
            var placements = ResolveDesktopIconPlacements(
                currentItems,
                layout.Icons,
                srcWorkW, srcWorkH,
                dstWork.Left, dstWork.Top, dstWorkW, dstWorkH,
                cellW, cellH,
                out var missingSavedNames);

            var ptBytes = new byte[ptSize];
            int moved = 0;
            int relocatedUnmatched = 0;

            foreach (var p in placements)
            {
                var pt = new POINT { X = p.X, Y = p.Y };
                StructToBytes(pt, ptBytes);
                if (!WriteProcessMemory(hProc, remotePtPtr, ptBytes, (UIntPtr)ptSize, out _))
                    continue;

                SendMessage(listView, LvmSetItemPosition32, (IntPtr)p.Index, remotePtPtr);
                if (p.IsRelocatedUnmatched)
                    relocatedUnmatched++;
                else
                    moved++;
            }

            if (relocatedUnmatched > 0)
            {
                log.FileOnly(LogLevel.Debug, "DesktopLayout",
                    $"Evacuated {relocatedUnmatched} pre-existing domain/new icon(s) from occupied user cells: " +
                    string.Join(", ", placements.Where(p => p.IsRelocatedUnmatched).Select(p => p.Label).Take(20)));
            }

            if (missingSavedNames.Count > 0)
            {
                log.FileOnly(LogLevel.Debug, "DesktopLayout",
                    $"Saved icon(s) not present on target desktop ({missingSavedNames.Count}): " +
                    string.Join(", ", missingSavedNames.Take(25)) + (missingSavedNames.Count > 25 ? " ..." : ""));
            }

            log.Info("DesktopLayout",
                FormattableString.Invariant($"Live desktop icons positioned: {moved}/{layout.Icons.Count} matched, {relocatedUnmatched} pre-existing icon(s) moved to free slots (grid {cellW}x{cellH}, work area {dstWorkW}x{dstWorkH}, screen {dstScrW}x{dstScrH})."));
            return moved;
        }
        catch (Exception ex)
        {
            log.Warn("DesktopLayout", "Failed applying live desktop icon positions", ex);
            return 0;
        }
        finally
        {
            if (remoteMem != IntPtr.Zero)
                VirtualFreeEx(hProc, remoteMem, UIntPtr.Zero, MemRelease);
            CloseHandle(hProc);

            // Restore desired Snap-to-Grid state AFTER all icons are cleanly placed
            if (defView != IntPtr.Zero)
            {
                long postExStyle = SendMessage(listView, LvmGetExtendedListViewStyle, IntPtr.Zero, IntPtr.Zero).ToInt64();
                bool nowSnap = (postExStyle & LvsExSnapToGrid) != 0;
                if (nowSnap != layout.AlignToGrid)
                {
                    SendMessage(defView, WmCommand, (IntPtr)CmdToggleAlignToGrid, IntPtr.Zero);
                    log.FileOnly(LogLevel.Info, "DesktopLayout", $"Synchronized live 'Align icons to grid' -> {layout.AlignToGrid}.");
                }
            }
        }
    }

    // ================= PURE UNIT-TESTABLE LOGIC =================

    public readonly record struct LiveIconPlacement(int Index, string Label, int X, int Y, bool IsRelocatedUnmatched);

    /// <summary>
    /// Computes a collision-free, two-phase desktop icon placement plan:
    /// - Phase 1: Any pre-existing icon not in the backup (e.g. domain / Public Desktop shortcuts) whose current
    ///   slot overlaps a restored user icon is moved to a free right-side grid cell.
    /// - Phase 2: All matched user icons are placed at their mapped coordinates.
    /// </summary>
    public static List<LiveIconPlacement> ResolveDesktopIconPlacements(
        IReadOnlyList<(int Index, string Label, int CurX, int CurY)> currentIcons,
        IReadOnlyList<DesktopIconPosition> savedIcons,
        int srcWorkW, int srcWorkH,
        int dstWorkLeft, int dstWorkTop, int dstWorkW, int dstWorkH,
        int cellW, int cellH,
        out List<string> missingSavedNames)
    {
        cellW = Math.Clamp(cellW, 48, 220);
        cellH = Math.Clamp(cellH, 48, 220);

        var usedSaved = new HashSet<int>();
        var matched = new List<LiveIconPlacement>();
        var unmatched = new List<(int Index, string Label, int CurX, int CurY)>();

        foreach (var item in currentIcons)
        {
            int matchIdx = MatchIconLabel(item.Label, savedIcons, usedSaved);
            if (matchIdx >= 0)
            {
                usedSaved.Add(matchIdx);
                var s = savedIcons[matchIdx];
                var (mx, my) = MapIconPosition(
                    s.X, s.Y,
                    srcWorkW, srcWorkH,
                    dstWorkW, dstWorkH,
                    dstWorkLeft, dstWorkTop);
                matched.Add(new LiveIconPlacement(item.Index, item.Label, mx, my, IsRelocatedUnmatched: false));
            }
            else
            {
                unmatched.Add(item);
            }
        }

        missingSavedNames = new List<string>();
        for (int i = 0; i < savedIcons.Count; i++)
        {
            if (!usedSaved.Contains(i))
                missingSavedNames.Add(savedIcons[i].Name);
        }

        int cols = Math.Max(1, dstWorkW / cellW);
        int rows = Math.Max(1, dstWorkH / cellH);
        int maxX = dstWorkLeft + Math.Max(0, dstWorkW - 48);
        int maxY = dstWorkTop + Math.Max(0, dstWorkH - 48);
        int tolX = Math.Max(24, (int)(cellW * 0.72));
        int tolY = Math.Max(24, (int)(cellH * 0.72));

        var occupied = new List<(int X, int Y)>(matched.Count + unmatched.Count);
        foreach (var m in matched)
            occupied.Add((m.X, m.Y));

        bool Collides(int x, int y)
        {
            foreach (var (ox, oy) in occupied)
            {
                if (Math.Abs(ox - x) < tolX && Math.Abs(oy - y) < tolY)
                    return true;
            }
            return false;
        }

        var relocated = new List<LiveIconPlacement>();
        foreach (var u in unmatched)
        {
            bool insideWorkArea = u.CurX >= dstWorkLeft && u.CurX <= maxX &&
                                  u.CurY >= dstWorkTop && u.CurY <= maxY;

            if (insideWorkArea && !Collides(u.CurX, u.CurY))
            {
                occupied.Add((u.CurX, u.CurY));
                continue;
            }

            int targetX = dstWorkLeft + Math.Max(0, (cols - 1) * cellW);
            int targetY = dstWorkTop + 2;
            bool placed = false;

            // Search free grid cells from right-most columns inward so left-side user groups remain intact
            for (int col = cols - 1; col >= 0 && !placed; col--)
            {
                for (int row = 0; row < rows && !placed; row++)
                {
                    int cx = Math.Clamp(dstWorkLeft + col * cellW + 4, dstWorkLeft, maxX);
                    int cy = Math.Clamp(dstWorkTop + row * cellH + 2, dstWorkTop, maxY);
                    if (!Collides(cx, cy))
                    {
                        targetX = cx;
                        targetY = cy;
                        placed = true;
                    }
                }
            }

            occupied.Add((targetX, targetY));
            relocated.Add(new LiveIconPlacement(u.Index, u.Label, targetX, targetY, IsRelocatedUnmatched: true));
        }

        var plan = new List<LiveIconPlacement>(relocated.Count + matched.Count);
        plan.AddRange(relocated);
        plan.AddRange(matched);
        return plan;
    }

    /// <summary>
    /// Maps saved icon coordinates from source desktop work area to target desktop work area:
    /// - Identical resolution: exact 1:1 (X, Y)
    /// - Target larger: preserves compact pixel spacing for top/left icons while anchoring right/bottom-edge icons
    /// - Target smaller: scales shrunk axis proportionally and clamps strictly inside visible work area
    /// </summary>
    public static (int X, int Y) MapIconPosition(
        int srcX, int srcY,
        int srcWorkW, int srcWorkH,
        int dstWorkW, int dstWorkH,
        int dstWorkLeft = 0, int dstWorkTop = 0)
    {
        if (srcWorkW <= 0 || srcWorkH <= 0 || dstWorkW <= 0 || dstWorkH <= 0)
            return (srcX, srcY);

        // Preserve exact coordinates if work area dimensions match
        if (srcWorkW == dstWorkW && srcWorkH == dstWorkH && dstWorkLeft == 0 && dstWorkTop == 0)
            return (srcX, srcY);

        int maxX = dstWorkLeft + Math.Max(0, dstWorkW - 64);
        int maxY = dstWorkTop + Math.Max(0, dstWorkH - 64);

        int newX;
        if (dstWorkW >= srcWorkW)
        {
            // Keep right-edge icons anchored to the right edge; keep left/middle columns compact without awkward gaps
            newX = srcX > (int)(srcWorkW * 0.72)
                ? dstWorkLeft + (dstWorkW - (srcWorkW - srcX))
                : dstWorkLeft + srcX;
        }
        else
        {
            newX = dstWorkLeft + (int)Math.Round(srcX * ((double)dstWorkW / srcWorkW));
        }

        int newY;
        if (dstWorkH >= srcWorkH)
        {
            newY = srcY > (int)(srcWorkH * 0.75)
                ? dstWorkTop + (dstWorkH - (srcWorkH - srcY))
                : dstWorkTop + srcY;
        }
        else
        {
            newY = dstWorkTop + (int)Math.Round(srcY * ((double)dstWorkH / srcWorkH));
        }

        return (Math.Clamp(newX, dstWorkLeft, maxX), Math.Clamp(newY, dstWorkTop, maxY));
    }

    /// <summary>
    /// Matches a live desktop icon label against saved icons with 3 fallbacks:
    /// 1) Exact case-insensitive match
    /// 2) Localized Windows system icon match (EN / LV / RU, e.g. Recycle Bin / Miskaste / Корзина)
    /// 3) Unambiguous filename stem match (handles HideFileExt toggled differently between PCs)
    /// </summary>
    public static int MatchIconLabel(string currentLabel, IReadOnlyList<DesktopIconPosition> savedIcons, ISet<int> alreadyUsed)
    {
        if (string.IsNullOrWhiteSpace(currentLabel) || savedIcons.Count == 0)
            return -1;

        // 1. Exact case-insensitive match
        for (int i = 0; i < savedIcons.Count; i++)
        {
            if (alreadyUsed.Contains(i)) continue;
            if (string.Equals(savedIcons[i].Name, currentLabel, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        // 2. Canonical localized system icon match (e.g. Recycle Bin <-> Miskaste <-> Корзина)
        int curGroup = FindSystemIconAliasGroup(currentLabel);
        if (curGroup >= 0)
        {
            for (int i = 0; i < savedIcons.Count; i++)
            {
                if (alreadyUsed.Contains(i)) continue;
                if (FindSystemIconAliasGroup(savedIcons[i].Name) == curGroup)
                    return i;
            }
        }

        // 3. Unambiguous stem match (when file extensions are shown on one PC and hidden on the other)
        string curStem = StripKnownExtension(currentLabel);
        int candidate = -1;
        int matchCount = 0;
        for (int i = 0; i < savedIcons.Count; i++)
        {
            if (alreadyUsed.Contains(i)) continue;
            string savedStem = StripKnownExtension(savedIcons[i].Name);
            if (string.Equals(savedStem, curStem, StringComparison.OrdinalIgnoreCase))
            {
                candidate = i;
                matchCount++;
            }
        }

        return matchCount == 1 ? candidate : -1;
    }

    private static int FindSystemIconAliasGroup(string label)
    {
        for (int g = 0; g < CanonicalSystemIconAliases.Length; g++)
        {
            foreach (var alias in CanonicalSystemIconAliases[g])
            {
                if (string.Equals(label, alias, StringComparison.OrdinalIgnoreCase))
                    return g;
            }
        }
        return -1;
    }

    private static string StripKnownExtension(string name)
    {
        string ext = IOPath.GetExtension(name);
        if (string.IsNullOrEmpty(ext) || ext.Length > 6)
            return name;
        // Only strip typical short alphanumeric file extensions (.docx, .pdf, .lnk, .xlsx, .mp4, .jpg, etc.)
        for (int i = 1; i < ext.Length; i++)
        {
            if (!char.IsLetterOrDigit(ext[i]))
                return name;
        }
        return name[..^ext.Length];
    }

    // ================= HELPERS =================

    private static (IntPtr DefView, IntPtr ListView, uint ProcessId) FindDesktopListViewHandle()
    {
        IntPtr progman = FindWindow("Progman", null);
        IntPtr defView = progman != IntPtr.Zero ? FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) : IntPtr.Zero;

        if (defView == IntPtr.Zero)
        {
            EnumWindows((topHwnd, _) =>
            {
                IntPtr candidate = FindWindowEx(topHwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (candidate != IntPtr.Zero)
                {
                    defView = candidate;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }

        if (defView == IntPtr.Zero)
            return (IntPtr.Zero, IntPtr.Zero, 0);

        IntPtr listView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
        if (listView == IntPtr.Zero)
            listView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
        if (listView == IntPtr.Zero)
            return (IntPtr.Zero, IntPtr.Zero, 0);

        GetWindowThreadProcessId(listView, out uint pid);
        return (defView, listView, pid);
    }

    private static bool VerifyProcessMatchesProfileSid(uint pid, string? expectedSid, AppLog log)
    {
        if (string.IsNullOrWhiteSpace(expectedSid)) return true;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string? ownerSid = ProcessHelper.TryGetProcessOwnerSid(proc);
            if (string.IsNullOrWhiteSpace(ownerSid)) return true;
            return string.Equals(ownerSid, expectedSid, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            log.Debug("DesktopLayout", $"Could not verify owner SID for explorer PID {pid}: {ex.Message}");
            return false;
        }
    }

    private static (int ScreenW, int ScreenH, RECT WorkArea) GetMonitorMetrics()
    {
        int sw = GetSystemMetrics(SmCxScreen);
        int sh = GetSystemMetrics(SmCyScreen);
        var wa = new RECT();
        if (!SystemParametersInfo(SpiGetWorkArea, 0, ref wa, 0))
        {
            wa.Left = 0;
            wa.Top = 0;
            wa.Right = sw;
            wa.Bottom = sh;
        }
        return (sw, sh, wa);
    }

    private static void ReadAllRegistryValues(
        RegistryKey userKey,
        string subPath,
        List<RegistryValueBlob> targetList,
        string[]? allowNames,
        AppLog log)
    {
        try
        {
            using var sub = userKey.OpenSubKey(subPath, writable: false);
            if (sub == null) return;

            var allowSet = allowNames != null ? new HashSet<string>(allowNames, StringComparer.OrdinalIgnoreCase) : null;
            foreach (var valName in sub.GetValueNames())
            {
                if (allowSet != null && !allowSet.Contains(valName))
                    continue;

                var kind = sub.GetValueKind(valName);
                var val = sub.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (val == null) continue;

                var blob = new RegistryValueBlob { Name = valName, Kind = kind.ToString() };
                switch (kind)
                {
                    case RegistryValueKind.String:
                    case RegistryValueKind.ExpandString:
                        blob.StringValue = val.ToString();
                        break;
                    case RegistryValueKind.DWord:
                        blob.DwordValue = Convert.ToInt32(val);
                        break;
                    case RegistryValueKind.QWord:
                        blob.QwordValue = Convert.ToInt64(val);
                        break;
                    case RegistryValueKind.Binary:
                        if (val is byte[] bytes)
                            blob.Base64Binary = Convert.ToBase64String(bytes);
                        break;
                    default:
                        continue;
                }

                targetList.Add(blob);
            }
        }
        catch (Exception ex)
        {
            log.Debug("DesktopLayout", $"Could not read registry '{subPath}': {ex.Message}");
        }
    }

    public static int WriteRegistryValues(
        RegistryKey userKey,
        string subPath,
        List<RegistryValueBlob> values,
        bool safeMode,
        string? replacedBackupRoot,
        AppLog log)
    {
        if (values.Count == 0) return 0;
        int written = 0;
        int skippedSafeMode = 0;
        try
        {
            if (!safeMode)
                RegistryProfileHelper.BackupRegistryKeyToReplaced(userKey, subPath, replacedBackupRoot, log);

            using var sub = userKey.CreateSubKey(subPath, writable: true);
            foreach (var v in values)
            {
                if (string.IsNullOrEmpty(v.Name)) continue;
                if (safeMode && sub.GetValue(v.Name) != null)
                {
                    skippedSafeMode++;
                    continue;
                }
                try
                {
                    switch (v.Kind)
                    {
                        case "String":
                            if (v.StringValue != null) { sub.SetValue(v.Name, v.StringValue, RegistryValueKind.String); written++; }
                            break;
                        case "ExpandString":
                            if (v.StringValue != null) { sub.SetValue(v.Name, v.StringValue, RegistryValueKind.ExpandString); written++; }
                            break;
                        case "DWord":
                            if (v.DwordValue.HasValue) { sub.SetValue(v.Name, v.DwordValue.Value, RegistryValueKind.DWord); written++; }
                            break;
                        case "QWord":
                            if (v.QwordValue.HasValue) { sub.SetValue(v.Name, v.QwordValue.Value, RegistryValueKind.QWord); written++; }
                            break;
                        case "Binary":
                            if (!string.IsNullOrEmpty(v.Base64Binary))
                            {
                                sub.SetValue(v.Name, Convert.FromBase64String(v.Base64Binary), RegistryValueKind.Binary);
                                written++;
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    log.Debug("DesktopLayout", $"Skipped registry value '{subPath}\\{v.Name}': {ex.Message}");
                }
            }
            if (skippedSafeMode > 0)
                log.Debug("DesktopLayout", $"Safe Mode kept {skippedSafeMode} existing registry value(s) in '{subPath}'.");
        }
        catch (Exception ex)
        {
            log.Warn("DesktopLayout", $"Could not write registry key '{subPath}'", ex);
        }
        return written;
    }

    private static int CountPrefsValues(UserUiPreferencesSnapshot? p)
    {
        if (p == null) return 0;
        return p.PersonalizeValues.Count + p.ExplorerAdvancedValues.Count +
               p.HideDesktopIconsValues.Count + p.MouseValues.Count +
               p.DwmValues.Count + p.TaskbandValues.Count +
               p.AccessibilityValues.Count + p.CursorValues.Count;
    }

    private static void StructToBytes<T>(T structure, byte[] dest) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(structure, ptr, false);
            Marshal.Copy(ptr, dest, 0, size);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static T BytesToStruct<T>(byte[] src) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(src, 0, ptr, size);
            return Marshal.PtrToStructure<T>(ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
