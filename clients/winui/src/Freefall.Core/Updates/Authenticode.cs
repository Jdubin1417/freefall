using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Freefall.Core.Updates;

/// <summary>What Windows says about a file's Authenticode signature: <see cref="Status"/> is
/// WinVerifyTrust's answer (0: trusted), <see cref="Signer"/> the signing certificate's subject.</summary>
public sealed record AuthenticodeResult(int Status, X500DistinguishedName? Signer)
{
    public bool Trusted => Status == 0 && Signer is not null;
}

/// <summary>Checks an installer's Authenticode signature (a fake in tests).</summary>
public interface IInstallerSignature
{
    /// <summary>Blocking (a revocation check may go to the network): call it off the UI thread.</summary>
    AuthenticodeResult Verify(string path);
}

/// <summary>
/// WinVerifyTrust with <c>WINTRUST_ACTION_GENERIC_VERIFY_V2</c> (no UI; by default the
/// whole chain checked for revocation, root excluded), then the signer certificate from
/// the file (<see cref="X509Certificate.CreateFromSignedFile"/>).
/// </summary>
public sealed partial class WinTrustSignature(bool checkRevocation = true) : IInstallerSignature
{
    public const int TrustENoSignature = unchecked((int)0x800B0100);
    public const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    public const int TrustEProviderUnknown = unchecked((int)0x800B0001);
    public const int TrustEBadDigest = unchecked((int)0x80096010);
    public const int TrustEExplicitDistrust = unchecked((int)0x800B0111);
    public const int TrustESubjectNotTrusted = unchecked((int)0x800B0004);
    public const int CertEExpired = unchecked((int)0x800B0101);
    public const int CertEUntrustedRoot = unchecked((int)0x800B0109);
    public const int CertEChaining = unchecked((int)0x800B010A);
    public const int CertERevoked = unchecked((int)0x800B010C);
    public const int CertERevocationFailure = unchecked((int)0x800B010E);
    public const int CryptERevocationOffline = unchecked((int)0x80092013);
    public const int CryptESecuritySettings = unchecked((int)0x80092026);

    static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    const uint WtdUiNone = 2;
    const uint WtdRevokeNone = 0;
    const uint WtdRevokeWholeChain = 1;
    const uint WtdChoiceFile = 1;
    const uint WtdStateActionVerify = 1;
    const uint WtdStateActionClose = 2;
    const uint WtdRevocationCheckNone = 0x10;
    const uint WtdRevocationCheckChainExcludeRoot = 0x80;
    const uint WtdDisableMd2Md4 = 0x2000;
    static readonly nint NoInteractiveUser = -1;

    [StructLayout(LayoutKind.Sequential)]
    struct WinTrustFileInfo
    {
        public uint CbStruct;
        public nint FilePath;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WinTrustData
    {
        public uint CbStruct;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public nint FileInfo;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [LibraryImport("wintrust.dll", EntryPoint = "WinVerifyTrust")]
    private static unsafe partial int WinVerifyTrust(nint hwnd, Guid* action, WinTrustData* data);

    public AuthenticodeResult Verify(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var status = WinVerify(Path.GetFullPath(path));
        if (status != 0)
        {
            return new(status, null);
        }
        try
        {
            // The signer of the signature WinVerifyTrust just accepted.
#pragma warning disable SYSLIB0057 // X509CertificateLoader reads no Authenticode signature.
            using var signed = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            using var cert = X509CertificateLoader.LoadCertificate(signed.GetRawCertData());
            return new(0, new X500DistinguishedName(cert.SubjectName.RawData));
        }
        catch (CryptographicException)
        {
            return new(TrustENoSignature, null);
        }
    }

    unsafe int WinVerify(string path)
    {
        var action = GenericVerifyV2;
        fixed (char* p = path)
        {
            var file = new WinTrustFileInfo
            {
                CbStruct = (uint)sizeof(WinTrustFileInfo),
                FilePath = (nint)p,
            };
            var data = new WinTrustData
            {
                CbStruct = (uint)sizeof(WinTrustData),
                UiChoice = WtdUiNone,
                RevocationChecks = checkRevocation ? WtdRevokeWholeChain : WtdRevokeNone,
                UnionChoice = WtdChoiceFile,
                FileInfo = (nint)(&file),
                StateAction = WtdStateActionVerify,
                ProvFlags = (checkRevocation ? WtdRevocationCheckChainExcludeRoot : WtdRevocationCheckNone) | WtdDisableMd2Md4,
            };
            var status = WinVerifyTrust(NoInteractiveUser, &action, &data);
            data.StateAction = WtdStateActionClose;
            _ = WinVerifyTrust(NoInteractiveUser, &action, &data);
            return status;
        }
    }

    /// <summary>A refused signature in plain words.</summary>
    public static string Describe(int status) => status switch
    {
        TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown =>
            "The downloaded installer is not signed, so it was not installed.",
        TrustEBadDigest =>
            "The downloaded installer was changed after it was signed, so it was not installed.",
        CertERevoked =>
            "The certificate that signed the downloaded installer was revoked, so it was not installed.",
        CertEExpired =>
            "The certificate that signed the downloaded installer has expired, so it was not installed.",
        CryptERevocationOffline or CertERevocationFailure =>
            "Windows could not check whether the installer's certificate is still valid (no connection?), so it was not installed. Try again.",
        CertEUntrustedRoot or CertEChaining or TrustEExplicitDistrust or TrustESubjectNotTrusted or CryptESecuritySettings =>
            "Windows does not trust the downloaded installer's signature, so it was not installed.",
        _ => $"Windows could not verify the downloaded installer's signature (0x{status:X8}), so it was not installed.",
    };
}
