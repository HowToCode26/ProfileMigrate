using System.Management;
using System.Text.RegularExpressions;
using ProfileMigrate.Models;

namespace ProfileMigrate.Services;

public static partial class SystemPassportService
{
    [GeneratedRegex(@"^\d+\.\d+\.\d+\.\d+$")]
    private static partial Regex Ipv4Regex();

    public static Task<SystemPassportInfo> CollectPassportAsync(AppLog? log, CancellationToken ct)
        => Task.Run(() => CollectPassportSync(log, ct), ct);

    private static SystemPassportInfo CollectPassportSync(AppLog? log, CancellationToken ct)
    {
        var passport = new SystemPassportInfo { OsBuild = Environment.OSVersion.VersionString };

        try
        {
            using var bios = new ManagementObjectSearcher("SELECT SerialNumber FROM Win32_BIOS");
            foreach (ManagementObject obj in bios.Get()) { using (obj) { passport.SerialNumber = obj["SerialNumber"]?.ToString()?.Trim() ?? ""; break; } }
        }
        catch (Exception ex) { log?.Debug("Passport", $"BIOS query failed: {ex.Message}"); }

        try
        {
            using var cpu = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (ManagementObject obj in cpu.Get()) { using (obj) { passport.CpuName = obj["Name"]?.ToString()?.Trim() ?? ""; break; } }
        }
        catch (Exception ex) { log?.Debug("Passport", $"CPU query failed: {ex.Message}"); }

        try
        {
            using var cs = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            foreach (ManagementObject obj in cs.Get())
            {
                using (obj)
                {
                    if (obj["TotalPhysicalMemory"] != null)
                        passport.TotalRamGb = Math.Round(Convert.ToDouble(obj["TotalPhysicalMemory"]) / (1024d * 1024 * 1024), 1);
                    break;
                }
            }
        }
        catch (Exception ex) { log?.Debug("Passport", $"RAM query failed: {ex.Message}"); }

        try
        {
            using var os = new ManagementObjectSearcher("SELECT Caption, BuildNumber FROM Win32_OperatingSystem");
            foreach (ManagementObject obj in os.Get())
            {
                using (obj)
                {
                    string cap = obj["Caption"]?.ToString()?.Trim() ?? "";
                    string bld = obj["BuildNumber"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrWhiteSpace(cap))
                        passport.OsBuild = string.IsNullOrWhiteSpace(bld) ? cap : $"{cap} (Build {bld})";
                    break;
                }
            }
        }
        catch (Exception ex) { log?.Debug("Passport", $"OS query failed: {ex.Message}"); }

        try
        {
            ct.ThrowIfCancellationRequested();
            using var lic = new ManagementObjectSearcher("SELECT LicenseStatus FROM SoftwareLicensingProduct WHERE ApplicationId='55c92734-d682-4d71-983e-d6ec3f16059f' AND PartialProductKey IS NOT NULL");
            foreach (ManagementObject obj in lic.Get())
            {
                using (obj)
                {
                    uint st = obj["LicenseStatus"] != null ? Convert.ToUInt32(obj["LicenseStatus"]) : 0;
                    passport.WindowsActivation = st switch { 1 => "Licensed (Activated)", 2 => "OOB Grace", 3 => "OOT Grace", 5 => "Notification (Unactivated)", _ => "Unknown" };
                    break;
                }
            }
        }
        catch (Exception ex) { log?.Debug("Passport", $"License query failed: {ex.Message}"); }

        try
        {
            ct.ThrowIfCancellationRequested();
            using var nics = new ManagementObjectSearcher("SELECT Description, MACAddress, DHCPEnabled, IPAddress, DefaultIPGateway, DNSServerSearchOrder FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE");
            foreach (ManagementObject obj in nics.Get())
            {
                using (obj)
                {
                    var ips = (obj["IPAddress"] as string[] ?? Array.Empty<string>()).Where(ip => Ipv4Regex().IsMatch(ip));
                    var gws = obj["DefaultIPGateway"] as string[] ?? Array.Empty<string>();
                    var dns = obj["DNSServerSearchOrder"] as string[] ?? Array.Empty<string>();
                    passport.NetworkAdapters.Add(new NetworkAdapterPassport
                    {
                        Name = obj["Description"]?.ToString()?.Trim() ?? "",
                        MacAddress = obj["MACAddress"]?.ToString()?.Trim() ?? "",
                        DhcpEnabled = obj["DHCPEnabled"] is bool b && b,
                        IpAddress = string.Join(", ", ips),
                        Gateway = string.Join(", ", gws),
                        DnsServers = string.Join(", ", dns)
                    });
                }
            }
        }
        catch (Exception ex) { log?.Debug("Passport", $"NIC query failed: {ex.Message}"); }

        try
        {
            ct.ThrowIfCancellationRequested();
            var blScope = new ManagementScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption");
            blScope.Connect();
            using var bl = new ManagementObjectSearcher(blScope, new ObjectQuery("SELECT DriveLetter, ProtectionStatus FROM Win32_EncryptableVolume"));
            foreach (ManagementObject vol in bl.Get())
            {
                using (vol)
                {
                    string dl = vol["DriveLetter"]?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(dl)) continue;
                    uint st = vol["ProtectionStatus"] != null ? Convert.ToUInt32(vol["ProtectionStatus"]) : 2;
                    passport.BitLockerVolumes.Add(new BitLockerVolumeInfo
                    {
                        MountPoint = dl,
                        ProtectionStatus = st switch { 1 => "On", 0 => "Off", _ => "Unknown" }
                    });
                }
            }
        }
        catch (Exception ex) { log?.Debug("Passport", $"BitLocker WMI query skipped: {ex.Message}"); }

        return passport;
    }
}
