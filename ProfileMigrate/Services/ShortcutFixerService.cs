using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class ShortcutFixerService
{
    private const uint SlgpRawPath = 0x0004;
    private const int StgmRead = 0x00000000;
    private const int MaxPathBuffer = 1024;

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    public static string? TryRewriteProfilePrefix(string? value, string oldProfilePath, string newProfilePath)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.IsNullOrWhiteSpace(oldProfilePath) ||
            string.IsNullOrWhiteSpace(newProfilePath))
            return null;

        string oldNorm = oldProfilePath.TrimEnd('\\');
        string newNorm = newProfilePath.TrimEnd('\\');
        if (string.Equals(oldNorm, newNorm, StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(value.TrimEnd('\\'), oldNorm, StringComparison.OrdinalIgnoreCase))
            return newNorm;

        string oldWithSlash = oldNorm + "\\";
        if (value.StartsWith(oldWithSlash, StringComparison.OrdinalIgnoreCase))
            return newNorm + value.Substring(oldNorm.Length);

        return null;
    }

    /// <summary>
    /// Rewrites a shortcut path from oldProfilePath to newProfilePath while:
    /// 1) Preserving unexpanded environment-variable paths (e.g. %LOCALAPPDATA%\...) untouched.
    /// 2) Preventing/fixing elevated-admin profile leakage when Windows Shell resolves
    ///    a KnownFolder/IDList against the elevated admin process profile instead of the target user.
    /// </summary>
    public static string? TryRewriteShortcutPath(
        string? value,
        string oldProfilePath,
        string newProfilePath,
        string? processProfilePath = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string trimmed = value.Trim();

        // Keep dynamic environment-variable paths untouched so Windows expands them per-user
        if (trimmed.StartsWith("%", StringComparison.Ordinal))
            return null;

        string? fromOld = TryRewriteProfilePrefix(trimmed, oldProfilePath, newProfilePath);
        if (fromOld != null)
            return fromOld;

        // Guard against cross-user UAC elevation leakage (e.g. Shell resolved FOLDERID_LocalAppData to admin profile)
        if (!string.IsNullOrWhiteSpace(processProfilePath))
        {
            string procNorm = processProfilePath.TrimEnd('\\');
            string newNorm = newProfilePath.TrimEnd('\\');
            if (!string.Equals(procNorm, newNorm, StringComparison.OrdinalIgnoreCase))
            {
                string? fromAdmin = TryRewriteProfilePrefix(trimmed, procNorm, newNorm);
                if (fromAdmin != null)
                    return fromAdmin;
            }
        }

        return null;
    }

    public static (int Scanned, int Updated, int Failed) RewriteShortcutsInFolders(
        IEnumerable<string> folders,
        string? oldProfilePath,
        string? newProfilePath,
        bool dryRun,
        AppLog log,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(oldProfilePath) ||
            string.IsNullOrWhiteSpace(newProfilePath) ||
            string.Equals(oldProfilePath.TrimEnd('\\'), newProfilePath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return (0, 0, 0);
        }

        string processProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        int scanned = 0, updated = 0, failed = 0;

        foreach (var folder in folders.Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f)))
        {
            IEnumerable<string> lnkFiles;
            try { lnkFiles = Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories); }
            catch { continue; }

            foreach (var lnk in lnkFiles)
            {
                ct.ThrowIfCancellationRequested();
                scanned++;

                IShellLinkW? shellLink = null;
                try
                {
                    shellLink = (IShellLinkW)new ShellLink();
                    var persistFile = (IPersistFile)shellLink;
                    persistFile.Load(lnk, StgmRead);

                    var targetSb = new StringBuilder(MaxPathBuffer);
                    shellLink.GetPath(targetSb, targetSb.Capacity, IntPtr.Zero, SlgpRawPath);
                    string curTarget = targetSb.ToString().TrimEnd('\0');

                    var workDirSb = new StringBuilder(MaxPathBuffer);
                    shellLink.GetWorkingDirectory(workDirSb, workDirSb.Capacity);
                    string curWorkDir = workDirSb.ToString().TrimEnd('\0');

                    var iconSb = new StringBuilder(MaxPathBuffer);
                    shellLink.GetIconLocation(iconSb, iconSb.Capacity, out int iconIndex);
                    string curIcon = iconSb.ToString().TrimEnd('\0');

                    string? newTarget = TryRewriteShortcutPath(curTarget, oldProfilePath, newProfilePath, processProfilePath);
                    string? newWorkDir = TryRewriteShortcutPath(curWorkDir, oldProfilePath, newProfilePath, processProfilePath);
                    string? newIcon = TryRewriteShortcutPath(curIcon, oldProfilePath, newProfilePath, processProfilePath);

                    if (newTarget != null || newWorkDir != null || newIcon != null)
                    {
                        if (!dryRun)
                        {
                            if (newTarget != null) shellLink.SetPath(newTarget);
                            if (newWorkDir != null) shellLink.SetWorkingDirectory(newWorkDir);
                            if (newIcon != null) shellLink.SetIconLocation(newIcon, iconIndex);
                            persistFile.Save(lnk, true);
                        }

                        updated++;
                        string displayPath = newTarget ?? (string.IsNullOrWhiteSpace(curTarget) ? (newWorkDir ?? newIcon ?? "") : curTarget);
                        log.FileOnly(LogLevel.Info, "Shortcuts",
                            $"{(dryRun ? "[DryRun] Would update" : "Updated")} .lnk: {IOPath.GetFileName(lnk)} -> {displayPath}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    log.Debug("Shortcuts", $"Could not inspect/update '{lnk}': {ex.Message}");
                }
                finally
                {
                    if (shellLink != null)
                    {
                        try { Marshal.FinalReleaseComObject(shellLink); } catch { }
                    }
                }
            }
        }

        return (scanned, updated, failed);
    }
}
