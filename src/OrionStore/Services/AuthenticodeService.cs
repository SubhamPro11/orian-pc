using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IAuthenticodeService
{
    Task<SignatureInfo> InspectFileAsync(string filePath, string? appId = null, CancellationToken ct = default);
    SignatureInfo InspectFile(string filePath, string? appId = null);
    void RecordAcceptedSigner(string appId, SignatureInfo signature);
}

public sealed class AuthenticodeService : IAuthenticodeService
{
    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;
    private const uint TRUST_E_NOSIGNATURE = 0x800B0100;
    private const uint TRUST_E_SUBJECT_FORM_UNKNOWN = 0x800B0003;

    private readonly string _signersDbPath;

    public AuthenticodeService(string? stateDir = null)
    {
        var dir = stateDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Cache");
        _signersDbPath = Path.Combine(dir, "signers.json");
    }

    public async Task<SignatureInfo> InspectFileAsync(string filePath, string? appId = null, CancellationToken ct = default)
    {
        try
        {
            return await Task.Run(() => InspectFile(filePath, appId), ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
        }
        catch (TimeoutException)
        {
            return new SignatureInfo
            {
                Status = SignatureStatus.CouldNotVerify,
                StatusLabel = "Could not verify",
                ProblemDetail = "Signature verification timed out."
            };
        }
    }

    public SignatureInfo InspectFile(string filePath, string? appId = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new SignatureInfo
            {
                Status = SignatureStatus.CouldNotVerify,
                StatusLabel = "Could not verify",
                ProblemDetail = "File not found."
            };
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is ".zip" or ".msixbundle")
        {
            return new SignatureInfo
            {
                Status = SignatureStatus.CouldNotVerify,
                StatusLabel = "Could not verify",
                ProblemDetail = $"Authenticode PE inspection is not supported for {ext} files."
            };
        }

        try
        {
            uint trustResult = VerifyTrust(filePath);

            X509Certificate2? cert = null;
            try
            {
#pragma warning disable SYSLIB0057
                using var baseCert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
                cert = new X509Certificate2(baseCert);
            }
            catch
            {
                cert = null;
            }

            using (cert)
            {
                if (cert == null && trustResult == TRUST_E_NOSIGNATURE)
                {
                    return new SignatureInfo
                    {
                        Status = SignatureStatus.Unsigned,
                        StatusLabel = "Unsigned"
                    };
                }

                if (cert == null && trustResult == TRUST_E_SUBJECT_FORM_UNKNOWN)
                {
                    return new SignatureInfo
                    {
                        Status = SignatureStatus.CouldNotVerify,
                        StatusLabel = "Could not verify",
                        ProblemDetail = "File format is not recognized for Authenticode verification."
                    };
                }

                if (cert == null)
                {
                    return new SignatureInfo
                    {
                        Status = SignatureStatus.CouldNotVerify,
                        StatusLabel = "Could not verify",
                        ProblemDetail = $"WinVerifyTrust returned 0x{trustResult:X8}"
                    };
                }

                var publisher = ExtractCommonName(cert.Subject);
                var issuer = ExtractCommonName(cert.Issuer);
                var thumb = cert.Thumbprint;
                var (changed, prevPub) = EvaluateSignerChange(appId, publisher, issuer, thumb);

                if (trustResult == 0)
                {
                    return new SignatureInfo
                    {
                        Status = SignatureStatus.SignedValid,
                        StatusLabel = "Signed and valid",
                        Publisher = publisher,
                        Issuer = issuer,
                        Thumbprint = thumb,
                        ValidFrom = cert.NotBefore,
                        ValidTo = cert.NotAfter,
                        SignerChangedFromPrevious = changed,
                        PreviousPublisher = prevPub
                    };
                }

                return new SignatureInfo
                {
                    Status = SignatureStatus.SignedWithProblem,
                    StatusLabel = "Signed with a problem",
                    Publisher = publisher,
                    Issuer = issuer,
                    Thumbprint = thumb,
                    ValidFrom = cert.NotBefore,
                    ValidTo = cert.NotAfter,
                    ProblemDetail = $"Certificate or signature verification failed (0x{trustResult:X8}).",
                    SignerChangedFromPrevious = changed,
                    PreviousPublisher = prevPub
                };
            }
        }
        catch (Exception ex)
        {
            return new SignatureInfo
            {
                Status = SignatureStatus.CouldNotVerify,
                StatusLabel = "Could not verify",
                ProblemDetail = ex.Message
            };
        }
    }

    public (bool Changed, string? PreviousPublisher) EvaluateSignerChange(
        string? appId,
        string? currentPublisher,
        string? currentIssuer,
        string? currentThumbprint)
    {
        if (string.IsNullOrWhiteSpace(appId)) return (false, null);

        var history = LoadSignerHistory();
        if (!history.TryGetValue(appId, out var prev)) return (false, null);

        // Compare publisher subject name first: different publisher always warns
        if (!string.IsNullOrWhiteSpace(prev.Publisher) &&
            !string.Equals(prev.Publisher, currentPublisher, StringComparison.OrdinalIgnoreCase))
        {
            return (true, prev.Publisher);
        }

        // Same publisher + same issuer with new thumbprint = normal certificate renewal (no warning)
        // Warn only if thumbprint changed AND issuer chain also changed
        if (!string.IsNullOrWhiteSpace(prev.Thumbprint) &&
            !string.Equals(prev.Thumbprint, currentThumbprint, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(prev.Issuer) &&
            !string.Equals(prev.Issuer, currentIssuer, StringComparison.OrdinalIgnoreCase))
        {
            return (true, $"{prev.Publisher ?? "Unknown"} (CA changed: {prev.Issuer} → {currentIssuer})");
        }

        return (false, null);
    }

    public void RecordAcceptedSigner(string appId, SignatureInfo signature)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(signature.Thumbprint))
            return;

        try
        {
            var dir = Path.GetDirectoryName(_signersDbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var history = LoadSignerHistory();
            history[appId] = new StoredSigner(signature.Thumbprint, signature.Publisher, signature.Issuer);
            File.WriteAllText(_signersDbPath, JsonSerializer.Serialize(history));
        }
        catch
        {
            // Ignore state write error
        }
    }

    private Dictionary<string, StoredSigner> LoadSignerHistory()
    {
        try
        {
            if (!File.Exists(_signersDbPath)) return new(StringComparer.OrdinalIgnoreCase);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, StoredSigner>>(File.ReadAllText(_signersDbPath));
            return loaded != null
                ? new Dictionary<string, StoredSigner>(loaded, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string ExtractCommonName(string distinguishedName)
    {
        foreach (var part in distinguishedName.Split(','))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                return trimmed[3..].Trim().Trim('"');
        }
        return distinguishedName;
    }

    private static uint VerifyTrust(string filePath)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath
        };
        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = fileInfoPtr,
                dwStateAction = WTD_STATEACTION_VERIFY,
                dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL
            };

            var action = WintrustActionGenericVerifyV2;
            uint res = WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);

            trustData.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);
            return res;
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    private sealed record StoredSigner(string Thumbprint, string? Publisher, string? Issuer = null);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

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
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
