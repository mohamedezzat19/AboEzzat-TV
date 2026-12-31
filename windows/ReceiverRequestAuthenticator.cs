using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AboEzzatReceiver.Windows;

/// <summary>
/// Verifies the current Android/Cast HMAC canonical request format.
/// Call only after TLS has authenticated the pinned receiver connection.
/// </summary>
public sealed class ReceiverRequestAuthenticator
{
    private const long AllowedClockSkewMs = 90_000;
    private const long NonceLifetimeMs = 120_000;
    private const int MaximumRememberedNonces = 4096;
    private const int MaximumBodyBytes = 1_048_576;
    private readonly object _sync = new();
    private readonly string _replayStorePath;
    private readonly Dictionary<string, long> _recentNonces;

    public ReceiverRequestAuthenticator(string replayStorePath)
    {
        if (string.IsNullOrWhiteSpace(replayStorePath))
            throw new ArgumentException("A replay-store path is required.", nameof(replayStorePath));
        _replayStorePath = Path.GetFullPath(replayStorePath);
        string? directory = Path.GetDirectoryName(_replayStorePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        _recentNonces = LoadReplayStore(_replayStorePath);
    }

    public bool TryValidate(
        string method, string pathAndQuery, ReadOnlySpan<byte> requestBody,
        string? timestamp, string? nonce, string? suppliedSignature,
        string? clientId, string? pairingSecret, long nowUnixMilliseconds,
        out string error)
    {
        error = "invalid-request";
        if (!IsHttpToken(method) || !IsSafeRequestTarget(pathAndQuery)
            || string.IsNullOrEmpty(pairingSecret) || pairingSecret.Length != 43
            || !IsBase64Url(pairingSecret))
        { error = "missing-or-invalid-authentication-data"; return false; }

        if (requestBody.Length > MaximumBodyBytes)
        { error = "request-body-too-large"; return false; }

        if (string.IsNullOrEmpty(timestamp) || timestamp.Length > 16
            || timestamp.Any(c => c is < '0' or > '9')
            || string.IsNullOrEmpty(nonce) || nonce.Length is < 16 or > 80
            || !IsBase64Url(nonce)
            || string.IsNullOrEmpty(suppliedSignature) || suppliedSignature.Length != 43
            || !IsBase64Url(suppliedSignature))
        { error = "invalid-authentication-headers"; return false; }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out long requestTime)
            || requestTime < 0
            || requestTime < nowUnixMilliseconds - AllowedClockSkewMs
            || requestTime > nowUnixMilliseconds + AllowedClockSkewMs)
        { error = "request-time-out-of-range"; return false; }

        if (!string.IsNullOrEmpty(clientId)
            && (!Guid.TryParseExact(clientId, "D", out _) || clientId.Length != 36))
        { error = "invalid-client-id"; return false; }

        string bodyHash = Base64Url(SHA256.HashData(requestBody));
        var canonicalParts = new List<string>
            { method.ToUpperInvariant(), pathAndQuery, bodyHash, timestamp, nonce };
        if (!string.IsNullOrEmpty(clientId)) canonicalParts.Add(clientId);
        string canonical = string.Join("\n", canonicalParts);
        byte[] expected;
        using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(pairingSecret)))
            expected = Encoding.ASCII.GetBytes(Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical))));
        byte[] supplied = Encoding.ASCII.GetBytes(suppliedSignature);
        if (!CryptographicOperations.FixedTimeEquals(expected, supplied))
        { error = "signature-mismatch"; return false; }

        lock (_sync)
        {
            PruneExpiredNonces(nowUnixMilliseconds);
            if (_recentNonces.ContainsKey(nonce))
            { error = "replayed-nonce"; return false; }
            if (_recentNonces.Count >= MaximumRememberedNonces)
            { error = "replay-window-full"; return false; }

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

    private void PruneExpiredNonces(long now)
    {
        foreach (string key in _recentNonces
            .Where(entry => entry.Value <= 0 || now - entry.Value > NonceLifetimeMs)
            .Select(entry => entry.Key).ToArray())
            _recentNonces.Remove(key);
    }

    private static Dictionary<string, long> LoadReplayStore(string path)
    {
        if (!File.Exists(path))
            return new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Replay store is empty.");
            if (loaded.Count > MaximumRememberedNonces
                || loaded.Any(entry => !IsBase64Url(entry.Key) || entry.Key.Length is < 16 or > 80 || entry.Value <= 0))
                throw new InvalidDataException("Replay store contains invalid entries.");
            return new Dictionary<string, long>(loaded, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidDataException("The saved request replay store could not be read safely; refusing requests.", ex);
        }
    }

    private void PersistReplayStore()
    {
        string temporary = _replayStorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(_recentNonces);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _replayStorePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static bool IsHttpToken(string value)
        => !string.IsNullOrEmpty(value) && value.Length <= 16
            && value.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    private static bool IsSafeRequestTarget(string value)
        => !string.IsNullOrEmpty(value) && value.Length <= 8192
            && value[0] == '/' && !value.StartsWith("//", StringComparison.Ordinal)
            && !value.Any(c => char.IsControl(c) || c == ' ');

    private static bool IsBase64Url(string value)
        => value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
