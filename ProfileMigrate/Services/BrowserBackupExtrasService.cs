using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using ProfileMigrate.Models;
using IOPath = System.IO.Path;

namespace ProfileMigrate.Services;

public static class BrowserBackupExtrasService
{
    public static string? ConvertChromiumBookmarksJsonToNetscapeHtml(string bookmarksJson, string title)
    {
        if (string.IsNullOrWhiteSpace(bookmarksJson)) return null;
        using var doc = JsonDocument.Parse(bookmarksJson);
        if (!doc.RootElement.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Object)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine($"<TITLE>{WebUtility.HtmlEncode(title)}</TITLE>");
        sb.AppendLine($"<H1>{WebUtility.HtmlEncode(title)}</H1>");
        sb.AppendLine("<DL><p>");

        int urlCount = 0;
        void WriteNode(JsonElement node, int depth)
        {
            string indent = new string(' ', depth * 2);
            string type = node.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
            string name = node.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";

            if (string.Equals(type, "url", StringComparison.OrdinalIgnoreCase))
            {
                string url = node.TryGetProperty("url", out var uEl) ? (uEl.GetString() ?? "") : "";
                if (!string.IsNullOrWhiteSpace(url))
                {
                    sb.AppendLine($"{indent}<DT><A HREF=\"{WebUtility.HtmlEncode(url)}\">{WebUtility.HtmlEncode(name)}</A>");
                    urlCount++;
                }
            }
            else if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase) &&
                     node.TryGetProperty("children", out var children) &&
                     children.ValueKind == JsonValueKind.Array)
            {
                sb.AppendLine($"{indent}<DT><H3>{WebUtility.HtmlEncode(name)}</H3>");
                sb.AppendLine($"{indent}<DL><p>");
                foreach (var child in children.EnumerateArray())
                    WriteNode(child, depth + 1);
                sb.AppendLine($"{indent}</DL><p>");
            }
        }

        foreach (var prop in roots.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object)
                WriteNode(prop.Value, 1);
        }

        sb.AppendLine("</DL><p>");
        return urlCount > 0 ? sb.ToString() : null;
    }

    public static int ExportChromiumBookmarksHtml(IEnumerable<BrowserDetection> browsers, string outputDir, AppLog log)
    {
        int exported = 0;
        foreach (var b in browsers.Where(x => x.IsSelected && x.IsChromium))
        {
            if (!Directory.Exists(b.FullPath)) continue;
            var profileDirs = new List<string>();
            string defDir = IOPath.Combine(b.FullPath, "Default");
            if (Directory.Exists(defDir)) profileDirs.Add(defDir);
            try { profileDirs.AddRange(Directory.GetDirectories(b.FullPath, "Profile *")); } catch { }

            foreach (var pDir in profileDirs)
            {
                string bmFile = IOPath.Combine(pDir, "Bookmarks");
                if (!File.Exists(bmFile)) continue;
                try
                {
                    string json = File.ReadAllText(bmFile, Encoding.UTF8);
                    string pName = IOPath.GetFileName(pDir);
                    string? html = ConvertChromiumBookmarksJsonToNetscapeHtml(json, $"{b.Name} ({pName}) Bookmarks");
                    if (html != null)
                    {
                        Directory.CreateDirectory(outputDir);
                        string safeName = PathSecurity.SanitizeFileName($"{b.Id}_{pName}_bookmarks.html");
                        File.WriteAllText(IOPath.Combine(outputDir, safeName), html, new UTF8Encoding(false));
                        exported++;
                    }
                }
                catch (Exception ex)
                {
                    log.Debug("BookmarksHtml", $"Failed exporting bookmarks HTML from '{bmFile}': {ex.Message}");
                }
            }
        }
        return exported;
    }

    public static List<BrowserExtensionInfo> CollectChromiumExtensions(IEnumerable<BrowserDetection> browsers, AppLog? log = null)
    {
        var results = new List<BrowserExtensionInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var b in browsers.Where(x => x.IsChromium))
        {
            if (!Directory.Exists(b.FullPath)) continue;
            var profileDirs = new List<string>();
            string defDir = IOPath.Combine(b.FullPath, "Default");
            if (Directory.Exists(defDir)) profileDirs.Add(defDir);
            try { profileDirs.AddRange(Directory.GetDirectories(b.FullPath, "Profile *")); } catch { }

            foreach (var pDir in profileDirs)
            {
                string extRoot = IOPath.Combine(pDir, "Extensions");
                if (!Directory.Exists(extRoot)) continue;
                string pName = IOPath.GetFileName(pDir);

                foreach (var extIdDir in Directory.GetDirectories(extRoot))
                {
                    string extId = IOPath.GetFileName(extIdDir);
                    if (extId.Length != 32) continue;

                    try
                    {
                        string? latestVerDir = Directory.GetDirectories(extIdDir)
                            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                            .FirstOrDefault();
                        if (latestVerDir == null) continue;

                        string manifestPath = IOPath.Combine(latestVerDir, "manifest.json");
                        if (!File.Exists(manifestPath)) continue;

                        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                        string rawName = doc.RootElement.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? extId) : extId;
                        string version = doc.RootElement.TryGetProperty("version", out var vEl) ? (vEl.GetString() ?? "") : "";
                        string resolvedName = ResolveLocalizedExtensionName(rawName, latestVerDir);

                        if (!seen.Add($"{b.Id}|{pName}|{extId}")) continue;

                        string storeUrl = b.Id.Equals("Edge", StringComparison.OrdinalIgnoreCase)
                            ? $"https://microsoftedge.microsoft.com/addons/detail/{extId}"
                            : $"https://chromewebstore.google.com/detail/{extId}";

                        results.Add(new BrowserExtensionInfo
                        {
                            BrowserName = b.Name,
                            ProfileName = pName,
                            ExtensionId = extId,
                            Name = resolvedName,
                            Version = version,
                            StoreUrl = storeUrl
                        });
                    }
                    catch (Exception ex)
                    {
                        log?.Debug("Extensions", $"Could not inspect extension '{extId}': {ex.Message}");
                    }
                }
            }
        }

        return results.OrderBy(e => e.BrowserName).ThenBy(e => e.Name).ToList();
    }

    private static string ResolveLocalizedExtensionName(string rawName, string versionDir)
    {
        if (!rawName.StartsWith("__MSG_", StringComparison.Ordinal) || !rawName.EndsWith("__", StringComparison.Ordinal))
            return rawName;

        string msgKey = rawName.Substring(6, rawName.Length - 8);
        foreach (var loc in new[] { "en", "en_US", "en_GB", "lv", "ru" })
        {
            string msgPath = IOPath.Combine(versionDir, "_locales", loc, "messages.json");
            if (!File.Exists(msgPath)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(msgPath, Encoding.UTF8));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, msgKey, StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.TryGetProperty("message", out var mEl))
                    {
                        string? val = mEl.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }
            }
            catch { }
        }
        return rawName;
    }
}
