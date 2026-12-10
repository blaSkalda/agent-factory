using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace AgentFactory.Core.Security;

/// <summary>
/// Windows Authenticode check of a downloaded executable before the app runs it: the signature must be valid
/// (WinVerifyTrust) and the signer's organisation must be the expected vendor. The vendor manifests carry the hash
/// next to the binary, so a hash only proves an intact transfer, not who built the file (audit C-07, GEM-07).
/// claude.exe is signed by "Anthropic, PBC" and agy.exe by "Google LLC" (checked 2026-11-20).
/// </summary>
public static class Authenticode
{
    /// <summary>Null when <paramref name="path"/> carries a valid signature from <paramref name="organization"/>; otherwise why not.</summary>
    public static string? VerifyPublisher(string path, string organization)
    {
        if (!OperatingSystem.IsWindows()) return null; // native installs exist only on Windows
        var trust = WinVerifyTrust(path);
        if (trust != 0) return $"{Path.GetFileName(path)} nemá platný digitální podpis (0x{trust:X8}); nic se nespustilo.";
        try
        {
            using var signer = Signer(path);
            // The organisation exactly as the certificate's O attribute (OID 2.5.4.10), never a substring of the
            // whole subject, where a CN could carry "O=Google LLC," as text (agy code review M-1).
            return Organizations(signer).Contains(organization, StringComparer.Ordinal)
                ? null
                : $"{Path.GetFileName(path)} je podepsaný „{signer.GetNameInfo(X509NameType.SimpleName, forIssuer: false)}“, ne „{organization}“; nic se nespustilo.";
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            return $"Podpis {Path.GetFileName(path)} nejde přečíst: {ex.Message}";
        }
    }

    /// <summary>
    /// Who validly signed <paramref name="path"/> (the signer's subject), or null when it is unsigned, the signature is not
    /// valid, or this is not Windows. Used to require that an app update comes from the publisher of the running app
    /// (agy code review H-11): while the app is unsigned there is nothing to compare, once it is signed an MSI from
    /// anyone else is refused.
    /// </summary>
    public static string? PublisherOf(string? path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        if (WinVerifyTrust(path) != 0) return null;
        try
        {
            using var signer = Signer(path);
            return signer.Subject;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    public static IEnumerable<string> Organizations(X509Certificate2 certificate) =>
        certificate.SubjectName.EnumerateRelativeDistinguishedNames()
            .Where(rdn => !rdn.HasMultipleElements && rdn.GetSingleElementType().Value == "2.5.4.10")
            .Select(rdn => rdn.GetSingleElementValue())
            .OfType<string>()
            .ToList();

    private static X509Certificate2 Signer(string path)
    {
#pragma warning disable SYSLIB0057 // reading the signer of a signed file, not loading a certificate from it
        using var raw = X509Certificate.CreateFromSignedFile(path);
        return new X509Certificate2(raw);
#pragma warning restore SYSLIB0057
    }

    private static uint WinVerifyTrust(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 0,   // WTD_REVOKE_NONE (offline-friendly; the chain itself is still checked)
                dwUnionChoice = 1,         // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,         // WTD_STATEACTION_VERIFY
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            var result = WinVerifyTrustNative(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            // Closing only releases the verification state; its result cannot change the verdict already taken.
            _ = WinVerifyTrustNative(IntPtr.Zero, ref action, ref data);
            return result;
        }
        finally
        {
            // The marshalled path string inside the structure is freed first, then the block (agy code review M-2).
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    [DllImport("wintrust.dll", EntryPoint = "WinVerifyTrust", CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrustNative(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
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
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
