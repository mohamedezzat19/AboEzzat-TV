using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AboEzzatReceiver.Windows;

/// <summary>
/// Validates the HMAC request format used by current AboEzzat Cast.
/// The HTTPS listener must call this only after TLS pinning/pairing has
/// established the client secret.
/// </summary>
public sealed class ReceiverRequestAuthenticator
{
    private const long AllowedClockSkewMilliseconds = 90_000;
    private const long NonceLifetimeMilliseconds = 120_000;
    private const int MaximumRememberedNonces = 4096;
    private readonly object _sync = new();
    private readonly string _replayStorePath;
    private readonly Dictionary<string, long> _recentNonces;

    public ReceiverRequestAuthenticator(string replayStorePath)
    {
        if (string.IsNullOrWhiteSpace(replayStorePath))
            throw new ArgumentException("A replay-store path is required.", nameof(replayStorePath));
        _replayStorePath = replayStorePath;
        _recentNonces = LoadReplayStore(replayStorePath);
    }

    public bool TryValidate(
        string method, string pathAndQuery, ReadOnlySpan<byte> requestBody,
        string? timestamp, string? nonce, string? suppliedSignature,
        string? clientId, string? pairingSecret, long nowUnixMilliseconds,
        out string error)
    {
        error = "invalid-request";
        if (string.IsNullOrWhiteSpace(method) || string.IsNullOrEmpty(pathAndQuery)
            || string.IsNullOrEmpty(pairingSecret) || pairingSecret.Length < 40)
        {
            error = "missing-authentication-data";
            return false;
        }

        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(nonce)
            || nonce.Length < 16 || nonce.Length > 80
            || string.IsNullOrEmpty(suppliedSignature) || suppliedSignature.Length != 43
            || !IsBase64Url(suppliedSignature))
        {
            error = "invalid-authentication-headers";
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out long requestTime)
            || requestTime < nowUnixMilliseconds - AllowedClockSkewMilliseconds
            || requestTime > nowUnixMilliseconds + AllowedClockSkewMilliseconds)
        {
            error = "request-time-out-of-range";
            return false;
        }

        if (clientId is not null && clientId.Length > 80)
        {
            error = "invalid-client-id";
            return false;
        }

        string bodyHash = Base64Url(SHA256.HashData(requestBody));
        var canonicalParts = new List<string> { method.ToUpperInvariant(), pathAndQuery, bodyHash, timestamp, nonce };
        if (!string.IsNullOrEmpty(clientId)) canonicalParts.Add(clientId);
        string canonical = string.Join(((char)10).ToString(), canonicalParts);

        byte[] expected;
        using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(pairingSecret)))
            expected = Encoding.ASCII.GetBytes(Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical))));

        byte[] supplied = Encoding.ASCII.GetBytes(suppliedSignature);
        if (!CryptographicOperations.FixedTimeEquals(expected, supplied))
        {
            error = "signature-mismatch";
            return false;
        }

        lock (_sync)
        {
            foreach (string oldNonce in _recentNonces
                .Where(entry => entry.Value <= 0 || nowUnixMilliseconds - entry.Value > NonceLifetimeMilliseconds)
                .Select(entry => entry.Key).ToArray())
                _recentNonces.Remove(oldNonce);

            if (_recentNonces.ContainsKey(nonce))
            {
                error = "replayed-nonce";
                return false;
            }
            if (_recentNonces.Count >= MaximumRememberedNonces)
            {
                error = "replay-window-full";
                return false;
            }

            _recentNonces.Add(nonce, nowUnixMilliseconds);
            try { PersistReplayStore(); }
            catch
            {
                _recentNonces.Remove(nonce);
                error = "replay-store-unavailable";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private static Dictionary<string, long> LoadReplayStore(string path)
    {
        if (!File.Exists(path))
            return new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path))
                ?? new Dictionary<string, long>(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("The saved request replay store could not be read safely.", ex);
        }
    }

    private void PersistReplayStore()
    {
        string? directory = Path.GetDirectoryName(_replayStorePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temporary = _replayStorePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_recentNonces));
        File.Move(temporary, _replayStorePath, true);
    }

    private static bool IsBase64Url(string value)
        => value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
