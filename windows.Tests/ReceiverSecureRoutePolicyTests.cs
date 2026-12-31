using System;
using AboEzzatReceiver.Windows;

internal static class ReceiverSecureRoutePolicyTests
{
    public static void Run()
    {
        int passed = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Secure route policy test failed: " + message);
            passed++;
        }

        Check(ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "application/json", 80,
            out var kind, out int max, out _), "Valid pairing route rejected.");
        Check(kind == ReceiverSecureRouteKind.Pairing && max == 1024, "Pairing route classification or limit incorrect.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("GET", "/pair?code=12345678", null, 0, out _, out _, out _),
            "Pairing code in URL was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "text/plain", 80, out _, out _, out _),
            "Pairing accepted a non-JSON content type.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "application/json", 0, out _, out _, out _),
            "Empty pairing body was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "application/json", 1025, out _, out _, out _),
            "Oversized pairing body was accepted.");
        Check(ReceiverSecureRoutePolicy.TryClassify("POST", "/play", "application/json", 65536,
            out kind, out max, out _), "Maximum-size play request rejected.");
        Check(kind == ReceiverSecureRouteKind.AuthenticatedCommand && max == 65536,
            "Play route did not require authenticated-command classification.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/play", null, 65537, out _, out _, out _),
            "Oversized play body was accepted.");
        Check(ReceiverSecureRoutePolicy.TryClassify("POST", "/queue", "application/json", 524288,
            out _, out max, out _) && max == 524288, "Queue body limit is incorrect.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/queue", null, 524289, out _, out _, out _),
            "Oversized queue body was accepted.");
        Check(ReceiverSecureRoutePolicy.TryClassify("POST", "/share/chunk", null, 65536,
            out kind, out _, out _) && kind == ReceiverSecureRouteKind.AuthenticatedCommand,
            "Share chunk route rejected.");
        Check(ReceiverSecureRoutePolicy.TryClassify("POST", "/share/finish", null, 1,
            out _, out _, out _), "Share finish route rejected.");
        Check(ReceiverSecureRoutePolicy.TryClassify("GET", "/diagnostics/latest", null, 0,
            out kind, out _, out _) && kind == ReceiverSecureRouteKind.Diagnostics,
            "Latest diagnostics route rejected.");
        Check(ReceiverSecureRoutePolicy.TryClassify("GET", "/diagnostics/recent?limit=5", null, 0,
            out _, out _, out _), "Recent diagnostics query route rejected.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("GET", "/diagnostics/latest", null, 1,
            out _, out _, out _), "Diagnostics request body was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("GET", "/unknown", null, 0, out _, out _, out _),
            "Unknown GET route was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/unknown", null, 0, out _, out _, out _),
            "Unknown POST route was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("DELETE", "/play", null, 0, out _, out _, out _),
            "Unsupported HTTP method was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "//evil.example/play", null, 0, out _, out _, out _),
            "Network-path request target was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "https://evil.example/play", null, 0, out _, out _, out _),
            "Absolute-form request target was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/play#fragment", null, 0, out _, out _, out _),
            "Fragment-bearing request target was accepted.");
        Check(!ReceiverSecureRoutePolicy.TryClassify("POST", "/play", null, -1, out _, out _, out _),
            "Negative content length was accepted.");

        Console.WriteLine($"PASS: secure route allow-list and body policy ({passed} assertions).");
    }
}
