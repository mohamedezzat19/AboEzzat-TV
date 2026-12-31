# Windows Receiver TLS identity

The Windows Receiver branch stores one stable P-256 EC certificate per Windows user.

- Certificate subject: `CN=AboEzzat Receiver`.
- Certificate fingerprint: SHA-256 of the complete DER certificate, encoded as unpadded Base64URL (43 characters).
- Private-key storage: PKCS#12 bytes protected with Windows DPAPI using the current-user scope; while active, the certificate is imported into a temporary Windows user key container so Schannel can use it, and the key is released when the certificate is disposed.
- Storage location: `%LOCALAPPDATA%\AboEzzatReceiver\receiver-tls-identity.dpapi`.
- A missing identity is generated once. A damaged, expired, or undecryptable existing identity fails closed; it is not silently replaced because that would invalidate every paired Cast client's certificate pin.

## Important integration boundary

This class is only the identity and persistence primitive. It does not start an HTTPS listener, implement pairing, or authorize control requests. Do not advertise the Windows Receiver as compatible with current AboEzzat Cast until all of those layers are integrated and tested together.

The current Cast client pins the SHA-256 certificate fingerprint, uses TLS 1.2/1.3, and signs requests with HMAC-SHA256 over:

```text
METHOD
path-and-query
base64url(sha256(request-body))
unix-time-milliseconds
nonce
client-id
```

The client sends these headers: `X-AboEzzat-Time`, `X-AboEzzat-Nonce`, `X-AboEzzat-Signature`, and `X-AboEzzat-Client`. The Windows request parser must preserve the exact encoded path and query when validating the signature.

## Validation

The Windows test project verifies P-256 key material, fingerprint encoding, and stable certificate identity across reloads on Windows. A successful unit test does not establish end-to-end TLS or Cast compatibility.
## Local test command

On Windows with .NET 8 installed, run `dotnet run --project windows.Tests/AboEzzatReceiver.Windows.Tests.csproj --configuration Release`. The DPAPI persistence test intentionally skips on non-Windows hosts.


## HMAC authenticator implementation

`windows/ReceiverRequestAuthenticator.cs` now implements the Cast request-signing contract as a standalone security component. It is intentionally not wired into the legacy HTTP playback listener yet; the existing listener still accepts unauthenticated HTTP and must not be described as secure Cast transport.

The authenticator:
- Hashes the exact request body with SHA-256 and encodes it as unpadded Base64URL.
- Signs the newline-separated method, exact path-and-query, body hash, timestamp, nonce, and optional client ID using HMAC-SHA256 with the UTF-8 pairing secret.
- Uses fixed-time signature comparison and the Android 90-second clock-skew window.
- Rejects malformed HTTP methods, unsafe request targets, malformed Base64URL headers, invalid client UUIDs, and bodies over 1 MiB.
- Stores accepted nonces atomically and durably so replay attempts remain rejected after a process restart.
- Fails closed if the replay store is corrupt, full, or cannot be written.

The test suite exercises valid signatures, body/method/path/client tampering, malformed headers, time-window violations, replay rejection, restart persistence, nonce expiry, and the legacy no-client-ID canonical format.

## Remaining integration work

Before current AboEzzat Cast can connect, the Windows app still needs a TLS-only control listener on the expected port, a QR pairing screen and `POST /pair` handler, per-client secret persistence, exact raw-target preservation from the HTTP parser, authenticated `/play`, `/queue`, `/share/chunk`, and `/share/finish` routing, and end-to-end tests using a pinned certificate. Do not change the Android or Cast repositories to work around missing Windows support.


## TLS listener primitive

`TcpHttpListener` now supports an optional server certificate. When supplied, it accepts HTTPS using TLS 1.2 or TLS 1.3 through `SslStream`, keeps the raw origin-form request target for signature canonicalization, and writes responses over the encrypted stream. The default constructor remains plain HTTP for the existing legacy receiver path.

The HTTPS mode has an end-to-end local handshake test. It is not yet enabled by `MainWindow`; the app still starts its legacy HTTP listener. The next integration change must add the secure control listener without breaking the existing DLNA/browser compatibility path, then route pairing and signed endpoints only through HTTPS.
