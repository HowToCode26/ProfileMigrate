using System.Globalization;
using System.Net;
using System.Text;
using ProfileMigrate.Models;

namespace ProfileMigrate.Services;

public static class ReportGeneratorService
{
    private static readonly Dictionary<string, string> LayoutNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["00000409"] = "English (US)",
        ["00000809"] = "English (UK)",
        ["00000426"] = "Latvian (Standard)",
        ["00010426"] = "Latvian (QWERTY)",
        ["00020426"] = "Latvian (Standard / Alt)",
        ["00000419"] = "Russian",
        ["00000407"] = "German",
        ["00000422"] = "Ukrainian",
        ["00000427"] = "Lithuanian",
        ["00000425"] = "Estonian"
    };

    private const string SharedCss = @"
        body { font-family: 'Segoe UI', sans-serif; background: #12151b; color: #e5e7eb; margin: 0; padding: 28px; line-height: 1.5; }
        .wrap { max-width: 1060px; margin: 0 auto; }
        h1 { margin: 0 0 6px; font-size: 24px; color: #fff; }
        h2 { margin: 26px 0 10px; font-size: 16px; color: #60a5fa; border-bottom: 1px solid #2a3140; padding-bottom: 6px; }
        .sub { color: #9ca3af; font-size: 13px; margin-bottom: 18px; }
        .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; }
        .card { background: #1b2029; border: 1px solid #2b3342; border-radius: 8px; padding: 12px 14px; }
        .lbl { font-size: 11px; text-transform: uppercase; color: #9ca3af; }
        .val { font-size: 14px; font-weight: 600; color: #f9fafb; margin-top: 2px; }
        table { width: 100%; border-collapse: collapse; background: #1b2029; border-radius: 8px; overflow: hidden; font-size: 13px; }
        th, td { text-align: left; padding: 8px 12px; border-bottom: 1px solid #282f3d; vertical-align: top; }
        th { background: #232a36; color: #93c5fd; font-weight: 600; }
        .tag { display: inline-block; background: #253652; color: #93c5fd; padding: 2px 8px; border-radius: 4px; font-size: 12px; margin: 2px 4px 2px 0; }
        .ok { color: #34d399; font-weight: 600; }
        .warn { color: #fbbf24; font-weight: 600; }
        .err { color: #f87171; font-weight: 600; }
        .muted { color: #9ca3af; }
        .note { background: #2b2416; border-left: 4px solid #f59e0b; padding: 10px 14px; border-radius: 4px; margin: 14px 0; }";

    private static string N(int v) => v.ToString("N0", CultureInfo.InvariantCulture);

    public static string GenerateBackupHtml(BackupManifest manifest, ProfileSystemMeta meta, JobResult jobResult)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang='en'><head><meta charset='utf-8'>");
        sb.AppendLine($"<title>PC Passport — {H(manifest.SourceMachineName)} ({H(manifest.SourceUserName)})</title>");
        sb.AppendLine($"<style>{SharedCss}</style></head><body><div class='wrap'>");

        string createdStr = manifest.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        sb.AppendLine($"<h1>Workstation Passport: {H(manifest.SourceMachineName)}</h1>");
        sb.AppendLine($"<div class='sub'>User: <b>{H(manifest.SourceUserName)}</b> &nbsp;|&nbsp; Backup Date: {createdStr} &nbsp;|&nbsp; Status: <span class='{StatusCss(jobResult.Status)}'>{H(jobResult.Status.ToString())}</span></div>");

        if (!string.IsNullOrWhiteSpace(manifest.Note))
            sb.AppendLine($"<div class='note'><b>Note:</b> {H(manifest.Note)}</div>");

        string cpuText = string.IsNullOrWhiteSpace(meta.Passport.CpuName) ? "N/A" : meta.Passport.CpuName;
        string ramText = meta.Passport.TotalRamGb > 0 ? $"{meta.Passport.TotalRamGb:F1} GB RAM" : "";
        string serialText = string.IsNullOrWhiteSpace(meta.Passport.SerialNumber) ? "N/A" : meta.Passport.SerialNumber;
        string blSummary = meta.Passport.BitLockerVolumes.Count > 0
            ? string.Join(", ", meta.Passport.BitLockerVolumes.Select(v => $"{v.MountPoint} {v.ProtectionStatus}"))
            : "Not enabled / N/A";

        sb.AppendLine("<div class='grid'>");
        sb.AppendLine($"<div class='card'><div class='lbl'>Hardware / Serial</div><div class='val'>{H($"{meta.Manufacturer} {meta.ProductModel}".Trim())}</div><div class='muted'>S/N: {H(serialText)}</div></div>");
        sb.AppendLine($"<div class='card'><div class='lbl'>CPU &amp; Memory</div><div class='val'>{H(cpuText)}</div><div class='muted'>{H(ramText)}</div></div>");
        sb.AppendLine($"<div class='card'><div class='lbl'>Operating System &amp; License</div><div class='val'>{H(string.IsNullOrWhiteSpace(meta.Passport.OsBuild) ? meta.WindowsVersion : meta.Passport.OsBuild)}</div><div class='muted'>{H(meta.Passport.WindowsActivation)}</div></div>");
        sb.AppendLine($"<div class='card'><div class='lbl'>BitLocker &amp; Default Printer</div><div class='val'>{H(string.IsNullOrEmpty(meta.DefaultPrinter) ? "No default printer" : meta.DefaultPrinter)}</div><div class='muted'>BitLocker: {H(blSummary)} | Lang Key: {H(DescribeHotkey(meta.KeyboardHotkey))}</div></div>");
        sb.AppendLine("</div>");

        if (meta.Passport.NetworkAdapters.Count > 0)
        {
            sb.AppendLine("<h2>Network Configuration (Check for Static IP / DNS)</h2>");
            sb.AppendLine("<table><tr><th>Adapter</th><th>Mode</th><th>IPv4</th><th>Gateway</th><th>DNS</th><th>MAC</th></tr>");
            foreach (var nic in meta.Passport.NetworkAdapters)
            {
                string modeBadge = nic.DhcpEnabled ? "<span class='ok'>DHCP</span>" : "<span class='warn'>STATIC IP</span>";
                sb.AppendLine($"<tr><td>{H(nic.Name)}</td><td>{modeBadge}</td><td>{H(nic.IpAddress)}</td><td>{H(nic.Gateway)}</td><td>{H(nic.DnsServers)}</td><td class='muted'>{H(nic.MacAddress)}</td></tr>");
            }
            sb.AppendLine("</table>");
        }

        sb.AppendLine("<h2>Backup Job Steps</h2>");
        sb.AppendLine("<table><tr><th>Step</th><th>Outcome</th><th>Copied</th><th>Skipped</th><th>Errors</th><th>Details</th></tr>");
        foreach (var step in jobResult.Steps)
        {
            sb.AppendLine($"<tr><td><b>{H(step.Name)}</b></td><td class='{OutcomeCss(step.Outcome)}'>{H(step.Outcome.ToString())}</td><td>{N(step.FilesCopied)}</td><td>{N(step.FilesSkipped)}</td><td>{N(step.FilesFailed)}</td><td>{H(step.Detail)}</td></tr>");
        }
        sb.AppendLine("</table>");

        if (jobResult.Issues.Count > 0)
        {
            sb.AppendLine($"<h2>Issues &amp; Skipped Errors ({N(jobResult.Issues.Count)})</h2>");
            sb.AppendLine("<table><tr><th>Stage</th><th>Path</th><th>Reason</th></tr>");
            foreach (var issue in jobResult.Issues)
                sb.AppendLine($"<tr><td>{H(issue.Stage)}</td><td>{H(issue.Path)}</td><td class='err'>{H(issue.Reason)}</td></tr>");
            sb.AppendLine("</table>");
        }

        sb.AppendLine("<h2>Keyboard Layouts &amp; Browsers</h2><div class='card'>");
        sb.AppendLine("<div><b>Layouts:</b> ");
        if (meta.KeyboardPreload.Count == 0) sb.Append("Not detected");
        foreach (var k in meta.KeyboardPreload)
        {
            string resolved = meta.KeyboardSubstitutes.TryGetValue(k, out var sub) ? sub : k;
            string label = LayoutNames.TryGetValue(resolved, out var n) ? $"{n} ({resolved})" : resolved;
            if (!string.Equals(k, resolved, StringComparison.OrdinalIgnoreCase))
                label += $" [via {k}]";
            sb.Append($"<span class='tag'>{H(label)}</span>");
        }
        sb.AppendLine("</div><div style='margin-top:8px'><b>Backed Up Browsers:</b> ");
        if (manifest.BackedUpBrowsers.Count == 0) sb.Append("None");
        foreach (var b in manifest.BackedUpBrowsers)
            sb.Append($"<span class='tag'>{H(b.Name)}</span>");
        sb.AppendLine("</div></div>");

        if (meta.BrowserExtensions.Count > 0)
        {
            sb.AppendLine($"<h2>Browser Extensions ({N(meta.BrowserExtensions.Count)})</h2>");
            sb.AppendLine("<table><tr><th>Browser / Profile</th><th>Extension</th><th>Version</th><th>Store Link</th></tr>");
            foreach (var ext in meta.BrowserExtensions)
            {
                sb.AppendLine($"<tr><td>{H(ext.BrowserName)} ({H(ext.ProfileName)})</td><td><b>{H(ext.Name)}</b></td><td>{H(ext.Version)}</td><td><a style='color:#60a5fa' href='{H(ext.StoreUrl)}' target='_blank'>Open in Store</a></td></tr>");
            }
            sb.AppendLine("</table>");
        }

        sb.AppendLine("<h2>Mapped Network Drives</h2>");
        if (meta.NetworkDrives.Count == 0)
            sb.AppendLine("<div class='card'>No mapped network drives detected.</div>");
        else
        {
            sb.AppendLine("<table><tr><th>Drive</th><th>Network Path</th></tr>");
            foreach (var d in meta.NetworkDrives)
                sb.AppendLine($"<tr><td><b>{H(d.DriveLetter)}</b></td><td>{H(d.RemotePath)}</td></tr>");
            sb.AppendLine("</table>");
        }

        sb.AppendLine("<h2>Printers</h2>");
        if (meta.Printers.Count == 0)
            sb.AppendLine("<div class='card'>No printers detected.</div>");
        else
        {
            sb.AppendLine("<table><tr><th>Name</th><th>Port / Path</th><th>Driver</th></tr>");
            foreach (var p in meta.Printers)
                sb.AppendLine($"<tr><td>{H(p.Name)}</td><td>{H(p.PortOrPath)}</td><td>{H(p.Driver)}</td></tr>");
            sb.AppendLine("</table>");
        }

        sb.AppendLine($"<h2>Installed Software ({N(meta.InstalledApps.Count)})</h2>");
        sb.AppendLine("<table><tr><th>Name</th><th>Version</th><th>Publisher</th></tr>");
        foreach (var app in meta.InstalledApps)
            sb.AppendLine($"<tr><td>{H(app.Name)}</td><td>{H(app.Version)}</td><td>{H(app.Publisher)}</td></tr>");
        sb.AppendLine("</table>");

        sb.AppendLine("</div></body></html>");
        return sb.ToString();
    }

    public static string GenerateRestoreHtml(RestoreOptions opts, JobResult result)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang='en'><head><meta charset='utf-8'>");
        sb.AppendLine($"<title>Restore Report — {H(opts.TargetProfile.UserName)} on {H(Environment.MachineName)}</title>");
        sb.AppendLine($"<style>{SharedCss}</style></head><body><div class='wrap'>");

        string modeLabel = opts.DryRun ? "Dry-Run Preview" : "Profile Restore Report";
        string nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        sb.AppendLine($"<h1>{modeLabel}: {H(Environment.MachineName)}</h1>");
        sb.AppendLine($"<div class='sub'>Target Profile: <b>{H(opts.TargetProfile.UserName)}</b> ({H(opts.TargetProfile.ProfilePath)}) &nbsp;|&nbsp; Date: {nowStr} &nbsp;|&nbsp; Status: <span class='{StatusCss(result.Status)}'>{H(result.Status.ToString())}</span></div>");

        string policyDesc = opts.ForceReplaceBrowsers
            ? $"{opts.ConflictPolicy} (Browsers: ForceOverwrite)"
            : opts.ConflictPolicy.ToString();

        sb.AppendLine("<div class='grid'>");
        sb.AppendLine($"<div class='card'><div class='lbl'>Source Backup</div><div class='val'>{H(opts.Manifest.SourceMachineName)} ({H(opts.Manifest.SourceUserName)})</div></div>");
        sb.AppendLine($"<div class='card'><div class='lbl'>Conflict Policy</div><div class='val'>{H(policyDesc)}</div></div>");
        sb.AppendLine($"<div class='card'><div class='lbl'>Files Restored / Replaced</div><div class='val'>{N(result.TotalFilesCopied)} copied / {N(result.TotalFilesReplaced)} replaced ({H(HeavyFileInfo.FormatSize(result.TotalBytesCopied))})</div></div>");
        sb.AppendLine($"<div class='card'><div class='lbl'>Skipped / Failed</div><div class='val'>{N(result.TotalFilesSkipped)} skipped / {N(result.TotalFilesFailed)} failed</div></div>");
        sb.AppendLine("</div>");

        if (!string.IsNullOrWhiteSpace(result.ReplacedBackupFolder))
            sb.AppendLine($"<div class='note'><b>Undo Safety:</b> Replaced files were archived before overwriting to: <code>{H(result.ReplacedBackupFolder)}</code></div>");

        if (result.HandoffReminders.Count > 0)
        {
            sb.AppendLine("<div class='note'><b>Post-Migration Checklist:</b><ul style='margin:6px 0 0 18px;padding:0'>");
            foreach (var item in result.HandoffReminders)
                sb.AppendLine($"<li>{H(item)}</li>");
            sb.AppendLine("</ul></div>");
        }

        sb.AppendLine("<h2>Step-by-Step Results</h2>");
        sb.AppendLine("<table><tr><th>Step</th><th>Outcome</th><th>Copied</th><th>Replaced</th><th>Skipped</th><th>Errors</th><th>Details</th></tr>");
        foreach (var step in result.Steps)
        {
            sb.AppendLine($"<tr><td><b>{H(step.Name)}</b></td><td class='{OutcomeCss(step.Outcome)}'>{H(step.Outcome.ToString())}</td><td>{N(step.FilesCopied)}</td><td>{N(step.FilesReplaced)}</td><td>{N(step.FilesSkipped)}</td><td>{N(step.FilesFailed)}</td><td>{H(step.Detail)}</td></tr>");
        }
        sb.AppendLine("</table>");

        if (result.Issues.Count > 0)
        {
            sb.AppendLine($"<h2>Issues &amp; Errors ({N(result.Issues.Count)})</h2>");
            sb.AppendLine("<table><tr><th>Stage</th><th>Path</th><th>Reason</th></tr>");
            foreach (var issue in result.Issues)
                sb.AppendLine($"<tr><td>{H(issue.Stage)}</td><td>{H(issue.Path)}</td><td class='err'>{H(issue.Reason)}</td></tr>");
            sb.AppendLine("</table>");
        }

        sb.AppendLine("</div></body></html>");
        return sb.ToString();
    }

    private static string StatusCss(JobStatus s) => s switch
    {
        JobStatus.Completed => "ok",
        JobStatus.CompletedWithWarnings => "warn",
        _ => "err"
    };

    private static string OutcomeCss(StepOutcome o) => o switch
    {
        StepOutcome.Ok => "ok",
        StepOutcome.Skipped => "muted",
        StepOutcome.Warning => "warn",
        _ => "err"
    };

    private static string DescribeHotkey(string? hotkey) => hotkey switch
    {
        "1" => "Alt + Shift",
        "2" => "Ctrl + Shift",
        "3" => "Not assigned",
        "4" => "Grave Accent (~)",
        _ => "Default"
    };
}
