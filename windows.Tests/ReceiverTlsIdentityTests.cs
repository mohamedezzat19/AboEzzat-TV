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
                Assert(first.Certificate.GetECDsaPublicKey()?.KeySize == 256,
                    "Generated TLS certificate is not P-256.");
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
}
