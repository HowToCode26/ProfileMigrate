using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ProfileMigrate.Services;

public static class ChromiumStateHelper
{
    /// <summary>
    /// Extracts ONLY the safe "profile" metadata (info_cache, profiles_order, etc.) from Chromium's Local State,
    /// deliberately stripping machine-bound DPAPI/App-Bound keys (os_crypt) and telemetry/variations.
    /// </summary>
    public static string? ExtractSanitizedProfileStateJson(string rawLocalStateJson)
    {
        if (string.IsNullOrWhiteSpace(rawLocalStateJson)) return null;

        var root = JsonNode.Parse(rawLocalStateJson) as JsonObject;
        if (root == null) return null;

        if (!root.TryGetPropertyValue("profile", out var profileNode) || profileNode == null)
            return null;

        var clean = new JsonObject
        {
            ["profile"] = profileNode.DeepClone()
        };

        return clean.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>
    /// Merges backed-up Chromium profile entries (e.g., Default, Profile 1, Profile 2) into the target PC's
    /// Local State without modifying or overwriting the target PC's os_crypt encryption keys.
    /// </summary>
    public static (string MergedJson, int AddedProfiles) MergeProfileStateIntoTarget(
        string? existingTargetLocalStateJson,
        string sanitizedBackupStateJson,
        bool overwriteExistingInfoCache)
    {
        var backupRoot = JsonNode.Parse(sanitizedBackupStateJson) as JsonObject
            ?? throw new InvalidDataException("Invalid sanitized backup Local State JSON.");

        var backupProfile = backupRoot["profile"] as JsonObject;
        var backupCache = backupProfile?["info_cache"] as JsonObject;

        // If target has no Local State yet, write the sanitized backup state cleanly (Chrome will generate a fresh os_crypt key)
        if (string.IsNullOrWhiteSpace(existingTargetLocalStateJson))
        {
            int count = backupCache?.Count ?? 0;
            return (backupRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), count);
        }

        var targetRoot = JsonNode.Parse(existingTargetLocalStateJson) as JsonObject ?? new JsonObject();
        if (targetRoot["profile"] is not JsonObject targetProfile)
        {
            targetProfile = new JsonObject();
            targetRoot["profile"] = targetProfile;
        }

        if (targetProfile["info_cache"] is not JsonObject targetCache)
        {
            targetCache = new JsonObject();
            targetProfile["info_cache"] = targetCache;
        }

        int added = 0;
        if (backupCache != null)
        {
            foreach (var kv in backupCache)
            {
                if (kv.Value == null) continue;
                bool exists = targetCache.ContainsKey(kv.Key);
                if (!exists || overwriteExistingInfoCache)
                {
                    targetCache[kv.Key] = kv.Value.DeepClone();
                    if (!exists) added++;
                }
            }
        }

        if (overwriteExistingInfoCache && backupProfile != null)
        {
            if (backupProfile["last_used"] is JsonNode lastUsed)
                targetProfile["last_used"] = lastUsed.DeepClone();
            if (backupProfile["last_active_profiles"] is JsonNode lastActive)
                targetProfile["last_active_profiles"] = lastActive.DeepClone();
        }

        return (targetRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), added);
    }

    public static bool TryExportSanitizedLocalState(string sourceLocalStatePath, string destPath, AppLog log)
    {
        if (!File.Exists(sourceLocalStatePath)) return false;
        try
        {
            string raw = File.ReadAllText(sourceLocalStatePath, Encoding.UTF8);
            string? sanitized = ExtractSanitizedProfileStateJson(raw);
            if (sanitized == null) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.WriteAllText(destPath, sanitized, new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            log.Warn("Browser", $"Could not sanitize Chromium Local State '{sourceLocalStatePath}'", ex);
            return false;
        }
    }

    public static int TryMergeLocalStateToTarget(
        string sanitizedBackupFilePath,
        string targetLocalStatePath,
        string? replacedBackupRoot,
        string browserId,
        bool overwriteExisting,
        bool dryRun,
        AppLog log)
    {
        if (!File.Exists(sanitizedBackupFilePath)) return 0;
        try
        {
            string backupJson = File.ReadAllText(sanitizedBackupFilePath, Encoding.UTF8);
            string? existingJson = File.Exists(targetLocalStatePath)
                ? File.ReadAllText(targetLocalStatePath, Encoding.UTF8)
                : null;

            var (mergedJson, addedCount) = MergeProfileStateIntoTarget(existingJson, backupJson, overwriteExisting);

            if (dryRun)
            {
                log.Info("DryRun", $"  {browserId} Local State: would register {addedCount} profile entry/entries (preserving target os_crypt).");
                return addedCount;
            }

            if (existingJson != null && !string.IsNullOrEmpty(replacedBackupRoot))
            {
                try
                {
                    string bakPath = Path.Combine(replacedBackupRoot, "Browsers", browserId, "Local State");
                    Directory.CreateDirectory(Path.GetDirectoryName(bakPath)!);
                    File.Copy(targetLocalStatePath, bakPath, overwrite: true);
                }
                catch { }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetLocalStatePath)!);
            string tmp = targetLocalStatePath + ".pmtmp";
            File.WriteAllText(tmp, mergedJson, new UTF8Encoding(false));
            File.Move(tmp, targetLocalStatePath, overwrite: true);

            log.Info("Restore", $"  {browserId} Local State updated (added {addedCount} profile entry/entries; target os_crypt preserved).");
            return addedCount;
        }
        catch (Exception ex)
        {
            log.Warn("Restore", $"Could not merge Chromium Local State for {browserId}", ex);
            return 0;
        }
    }
}
