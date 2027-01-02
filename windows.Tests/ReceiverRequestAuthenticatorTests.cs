using System.Security.Cryptography;
using System.Text;
using AboEzzatReceiver.Windows;

internal static class ReceiverRequestAuthenticatorTests
{
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "AboEzzatAuthTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string store = Path.Combine(root, "replay.json");
        const long now = 1_800_000_000_000;
        string secret = Base64Url(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        const string client = "123e4567-e89b-42d3-a456-426614174000";
        byte[] body = Encoding.UTF8.GetBytes("{\"url\":\"https://media.example/video.mp4\"}");
        int passed = 0;

        try
        {
            var auth = new ReceiverRequestAuthenticator(store);
            var valid = Sign("POST", "/queue?source=cast", body, now, "nonce_0123456789abcdef", secret, client);
            Check(auth.TryValidate("POST", "/queue?source=cast", body, valid.Time, valid.Nonce,
                valid.Signature, client, secret, now, out _), "valid signed request accepted", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, valid.Time, valid.Nonce,
                valid.Signature, client, secret, now, out string replay) && replay == "replayed-nonce",
                "duplicate nonce rejected", ref passed);

            var fresh = Sign("POST", "/queue?source=cast", body, now, "nonce_abcdef0123456789", secret, client);
            Check(!auth.TryValidate("POST", "/queue?source=cast", Encoding.UTF8.GetBytes("{}"), fresh.Time,
                fresh.Nonce, fresh.Signature, client, secret, now, out string bodyError) && bodyError == "signature-mismatch",
                "body tampering rejected", ref passed);
            Check(!auth.TryValidate("GET", "/queue?source=cast", body, fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret, now, out string methodError) && methodError == "signature-mismatch",
                "method tampering rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=other", body, fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret, now, out string pathError) && pathError == "signature-mismatch",
                "path and query tampering rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, fresh.Time, fresh.Nonce,
                fresh.Signature, "123e4567-e89b-42d3-a456-426614174001", secret, now, out string clientError)
                && clientError == "signature-mismatch", "client ID is part of signature", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret[..42] + "!", now, out _), "malformed secret rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, fresh.Time, fresh.Nonce,
                fresh.Signature[..42] + "!", client, secret, now, out _), "malformed signature rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, "not-a-time", fresh.Nonce,
                fresh.Signature, client, secret, now, out _), "non-numeric timestamp rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, (now - 90_001).ToString(),
                "nonce_1111111111111111", fresh.Signature, client, secret, now, out _), "expired timestamp rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, (now + 90_001).ToString(),
                "nonce_2222222222222222", fresh.Signature, client, secret, now, out _), "future timestamp rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, fresh.Time, "short",
                fresh.Signature, client, secret, now, out _), "short nonce rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue?source=cast", body, fresh.Time, "nonce with spaces!",
                fresh.Signature, client, secret, now, out _), "non-Base64URL nonce rejected", ref passed);
            Check(!auth.TryValidate("POST", "//evil.example/queue", body, fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret, now, out _), "absolute/network-path target rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue\r\nHost:evil", body, fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret, now, out _), "control characters in target rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue", new byte[1_048_577], fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret, now, out _), "oversized request body rejected", ref passed);
            Check(!auth.TryValidate("POST", "/queue", body, fresh.Time, fresh.Nonce,
                fresh.Signature, "not-a-guid", secret, now, out _), "malformed client ID rejected", ref passed);
            Check(!auth.TryValidate("P OST", "/queue", body, fresh.Time, fresh.Nonce,
                fresh.Signature, client, secret, now, out _), "invalid HTTP method token rejected", ref passed);

            var legacy = Sign("POST", "/play", body, now, "nonce_legacy_123456789", secret, null);
            Check(auth.TryValidate("POST", "/play", body, legacy.Time, legacy.Nonce,
                legacy.Signature, null, secret, now, out _),
                "legacy Android HMAC format without optional client ID accepted", ref passed);

            var persistent = Sign("POST", "/play", body, now, "nonce_persist_123456789", secret, client);
            Check(auth.TryValidate("POST", "/play", body, persistent.Time, persistent.Nonce,
                persistent.Signature, client, secret, now, out _), "second unique request accepted", ref passed);
            var afterRestart = new ReceiverRequestAuthenticator(store);
            Check(!afterRestart.TryValidate("POST", "/play", body, persistent.Time, persistent.Nonce,
                persistent.Signature, client, secret, now, out string restartError) && restartError == "replayed-nonce",
                "replay nonce persists across authenticator restart", ref passed);

            var expired = Sign("POST", "/play", body, now, "nonce_expired_123456789", secret, client);
            Check(auth.TryValidate("POST", "/play", body, expired.Time, expired.Nonce,
                expired.Signature, client, secret, now, out _), "third unique request accepted", ref passed);
            var later = Sign("POST", "/play", body, now + 120_001, "nonce_expired_123456789", secret, client);
            Check(auth.TryValidate("POST", "/play", body, later.Time, later.Nonce,
                later.Signature, client, secret, now + 120_001, out _), "expired nonce can be pruned and reused", ref passed);

            Console.WriteLine($"PASS: {passed} HMAC, input-validation, tamper, replay and persistence checks.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static (string Time, string Nonce, string Signature) Sign(
        string method, string target, byte[] body, long time, string nonce, string secret, string? client)
    {
        string timestamp = time.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string bodyHash = Convert.ToBase64String(SHA256.HashData(body)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var parts = new List<string> { method.ToUpperInvariant(), target, bodyHash, timestamp, nonce };
        if (!string.IsNullOrEmpty(client)) parts.Add(client);
        string canonical = string.Join("\n", parts);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        string signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (timestamp, nonce, signature);
    }

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void Check(bool condition, string name, ref int passed)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
        passed++;
    }
}
