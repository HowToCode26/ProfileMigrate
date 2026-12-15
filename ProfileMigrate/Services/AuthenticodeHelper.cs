using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace ProfileMigrate.Services;

public static class AuthenticodeHelper
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdCacheOnlyUrlRetrieval = 0x00000004;

    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public string? pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, ref WINTRUST_DATA pWVTData);

    public static (bool IsValidSignature, string SignerSubject, string Detail) VerifyFileSignature(
        string filePath,
        string? expectedPublisherContains = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return (false, string.Empty, "File does not exist.");

        IntPtr fileInfoPtr = IntPtr.Zero;
        var data = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = WtdUiNone,
            fdwRevocationChecks = WtdRevokeNone,
            dwUnionChoice = WtdChoiceFile,
            dwStateAction = WtdStateActionVerify,
            dwProvFlags = WtdCacheOnlyUrlRetrieval
        };

        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePath
            };

            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            data.pFile = fileInfoPtr;

            int status = WinVerifyTrust(IntPtr.Zero, WintrustActionGenericVerifyV2, ref data);

            data.dwStateAction = WtdStateActionClose;
            WinVerifyTrust(IntPtr.Zero, WintrustActionGenericVerifyV2, ref data);

            if (status != 0)
                return (false, string.Empty, $"Authenticode verification failed (0x{unchecked((uint)status):X8})");

            string subject = string.Empty;
            try
            {
                #pragma warning disable SYSLIB0057
                using var cert = X509Certificate.CreateFromSignedFile(filePath);
                #pragma warning restore SYSLIB0057
                subject = cert.Subject ?? string.Empty;
            }
            catch
            {
                subject = "(signed, subject unavailable)";
            }

            if (!string.IsNullOrWhiteSpace(expectedPublisherContains) &&
                !subject.Contains(expectedPublisherContains, StringComparison.OrdinalIgnoreCase))
            {
                return (false, subject, $"Valid signature, but signer '{subject}' does not match expected publisher '{expectedPublisherContains}'.");
            }

            return (true, subject, $"Valid Authenticode signature: {subject}");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"Signature check exception: {ex.Message}");
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero)
            {
                Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
                Marshal.FreeHGlobal(fileInfoPtr);
            }
        }
    }
}
