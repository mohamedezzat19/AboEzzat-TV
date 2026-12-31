using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AboEzzatReceiver.Windows;

/// <summary>
/// Windows equivalent of Android's AboEzzatPairing store.
/// Pairing state is encrypted for the current Windows user with DPAPI.
/// </summary>
public sealed class ReceiverPairingStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const int MaximumClients = 24;
    private const int MaximumFailedAttempts = 5;
    private static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly Regex ClientIdPattern = new(
        "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[1-5][0-9a-fA-F]{3}-[89aAbB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly object _sync = new();
    private readonly string _statePath;
    private State _state;

    private sealed class State
    {
        public State() { }
        public string? PairingCodeHash { get; set; }
        public long PairingCodeExpiresAt { get; set; }
        public int FailedAttempts { get; set; }
        public string? LegacySecret { get; set; }
        public Dictionary<string, string> Clients { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public ReceiverPairingStore(string? storageDirectory = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Receiver pairing storage requires Windows DPAPI.");
        string directory = storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AboEzzatReceiver");
        Directory.CreateDirectory(directory);
        _statePath = Path.Combine(directory, "pairing-state.dpapi");
        _state = LoadState();
    }

    /// <summary>Creates an eight-digit, single-use code valid for five minutes.</summary>
    public string CreatePairingCode(DateTimeOffset? now = null)
    {
        lock (_sync)
        {
            string code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8");
            byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(code));
            _state.PairingCodeHash = Convert.ToBase64String(hash);
            _state.PairingCodeExpiresAt = (now ?? DateTimeOffset.UtcNow).Add(PairingCodeLifetime).ToUnixTimeMilliseconds();
            _state.FailedAttempts = 0;
            PersistState();
            CryptographicOperations.ZeroMemory(hash);
            return code;
        }
    }

    /// <summary>Consumes the one-time code and creates a per-installation 256-bit secret.</summary>
    public bool TryPair(string? suppliedCode, string? clientId, DateTimeOffset? now,
        out string secret, out string error)
    {
        secret = string.Empty;
        error = "pairing-code-invalid";
        if (suppliedCode is null || suppliedCode.Length != 8 || suppliedCode.Any(c => c is < '0' or > '9'))
        {
            error = "pairing-code-malformed";
            return false;
        }
        if (!string.IsNullOrEmpty(clientId) && !ClientIdPattern.IsMatch(clientId))
        {
            error = "client-id-invalid";
            return false;
        }

        lock (_sync)
        {
            long current = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
            bool expired = _state.PairingCodeExpiresAt <= current;
            bool locked = _state.FailedAttempts >= MaximumFailedAttempts;
            byte[] suppliedHash = SHA256.HashData(Encoding.ASCII.GetBytes(suppliedCode));
            byte[] expectedHash = Array.Empty<byte>();
            bool matches = false;
            try
            {
                if (!string.IsNullOrEmpty(_state.PairingCodeHash))
                {
                    expectedHash = Convert.FromBase64String(_state.PairingCodeHash);
                    matches = expectedHash.Length == suppliedHash.Length
                        && CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash);
                }
            }
            catch (FormatException) { matches = false; }
            finally
            {
                CryptographicOperations.ZeroMemory(suppliedHash);
                if (expectedHash.Length > 0) CryptographicOperations.ZeroMemory(expectedHash);
            }

            if (expired || locked || !matches)
            {
                if (!expired && !locked && !string.IsNullOrEmpty(_state.PairingCodeHash))
                {
                    _state.FailedAttempts++;
                    if (_state.FailedAttempts >= MaximumFailedAttempts)
                        ClearPairingCode();
                    PersistState();
                }
                else if (expired)
                {
                    ClearPairingCode();
                    PersistState();
                }
                error = locked ? "pairing-attempt-limit" : expired ? "pairing-code-expired" : "pairing-code-invalid";
                return false;
            }

            if (string.IsNullOrEmpty(clientId) && !string.IsNullOrEmpty(_state.LegacySecret))
            {
                State previous = CloneState(_state);
                secret = _state.LegacySecret;
                ClearPairingCode(resetAttempts: true);
                try { PersistState(); }
                catch
                {
                    _state = previous;
                    secret = string.Empty;
                    error = "pairing-state-unavailable";
                    return false;
                }
                error = string.Empty;
                return true;
            }

            if (!string.IsNullOrEmpty(clientId) && !_state.Clients.ContainsKey(clientId)
                && _state.Clients.Count >= MaximumClients)
            {
                error = "paired-client-limit";
                return false;
            }

            State previousState = CloneState(_state);
            byte[] secretBytes = RandomNumberGenerator.GetBytes(32);
            try { secret = ToBase64Url(secretBytes); }
            finally { CryptographicOperations.ZeroMemory(secretBytes); }

            if (string.IsNullOrEmpty(clientId))
                _state.LegacySecret = secret;
            else
                _state.Clients[clientId] = secret;

            ClearPairingCode(resetAttempts: true);
            try { PersistState(); }
            catch
            {
                _state = previousState;
                secret = string.Empty;
                error = "pairing-state-unavailable";
                return false;
            }

            error = string.Empty;
            return true;
        }
    }

    /// <summary>Gets a client-specific secret, falling back to the legacy shared key.</summary>
    public bool TryGetSecret(string? clientId, out string secret)
    {
        lock (_sync)
        {
            secret = string.Empty;
            if (!string.IsNullOrEmpty(clientId) && ClientIdPattern.IsMatch(clientId)
                && _state.Clients.TryGetValue(clientId, out string? clientSecret))
            {
                secret = clientSecret;
                return true;
            }
            if (!string.IsNullOrEmpty(_state.LegacySecret))
            {
                secret = _state.LegacySecret;
                return true;
            }
            return false;
        }
    }

    public bool RevokeClient(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId) || !ClientIdPattern.IsMatch(clientId))
            return false;
        lock (_sync)
        {
            if (!_state.Clients.Remove(clientId)) return false;
            PersistState();
            return true;
        }
    }

    public IReadOnlyList<string> GetPairedClientIds()
    {
        lock (_sync) return _state.Clients.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool HasLegacyPairing
    {
        get { lock (_sync) return !string.IsNullOrEmpty(_state.LegacySecret); }
    }

    private static State CloneState(State source) => new()
    {
        PairingCodeHash = source.PairingCodeHash,
        PairingCodeExpiresAt = source.PairingCodeExpiresAt,
        FailedAttempts = source.FailedAttempts,
        LegacySecret = source.LegacySecret,
        Clients = new Dictionary<string, string>(source.Clients, StringComparer.OrdinalIgnoreCase)
    };

    private void ClearPairingCode(bool resetAttempts = false)
    {
        _state.PairingCodeHash = null;
        _state.PairingCodeExpiresAt = 0;
        if (resetAttempts) _state.FailedAttempts = 0;
    }

    private State LoadState()
    {
        if (!File.Exists(_statePath)) return new State();
        byte[] protectedBytes = File.ReadAllBytes(_statePath);
        byte[] plainBytes = Array.Empty<byte>();
        try
        {
            plainBytes = TransformDpapi(protectedBytes, protect: false);
            State? loaded = JsonSerializer.Deserialize<State>(plainBytes);
            if (loaded is null || loaded.Clients is null || loaded.Clients.Count > MaximumClients
                || loaded.Clients.Any(x => !ClientIdPattern.IsMatch(x.Key) || !IsValidSecret(x.Value))
                || (loaded.LegacySecret is not null && !IsValidSecret(loaded.LegacySecret))
                || loaded.FailedAttempts < 0 || loaded.FailedAttempts > MaximumFailedAttempts)
                throw new InvalidDataException("Pairing state contains invalid data.");
            loaded.Clients = new Dictionary<string, string>(loaded.Clients, StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or FormatException)
        {
            throw new InvalidDataException("Saved pairing state is corrupt or cannot be decrypted; refusing to reset paired clients.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
            if (plainBytes.Length > 0) CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private void PersistState()
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(_state);
        byte[] encrypted = Array.Empty<byte>();
        string temporary = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            encrypted = TransformDpapi(plain, protect: true);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _statePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (encrypted.Length > 0) CryptographicOperations.ZeroMemory(encrypted);
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static bool IsValidSecret(string value)
        => value.Length == 43 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string ToBase64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] TransformDpapi(byte[] input, bool protect)
    {
        if (input.Length == 0) throw new CryptographicException("Cannot protect empty pairing state.");
        IntPtr inputMemory = Marshal.AllocHGlobal(input.Length);
        IntPtr outputMemory = IntPtr.Zero;
        int outputLength = 0;
        try
        {
            Marshal.Copy(input, 0, inputMemory, input.Length);
            var inputBlob = new DataBlob { Length = input.Length, Data = inputMemory };
            DataBlob outputBlob;
            bool success = protect
                ? CryptProtectData(ref inputBlob, "AboEzzat Receiver pairing state",
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob);
            if (!success) throw new CryptographicException(Marshal.GetLastWin32Error());
            outputMemory = outputBlob.Data;
            outputLength = outputBlob.Length;
            byte[] output = new byte[outputLength];
            Marshal.Copy(outputMemory, output, 0, outputLength);
            return output;
        }
        finally
        {
            try
            {
                Marshal.Copy(new byte[input.Length], 0, inputMemory, input.Length);
                if (outputMemory != IntPtr.Zero && outputLength > 0)
                    Marshal.Copy(new byte[outputLength], 0, outputMemory, outputLength);
            }
            finally
            {
                Marshal.FreeHGlobal(inputMemory);
                if (outputMemory != IntPtr.Zero) LocalFree(outputMemory);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public IntPtr Data; }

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
