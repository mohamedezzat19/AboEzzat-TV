using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AboEzzatReceiver.Windows;

/// <summary>
/// Stable, per-Windows-user TLS identity used by the Receiver control endpoint.
/// The private-key PFX is protected with Windows DPAPI (CurrentUser) at rest.
/// </summary>
public sealed class ReceiverTlsIdentity : IDisposable
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const string FileName = "receiver-tls-identity.dpapi";
    private readonly X509Certificate2 _certificate;

    private ReceiverTlsIdentity(X509Certificate2 certificate)
    {
        _certificate = certificate;
        Fingerprint = ToBase64Url(SHA256.HashData(certificate.RawData));
    }

    public X509Certificate2 Certificate => _certificate;
    public string Fingerprint { get; }

    public static ReceiverTlsIdentity LoadOrCreate(string? storageDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Receiver TLS identity storage requires Windows DPAPI.");

        string directory = storageDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AboEzzatReceiver");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName);

        if (File.Exists(path))
        {
            // Do not silently replace a damaged identity: that would invalidate every paired client pin.
            byte[] protectedPfx = File.ReadAllBytes(path);
            try
            {
                byte[] pfx = UnprotectForCurrentUser(protectedPfx);
                return new ReceiverTlsIdentity(ImportAndValidate(pfx));
            }
            finally { CryptographicOperations.ZeroMemory(protectedPfx); }
        }

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=AboEzzat Receiver", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 generated = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        byte[] exportedPfx = generated.Export(X509ContentType.Pkcs12);
        try
        {
            byte[] protectedBytes = ProtectForCurrentUser(exportedPfx);
            string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, protectedBytes);
                File.Move(temporaryPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another app instance won the first-run race; load its stable identity.
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                byte[] winnerProtected = File.ReadAllBytes(path);
                try { return new ReceiverTlsIdentity(ImportAndValidate(UnprotectForCurrentUser(winnerProtected))); }
                finally { CryptographicOperations.ZeroMemory(winnerProtected); }
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                CryptographicOperations.ZeroMemory(protectedBytes);
            }

            return new ReceiverTlsIdentity(ImportAndValidate(exportedPfx));
        }
        finally { CryptographicOperations.ZeroMemory(exportedPfx); }
    }

    private static X509Certificate2 ImportAndValidate(byte[] pfx)
    {
        try
        {
            var certificate = new X509Certificate2(pfx, (string?)null,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            DateTime now = DateTime.UtcNow;
            if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
            {
                certificate.Dispose();
                throw new CryptographicException("Stored Receiver identity is outside its validity period.");
            }
            using ECDsa? privateKey = certificate.GetECDsaPrivateKey();
            using ECDsa? publicKey = certificate.GetECDsaPublicKey();
            var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
            bool allowsTlsServer = eku?.EnhancedKeyUsages.Cast<Oid>()
                .Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1") == true;
            var keyUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
            if (!string.Equals(certificate.GetNameInfo(X509NameType.SimpleName, false),
                    "AboEzzat Receiver", StringComparison.Ordinal)
                || privateKey?.KeySize != 256 || publicKey?.KeySize != 256
                || !allowsTlsServer
                || keyUsage?.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature) != true
                || certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority != false)
            {
                certificate.Dispose();
                throw new CryptographicException("Stored Receiver identity is not a valid P-256 EC signing certificate.");
            }
            return certificate;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static byte[] ProtectForCurrentUser(byte[] data) => TransformDpapi(data, protect: true);
    private static byte[] UnprotectForCurrentUser(byte[] data) => TransformDpapi(data, protect: false);

    private static byte[] TransformDpapi(byte[] input, bool protect)
    {
        if (input.Length == 0) throw new CryptographicException("Cannot protect an empty TLS identity.");
        IntPtr inputMemory = Marshal.AllocHGlobal(input.Length);
        IntPtr outputMemory = IntPtr.Zero;
        int outputBlobLength = 0;
        try
        {
            Marshal.Copy(input, 0, inputMemory, input.Length);
            var inputBlob = new DataBlob { Length = input.Length, Data = inputMemory };
            DataBlob outputBlob;
            bool success = protect
                ? CryptProtectData(ref inputBlob, "AboEzzat Receiver TLS identity", IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob);
            if (!success)
                throw new CryptographicException(Marshal.GetLastWin32Error());

            outputMemory = outputBlob.Data;
            outputBlobLength = outputBlob.Length;
            byte[] output = new byte[outputBlob.Length];
            Marshal.Copy(outputBlob.Data, output, 0, output.Length);
            return output;
        }
        finally
        {
            // DPAPI input/output may contain the exported private-key PFX.
            try
            {
                Marshal.Copy(new byte[input.Length], 0, inputMemory, input.Length);
                if (outputMemory != IntPtr.Zero && outputBlobLength > 0)
                    Marshal.Copy(new byte[outputBlobLength], 0, outputMemory, outputBlobLength);
            }
            finally
            {
                Marshal.FreeHGlobal(inputMemory);
                if (outputMemory != IntPtr.Zero) LocalFree(outputMemory);
            }
        }
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _certificate.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string description,
        IntPtr optionalEntropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description,
        IntPtr optionalEntropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
