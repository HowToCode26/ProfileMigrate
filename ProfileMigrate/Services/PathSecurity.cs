using System.IO;
using System.Text.RegularExpressions;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static partial class PathSecurity
{
    [GeneratedRegex(@"^[A-Za-z]:$")]
    private static partial Regex DriveLetterRegex();

    [GeneratedRegex(@"^\\\\[^\\/:*?""<>|]+\\[^\\/:*?""<>|]+")]
    private static partial Regex UncShareRegex();

    [GeneratedRegex(@"%([A-Za-z0-9_]+)%")]
    private static partial Regex EnvVarRegex();

    public static string ToExtendedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;

        string full = IOPath.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + full.Substring(2);

        return @"\\?\" + full;
    }

    public static string StripExtendedPrefix(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path.Substring(8);
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path.Substring(4);
        return path;
    }

    public static string SanitizeFileName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var invalid = IOPath.GetInvalidFileNameChars();
        string cleaned = new string(input.Trim().Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        while (cleaned.Contains("__")) cleaned = cleaned.Replace("__", "_");
        return cleaned.Trim('_', '.');
    }

    public static bool IsSafeRelativeSegment(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (IOPath.IsPathRooted(name)) return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.Contains(':') || name.Contains('\\') || name.Contains('/')) return false;
        if (name.IndexOfAny(IOPath.GetInvalidFileNameChars()) >= 0) return false;
        return true;
    }

    public static bool IsSafeRelativeSubPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        if (IOPath.IsPathRooted(relativePath)) return false;
        if (relativePath.Contains(':')) return false;

        var segments = relativePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        foreach (var seg in segments)
        {
            if (seg == "." || seg == "..") return false;
            if (seg.IndexOfAny(IOPath.GetInvalidFileNameChars()) >= 0) return false;
        }
        return true;
    }

    public static string? SafeCombineUnderRoot(string rootPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !IsSafeRelativeSubPath(relativePath))
            return null;

        string fullRoot = EnsureTrailingSlash(IOPath.GetFullPath(rootPath));
        string combined = IOPath.GetFullPath(IOPath.Combine(fullRoot, relativePath.Replace('/', '\\')));

        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            return null;

        return combined;
    }

    public static bool IsPathSameOrUnder(string candidatePath, string parentPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(parentPath))
            return false;

        string fullCandidate = EnsureTrailingSlash(IOPath.GetFullPath(candidatePath));
        string fullParent = EnsureTrailingSlash(IOPath.GetFullPath(parentPath));
        return fullCandidate.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidDriveLetter(string? driveLetter)
        => !string.IsNullOrWhiteSpace(driveLetter) && DriveLetterRegex().IsMatch(driveLetter.Trim());

    public static bool IsValidUncPath(string? uncPath)
    {
        if (string.IsNullOrWhiteSpace(uncPath)) return false;
        string trimmed = uncPath.Trim();
        if (trimmed.Contains('"') || trimmed.Contains('\r') || trimmed.Contains('\n') || trimmed.Contains('&') || trimmed.Contains('|'))
            return false;
        return UncShareRegex().IsMatch(trimmed);
    }

    public static bool IsValidPrinterName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return !name.Contains('"') && !name.Contains('\r') && !name.Contains('\n') && !name.Contains('&') && !name.Contains('|');
    }

    public static string ExpandUserShellFolderPath(
        string rawValue,
        string targetProfilePath,
        string? targetUserName = null,
        IReadOnlyDictionary<string, string>? volatileEnv = null,
        Action<string>? onUnknownVar = null)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return string.Empty;
        string trimmed = rawValue.Trim();
        string cleanProfile = targetProfilePath.TrimEnd('\\');
        string userLeaf = !string.IsNullOrWhiteSpace(targetUserName)
            ? targetUserName.Split('\\').Last()
            : IOPath.GetFileName(cleanProfile);

        string homeDrive = IOPath.GetPathRoot(cleanProfile)?.TrimEnd('\\') ?? "C:";
        string homePath = cleanProfile.Length > homeDrive.Length ? cleanProfile.Substring(homeDrive.Length) : "";

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = cleanProfile,
            ["USERNAME"] = userLeaf,
            ["APPDATA"] = IOPath.Combine(cleanProfile, @"AppData\Roaming"),
            ["LOCALAPPDATA"] = IOPath.Combine(cleanProfile, @"AppData\Local"),
            ["HOMEDRIVE"] = homeDrive,
            ["HOMEPATH"] = homePath,
            ["SystemDrive"] = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:",
            ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
            ["WINDIR"] = Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows",
            ["ProgramData"] = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData",
            ["PUBLIC"] = Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public"
        };

        if (volatileEnv != null)
        {
            foreach (var kv in volatileEnv)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    map[kv.Key] = kv.Value;
            }
        }

        return EnvVarRegex().Replace(trimmed, m =>
        {
            string varName = m.Groups[1].Value;
            if (map.TryGetValue(varName, out var val))
                return val;
            onUnknownVar?.Invoke(varName);
            return m.Value;
        });
    }

    public static string EnsureTrailingSlash(string path)
        => path.EndsWith('\\') ? path : path + "\\";

    public static string NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "0.0.0";
        string core = version.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        var parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "0.0.0",
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => $"{parts[0]}.{parts[1]}.{parts[2]}"
        };
    }
}
