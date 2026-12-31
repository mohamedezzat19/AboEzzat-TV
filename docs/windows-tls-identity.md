# Windows Receiver TLS identity

The Windows Receiver branch stores one stable P-256 EC certificate per Windows user.

- Certificate subject: `CN=AboEzzat Receiver`.
- Certificate fingerprint: SHA-256 of the complete DER certificate, encoded as unpadded Base64URL (43 characters).
- Private-key storage: PKCS#12 bytes protected with Windows DPAPI using the current-user scope.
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
