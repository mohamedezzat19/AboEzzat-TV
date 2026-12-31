using System;
using System.IO;
using System.Linq;
using AboEzzatReceiver.Windows;

internal static class ReceiverPairingStoreTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP: DPAPI pairing-store tests require Windows.");
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "AboEzzatPairingTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Receiver pairing test failed: " + message);
            passed++;
        }

        try
        {
            var store = new ReceiverPairingStore(root);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string clientA = "8c2b4d7e-1a3f-4c5d-8e9f-0123456789ab";
            string clientB = "9d3c5e8f-2b4a-4d6e-9f01-123456789abc";

            string code = store.CreatePairingCode(now);
            Check(code.Length == 8 && code.All(char.IsAsciiDigit), "Pairing code is not eight ASCII digits.");
            Check(store.TryPair(code, clientA, now.AddSeconds(1), out string secretA, out _), "Valid code was rejected.");
            Check(secretA.Length == 43, "Generated secret is not 256-bit Base64URL.");
            Check(secretA.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'), "Secret contains non-Base64URL characters.");
            Check(store.TryGetSecret(clientA, out string storedA) && storedA == secretA, "Client secret was not stored.");
            Check(!store.TryPair(code, clientB, now.AddSeconds(2), out _, out _), "Single-use code was accepted twice.");

            var reloaded = new ReceiverPairingStore(root);
            Check(reloaded.TryGetSecret(clientA, out string afterRestart) && afterRestart == secretA,
                "Client pairing did not survive process restart.");
            Check(reloaded.GetPairedClientIds().SequenceEqual(new[] { clientA }), "Paired client list is incorrect.");

            string nextCode = reloaded.CreatePairingCode(now);
            Check(!reloaded.TryPair("bad", clientB, now, out _, out _), "Malformed code was accepted.");
            Check(reloaded.TryPair(nextCode, clientB, now, out string secretB, out _), "Malformed attempt consumed valid code.");
            Check(secretB != secretA, "Two clients received the same secret.");
            Check(reloaded.TryGetSecret(clientB, out string storedB) && storedB == secretB, "Second client secret missing.");
            Check(reloaded.TryGetSecret("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", out _) == false,
                "Unknown client unexpectedly inherited another client's key.");

            Check(reloaded.RevokeClient(clientA), "Existing client could not be revoked.");
            Check(!reloaded.TryGetSecret(clientA, out _), "Revoked client secret remains available.");
            Check(!reloaded.RevokeClient(clientA), "Revoking the same client twice reported success.");

            string expiredCode = reloaded.CreatePairingCode(now);
            Check(!reloaded.TryPair(expiredCode, clientA, now.AddMinutes(6), out _, out string expiryError)
                && expiryError == "pairing-code-expired", "Expired pairing code was accepted.");

            string lockCode = reloaded.CreatePairingCode(now);
            string wrongCode = lockCode == "00000000" ? "00000001" : "00000000";
            for (int i = 0; i < 5; i++)
                Check(!reloaded.TryPair(wrongCode, clientA, now.AddSeconds(i), out _, out _),
                    "Incorrect pairing code was accepted.");
            Check(!reloaded.TryPair(lockCode, clientA, now.AddSeconds(6), out _, out string lockError)
                && lockError == "pairing-attempt-limit", "Five failed attempts did not lock the code.");

            string resetCode = reloaded.CreatePairingCode(now);
            Check(reloaded.TryPair(resetCode, clientA, now, out _, out _), "New code did not reset failed-attempt lockout.");

            string legacyRoot = Path.Combine(root, "legacy");
            var legacy = new ReceiverPairingStore(legacyRoot);
            string legacyCode = legacy.CreatePairingCode(now);
            Check(legacy.TryPair(legacyCode, null, now, out string legacySecret, out _), "Legacy client pairing failed.");
            Check(legacy.HasLegacyPairing, "Legacy pairing flag was not persisted.");
            Check(legacy.TryGetSecret(clientB, out string fallback) && fallback == legacySecret,
                "Legacy key fallback for upgraded clients failed.");

            string fullRoot = Path.Combine(root, "limit");
            var limited = new ReceiverPairingStore(fullRoot);
            for (int i = 0; i < 24; i++)
            {
                string id = $"00000000-0000-4000-8000-{i:D12}";
                string c = limited.CreatePairingCode(now);
                Check(limited.TryPair(c, id, now, out _, out _), "Client capacity rejected a slot below the limit.");
            }
            string overflowCode = limited.CreatePairingCode(now);
            Check(!limited.TryPair(overflowCode, "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", now, out _, out string limitError)
                && limitError == "paired-client-limit", "Client limit was not enforced.");

            string corruptRoot = Path.Combine(root, "corrupt");
            var corrupt = new ReceiverPairingStore(corruptRoot);
            _ = corrupt.CreatePairingCode(now);
            File.WriteAllBytes(Path.Combine(corruptRoot, "pairing-state.dpapi"), new byte[] { 1, 2, 3, 4 });
            bool failedClosed = false;
            try { _ = new ReceiverPairingStore(corruptRoot); }
            catch (InvalidDataException) { failedClosed = true; }
            Check(failedClosed, "Corrupt encrypted state silently reset pairing data.");

            Console.WriteLine($"PASS: Windows DPAPI pairing store ({passed} assertions): one-time codes, expiry, lockout, per-client keys, persistence, legacy fallback, revocation, capacity and corruption handling.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
