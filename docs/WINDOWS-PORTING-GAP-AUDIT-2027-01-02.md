# Windows Receiver Porting Gap Audit

**Review date:** 2027-01-02  
**Repository reviewed:** `mohamedezzat19/AboEzzat-TV` (`main`)  
**Scope:** Windows project only. The Android Receiver and AboEzzat Cast repositories were not modified.

## Verified repository state

- The repository contains a WPF application targeting `.NET 8` / `net8.0-windows`.
- The project references LibVLCSharp.WPF, LibVLC for Windows, and WebView2.
- `MainWindow.xaml` already contains a video/image surface, playback overlay, seek and volume controls, subtitle action, repeat action, image slideshow controls, welcome artwork, connection/status card, history list, settings and browser entry points.
- The main window currently declares a normal startup state with an initial size of 1180×740 and minimum size of 900×600.
- The README still describes a much smaller prototype (stop/fullscreen and a basic status card). It is behind the current source and should be updated after behavior is verified.
- The README itself explicitly says the HTTP routes are test routes and that Android protocol parity and UDP discovery have not yet been confirmed.

## Gaps and next work

1. **Protocol parity is not yet proven.** Capture the exact HTTP request paths, methods, headers, payload formats, response codes, and UDP discovery packet format used by the Android Receiver/Cast pair. Reproduce these in Windows without changing either Android project.
2. **New-media replacement needs a deterministic lifecycle.** On every accepted new video request, cancel/retire the previous load, stop the current player, clear the old media source, assign a unique request generation, then open the new source. Ignore late callbacks from older generations. Verify with rapid A→B→C requests and with an old stream still buffering.
3. **Startup sizing is not adaptive yet by declaration.** Replace the hard-coded first-run size with a sensible work-area-aware default, preserve user-chosen bounds, clamp restored bounds to a connected monitor, and avoid starting maximized unless that is the Android-equivalent experience requested.
4. **UI parity needs a measured comparison.** Compare each Android screen/state against the Windows equivalent: welcome/idle, receiving, image, video, controls, settings, browser, history, subtitle search, fullscreen, errors and reconnect states. Match spacing, artwork crop, RTL behavior, focus/keyboard handling and responsive scaling.
5. **Feature parity needs an inventory.** Verify which Android capabilities are present and working in Windows, rather than inferring completeness from visible buttons. In particular test browser navigation, subtitle retrieval/display, download behavior, repeat, image slideshow, history persistence, volume/mute, seek, and keyboard shortcuts.
6. **Network and lifecycle hardening.** Test multiple network adapters, firewall prompts, port conflicts, malformed URLs, oversized requests, client disconnects, app shutdown during transfer, and repeated requests.
7. **Media compatibility.** Build a test matrix for direct MP4, common audio/video codecs, HLS, image formats, redirects, HTTPS, and unsupported streams. Record actual Windows playback results.
8. **Release validation.** Run restore/build on Windows with the .NET 8 SDK, then test on a clean Windows machine. No build or runtime test is claimed by this audit.

## Immediate implementation order

1. Inspect the Android Receiver source and extract the real protocol contract (read-only).
2. Trace the Windows request handler through the player-open/stop callbacks and implement generation-based replacement for new video requests.
3. Implement work-area-aware startup sizing and persist/restore window bounds.
4. Run the rapid A→B→C playback test and a Windows build; record logs and results.
5. Update README only after those checks pass.

## Guardrails

- Do not modify the Android Receiver repository.
- Do not modify AboEzzat Cast.
- Do not claim compatibility, successful playback, or a successful build without a reproducible test result.

## Protocol parity findings (read-only Android/Cast source review)

The Android Receiver source was inspected without changing it, and the AboEzzat Cast client was inspected read-only. This revealed a critical incompatibility that must be resolved before claiming Cast compatibility:

- Android Receiver accepts TLS-only connections on the control port. Its listener is created from a stable per-install P-256 EC certificate and supports TLS 1.2/1.3. Plain HTTP is rejected.
- Cast pins the complete DER certificate SHA-256 fingerprint (32 bytes, unpadded Base64URL) before it trusts the Receiver.
- Cast signs each control request with HMAC-SHA256. Headers are X-AboEzzat-Time, X-AboEzzat-Nonce, X-AboEzzat-Signature, and X-AboEzzat-Client.
- The canonical signed message is: uppercase HTTP method, newline, exact path-and-query, newline, Base64URL(SHA-256(request body)), newline, timestamp, newline, nonce, and newline, client UUID. The HMAC key is the per-paired-client secret.
- The Receiver enforces a ±90-second timestamp window, validates the client UUID, and persists nonce replay protection. The secret is protected by the Android Keystore on Android; Windows must use an appropriate Windows-protected secret store.
- Pairing is a TLS-protected POST /pair JSON request containing an eight-digit code, client_id, and cast_fingerprint. Pairing is the bootstrap exception to HMAC request signing; the Receiver returns a paired secret only after a valid pairing code.
- POST /play is JSON-only and supports url, audio, sourceUrl, mediaPin, maxVideoHeight, and an allow-listed headers object. It requires an authenticated signed request.
- POST /queue is a separate authenticated JSON endpoint; it supports replace/append modes and bounded lists. The current Windows implementation's /queue?url= shortcut is not the Android contract.
- GET status/ping commands exist, but authenticated control requests must follow the signed HTTPS rules. The status response includes extracting, attempt, status, mediaActive, mediaType, and mediaStateUpdatedAt.
- UDP discovery uses multicast group 239.255.42.99, port 37020, and payload ABOEZZAT_RECEIVER|<IPv4>|<port> every ~1200 ms. Windows currently sends the same payload, but the Android sender sets multicast TTL to 1.

### Consequence

The current Windows server is plain TCP/HTTP and does not yet implement certificate pinning, /pair, HMAC authentication, replay protection, or the authenticated /queue contract. Therefore the existing HTTP handler comments are not sufficient evidence of Android/Cast protocol parity. This is now the top priority ahead of cosmetic UI work.

### Revised next implementation sequence

1. Build a Windows TLS identity and TLS-only listener with a stable certificate and a published SHA-256 Base64URL fingerprint.
2. Implement /pair and the exact pairing payload/response contract; protect stored pairing secrets with Windows DPAPI or an equivalent OS-backed secret store.
3. Implement canonical HMAC signing verification, timestamp bounds, client UUID validation, and persistent nonce replay protection.
4. Replace the experimental queue query route with authenticated POST /queue, including bounded payload validation and append/replace behavior.
5. Align /play JSON parsing and its allowed headers/fields with Android, then run a real AboEzzat Cast pairing + playback test.
6. Keep Android and AboEzzat Cast repositories read-only throughout.

No Android or Cast source files were modified. No Windows build or real Cast pairing test is claimed by this source review.
