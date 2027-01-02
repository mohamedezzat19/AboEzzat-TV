using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AboEzzatReceiver.Windows;

public static class ReceiverTlsIdentityTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP: DPAPI TLS identity persistence test requires Windows.");
            return;
        }

        string directory = Path.Combine(Path.GetTempPath(), "AboEzzatTlsTests", Guid.NewGuid().ToString("N"));
        try
        {
            string firstFingerprint;
            using (var first = ReceiverTlsIdentity.LoadOrCreate(directory))
            {
                firstFingerprint = first.Fingerprint;
                Assert(firstFingerprint.Length == 43
                    && firstFingerprint.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
                    "TLS certificate fingerprint is not unpadded Base64URL SHA-256.");
                Assert(first.Certificate.HasPrivateKey,
                    "Generated TLS certificate does not contain its private key.");
                Assert(first.Certificate.GetNameInfo(X509NameType.SimpleName, false) == "AboEzzat Receiver",
                    "Generated TLS certificate subject does not match the Android Receiver identity.");
                Assert(first.Certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow,
                    "Generated TLS certificate is already expired.");
                using (var publicKey = first.Certificate.GetECDsaPublicKey())
                    Assert(publicKey?.KeySize == 256, "Generated TLS certificate is not P-256.");
                var eku = first.Certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
                Assert(eku?.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1") == true,
                    "TLS certificate is missing the Server Authentication EKU.");
                var usage = first.Certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
                Assert(usage?.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature) == true,
                    "TLS certificate is missing the DigitalSignature key usage.");
                Assert(first.Certificate.Extensions.OfType<X509BasicConstraintsExtension>()
                    .FirstOrDefault()?.CertificateAuthority == false,
                    "TLS leaf certificate must not be a CA.");
                Assert(first.Certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Any(),
                    "TLS certificate is missing its Subject Key Identifier.");
            }

            string identityPath = Path.Combine(directory, "receiver-tls-identity.dpapi");
            Assert(File.Exists(identityPath), "DPAPI-protected TLS identity was not persisted.");
            byte[] protectedBytes = File.ReadAllBytes(identityPath);
            Assert(protectedBytes.Length > 128, "Persisted DPAPI identity is unexpectedly short.");

            using var second = ReceiverTlsIdentity.LoadOrCreate(directory);
            Assert(second.Fingerprint == firstFingerprint,
                "TLS certificate fingerprint changed after reloading the persisted identity.");
            Assert(second.Certificate.HasPrivateKey,
                "Reloaded TLS identity lost its private key.");

            byte[] corruptIdentity = RandomNumberGenerator.GetBytes(64);
            File.WriteAllBytes(identityPath, corruptIdentity);
            AssertThrows<CryptographicException>(() => ReceiverTlsIdentity.LoadOrCreate(directory),
                "A corrupt existing identity must fail closed rather than rotate the certificate.");
            Assert(File.ReadAllBytes(identityPath).SequenceEqual(corruptIdentity),
                "A corrupt identity file was unexpectedly overwritten.");

            Console.WriteLine("PASS: Windows TLS identity uses P-256 and exposes a 43-character Base64URL SHA-256 pin.");
            Console.WriteLine("PASS: DPAPI-protected TLS identity survives reload without changing its certificate pin.");
        }
        finally
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void AssertThrows<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }
}
