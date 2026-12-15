using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class PowerAndStorageGuard
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsAwayModeRequired = 0x00000040;
    private const uint FlashwAll = 3;
    private const uint FlashwTimerNoFg = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    public static void PreventSleep(AppLog? log = null)
    {
        try
        {
            SetThreadExecutionState(EsContinuous | EsSystemRequired | EsAwayModeRequired);
            log?.FileOnly(LogLevel.Debug, "Power", "Sleep prevention enabled (SetThreadExecutionState).");
        }
        catch { }
    }

    public static void AllowSleep(AppLog? log = null)
    {
        try
        {
            SetThreadExecutionState(EsContinuous);
            log?.FileOnly(LogLevel.Debug, "Power", "Sleep prevention released.");
        }
        catch { }
    }

    public static (bool IsOnBattery, int? BatteryPercent, bool IsLowBattery) GetBatteryStatus()
    {
        try
        {
            if (GetSystemPowerStatus(out var s))
            {
                bool hasBattery = (s.BatteryFlag & 128) == 0 && s.BatteryFlag != 255;
                bool onBattery = hasBattery && s.ACLineStatus == 0;
                int? pct = (hasBattery && s.BatteryLifePercent <= 100) ? s.BatteryLifePercent : null;
                bool isLow = onBattery && pct.HasValue && pct.Value < 25;
                return (onBattery, pct, isLow);
            }
        }
        catch { }
        return (false, null, false);
    }

    public static (bool HasEnoughSpace, long FreeBytes, long RequiredWithMarginBytes) CheckFreeSpace(string targetPath, long requiredBytes)
    {
        long withMargin = requiredBytes + Math.Max(256L * 1024 * 1024, (long)(requiredBytes * 0.12));
        try
        {
            if (targetPath.StartsWith(@"\\", StringComparison.Ordinal))
                return (true, -1, withMargin);

            string? root = IOPath.GetPathRoot(targetPath);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                    return (di.AvailableFreeSpace >= withMargin, di.AvailableFreeSpace, withMargin);
            }
        }
        catch { }
        return (true, -1, withMargin);
    }

    public static void NotifyJobFinished(Window? window, JobStatus status, bool playSound)
    {
        if (playSound)
        {
            try
            {
                if (status == JobStatus.Completed) SystemSounds.Asterisk.Play();
                else SystemSounds.Exclamation.Play();
            }
            catch { }
        }

        if (window != null)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    var fi = new FLASHWINFO
                    {
                        cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                        hwnd = hwnd,
                        dwFlags = FlashwAll | FlashwTimerNoFg,
                        uCount = 5,
                        dwTimeout = 0
                    };
                    FlashWindowEx(ref fi);
                }
            }
            catch { }
        }
    }

    public static void TriggerSignOut()
    {
        Process.Start(new ProcessStartInfo { FileName = "shutdown.exe", Arguments = "/l", CreateNoWindow = true, UseShellExecute = false });
    }

    public static void TriggerReboot()
    {
        Process.Start(new ProcessStartInfo { FileName = "shutdown.exe", Arguments = "/r /t 5 /c \"ProfileMigrate: Restarting to finalize profile settings\"", CreateNoWindow = true, UseShellExecute = false });
    }
}
