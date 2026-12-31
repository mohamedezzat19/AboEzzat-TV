# Windows Cast pairing and secure route policy

This phase adds two Windows-only primitives that mirror the Android Receiver Cast contract without changing the Android or Cast repositories.

## Pairing store

ReceiverPairingStore stores pairing state under the current Windows user's Local AppData directory. The complete state file is protected with DPAPI CurrentUser and replaced atomically.

- Generates a cryptographically random eight-digit pairing code.
- Stores only the SHA-256 hash of the code, never the code itself.
- Expires the code after five minutes and consumes it after a successful pairing.
- Applies a five-attempt lockout and persists the attempt count.
- Creates an independent 256-bit Base64URL secret for each Cast installation ID.
- Caps paired installations at 24 and supports revoking a single client.
- Retains a legacy shared secret path for older Cast clients without an installation ID.
- Uses fixed-time comparison for pairing-code hashes.
- Fails closed when the encrypted state is corrupt or cannot be decrypted; it does not silently erase paired clients.
- Uses atomic temp-file replacement and zeroes transient plaintext and DPAPI buffers.

## Secure route allow-list

ReceiverSecureRoutePolicy classifies the Android-compatible endpoint surface:

| Method | Route | Policy |
| --- | --- | --- |
| POST | /pair | Unauthenticated one-time pairing; JSON only; 1 KiB maximum |
| POST | /play | Authenticated command; 64 KiB maximum |
| POST | /queue | Authenticated command; 512 KiB maximum |
| POST | /share/chunk | Authenticated command; 64 KiB maximum |
| POST | /share/finish | Authenticated command; 64 KiB maximum |
| GET | /diagnostics/latest, /diagnostics/recent | Read-only diagnostics; no body |

The policy rejects URL-based pairing codes, unsupported methods/routes, absolute-form and network-path request targets, fragments, invalid content lengths, oversized bodies, and non-JSON pairing requests.

## Verification

The Windows test runner now includes:
- Pairing code shape, one-time consumption, expiry and five-attempt lockout.
- Per-client secret generation, persistence across reload, and revocation.
- Legacy-key fallback and the 24-client capacity boundary.
- Corrupt DPAPI state fail-closed behavior.
- Secure route allow-list, method restrictions, content-type checks and exact body-size boundaries.

## Integration status — intentionally not enabled yet

These are tested building blocks, not a claim that Windows Cast pairing is live. The WPF MainWindow still starts its legacy HTTP listener on port 8081. It does not yet create a pairing-code screen, expose a TLS /pair endpoint, persist/display client metadata, or route /play, /queue, /share/chunk, and /share/finish through HMAC verification. The next integration phase must coordinate the TLS endpoint and legacy HTTP/DLNA/browser compatibility before changing listener ports.

No files in AboEzzat-Receiver or AboEzzat-Cast were modified.