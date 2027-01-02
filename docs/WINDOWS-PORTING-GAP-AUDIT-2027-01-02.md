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
