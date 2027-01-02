using System.IO;
using System.Net.Http;
using System.Windows.Controls;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;

namespace AboEzzatReceiver.Windows;

public partial class MainWindow : Window
{
    private const int ReceiverPort = 8081;
    private ReceiverTlsIdentity? _tlsIdentity;
    private ReceiverPairingStore? _pairingStore;
    private ReceiverRequestAuthenticator? _requestAuthenticator;
    private string _activePairingCode = string.Empty;
    private readonly DispatcherTimer _pairingRefreshTimer = new() { Interval = TimeSpan.FromMinutes(4) };
    private const int DiscoveryPort = 37020;
    private const string DiscoveryGroup = "239.255.42.99";
    private readonly VlcAudioPlayback AudioPlayer;
    private readonly MediaHeaderProxy _mediaHeaderProxy = new();
    private MediaHeaderProxy.Session? _videoProxySession;
    private MediaHeaderProxy.Session? _audioProxySession;
    private IReadOnlyDictionary<string, string>? _imagePlaylistHeaders;
    private TcpHttpListener? _listener;
    // TcpHttpListener parses accepted sockets concurrently. Parsed requests are serialized
    // here, and each context carries its original accept sequence to reject stale operations.
    private const int IncomingRequestQueueCapacity = 32;
    private readonly Channel<TcpHttpListenerContext> _incomingRequests = Channel.CreateBounded<TcpHttpListenerContext>(
        new BoundedChannelOptions(IncomingRequestQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private CancellationTokenSource? _serverCts;
    private bool _isFullscreen;
    private readonly PlaybackRequestGate _playbackRequestGate = new();
    private long _mediaRequestSequence;
    private long _latestMediaRequestSequence;
    private readonly object _mediaOperationSync = new();
    private readonly MediaRequestOrderGate _mediaOperationOrder = new();
    private sealed record IncomingQueueItem(long AcceptSequence, string VideoUrl, string? AudioUrl,
        IReadOnlyDictionary<string, string> Headers);
    private sealed record PendingIncomingQueueItem(long AcceptSequence, string VideoUrl);
    private const int MaxIncomingQueueItems = 100;
    private readonly List<IncomingQueueItem> _incomingQueue = new();
    private readonly List<PendingIncomingQueueItem> _pendingIncomingQueue = new();
    private int _incomingQueueIndex = -1;
    private int _incomingQueueItemCount;
    private long _incomingQueueSessionStartSequence;
    private long _incomingQueueSessionInvalidationSequence;
    private bool _incomingQueueSessionActive;
    private bool _hasProcessedMediaOperation;
    private WindowState _savedWindowState = WindowState.Normal;
    private readonly DispatcherTimer _imageSlideshowTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly List<Uri> _imagePlaylist = new();
    private int _imageIndex;
    private bool _imageSlideshowEnabled;

    private readonly DispatcherTimer _subtitleTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _controlsTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _controlsHideTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _isMuted;
    private readonly DispatcherTimer _resumeSaveTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<string, double> _resumePositions = new(StringComparer.OrdinalIgnoreCase);
    private string? _currentVideoUrl;
    private Uri? _currentSeparateAudioUri;
    private IReadOnlyDictionary<string, string>? _currentMediaHeaders;
    private bool _isPaused;
    private enum RepeatMode { Off, One, Playlist }
    private RepeatMode _repeatMode = RepeatMode.Off;
    private Uri? _pendingSeparateAudio;
    private IReadOnlyDictionary<string, string>? _pendingAudioHeaders;
    private bool _resumePromptHandled;
    private string ResumeFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AboEzzatTV", "resume-positions.json");
    private List<(TimeSpan Start, TimeSpan End, string Text)> _subtitleLines = new();
    private bool _isMediaExpanded;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResizeMode;
    private double _savedWidth, _savedHeight, _savedLeft, _savedTop;

    private sealed record HistoryEntry(string Title, string Url, DateTime PlayedAt);
    private sealed record WelcomePreferences(
        string Brand, string Greeting, string Hint,
        bool ShowBrand, bool ShowGreeting, bool ShowHint, bool ShowConnectionCard,
        string? BackgroundPath, string? PortraitPath, bool ShowPortrait, double PortraitSize);
    private WelcomePreferences _welcomePreferences = new(
        "ABO EZZAT • RECEIVER", "أهلاً بك يا أبو عزت", "في انتظار الرابط من جهازك",
        true, true, true, true, null, null, false, 172);
    private string WelcomePreferencesFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AboEzzatTV", "welcome-settings.json");

    private readonly List<HistoryEntry> _history = new();
    private int _historyNavigationIndex;
    private bool _navigatingHistory;
    private BrowserWindow? _browserWindow;
    private string HistoryFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AboEzzatTV", "playback-history.json");

    public MainWindow()
    {
        InitializeComponent();
        // Start in a comfortable window that fits the current work area.
        // Media playback can still switch to borderless fullscreen on demand.
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(1180, Math.Max(MinWidth, workArea.Width * 0.90));
        Height = Math.Min(740, Math.Max(MinHeight, workArea.Height * 0.90));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Normal;
        LoadWelcomePreferences();
        ApplyWelcomePreferences();
        AudioPlayer = new VlcAudioPlayback();
        VideoPlayer.OverlayContent = VideoOverlayLayer;
        LoadHistory();
        LoadResumePositions();
        RefreshHistoryList();
        IpText.Text = $"{GetLocalIPv4()}:{ReceiverPort}";
        Loaded += async (_, _) =>
        {
            await StartServerAsync();
            _ = LoadWelcomeAssetsAsync();
        };
        _subtitleTimer.Tick += (_, _) => UpdateSubtitleOverlay();
        _controlsTimer.Tick += (_, _) => UpdatePlaybackControls();
        _controlsHideTimer.Tick += (_, _) => HidePlaybackControlsIfNeeded();
        _resumeSaveTimer.Tick += (_, _) => SaveCurrentResumePosition();
        _imageSlideshowTimer.Tick += (_, _) => AdvanceImage(1);
        _pairingRefreshTimer.Tick += (_, _) => RefreshPairingCode();
        Closed += (_, _) => { SaveCurrentResumePosition(); SaveResumePositions(); StopServer(); StopAudioDeck(); AudioPlayer.Dispose(); VideoPlayer.Dispose(); _pairingRefreshTimer.Stop(); _tlsIdentity?.Dispose(); };
    }

    private const string AndroidWelcomeBackgroundUrl =
        "https://raw.githubusercontent.com/mohamedezzat19/AboEzzat-Receiver/main/app/src/main/res/drawable/welcome_background.png";
    private const string AndroidAppIconUrl =
        "https://raw.githubusercontent.com/mohamedezzat19/AboEzzat-Receiver/main/app/src/main/res/drawable/app_icon.png";

    // Download the original Android artwork once, then keep a local cache so the
    // Windows home screen still looks correct when the PC is offline.
    private async Task LoadWelcomeAssetsAsync()
    {
        try
        {
            var backgroundTask = LoadCachedImageAsync(AndroidWelcomeBackgroundUrl, "welcome_background.png");
            var iconTask = LoadCachedImageAsync(AndroidAppIconUrl, "app_icon.png");
            await Task.WhenAll(backgroundTask, iconTask);

            if (backgroundTask.Result is not null)
                WelcomeBackgroundImage.Source = backgroundTask.Result;
            if (iconTask.Result is not null)
                HomeBrandIconImage.Fill = new ImageBrush(iconTask.Result) { Stretch = Stretch.UniformToFill };
            ApplyWelcomeArtworkPreferences();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Welcome artwork load failed; using built-in fallback: {ex.Message}");
        }
    }

    private static async Task<BitmapImage?> LoadCachedImageAsync(string url, string fileName)
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AboEzzatTV", "assets");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, fileName);

        if (File.Exists(path))
        {
            try { return DecodeBitmap(path); }
            catch
            {
                try { File.Delete(path); } catch { }
            }
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AboEzzat-TV/1.0");
            byte[] bytes = await http.GetByteArrayAsync(url);
            if (bytes.Length < 1024) return null;
            await File.WriteAllBytesAsync(path, bytes);
            return DecodeBitmap(path);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not cache artwork {fileName}: {ex.Message}");
            return null;
        }
    }

    private static BitmapImage DecodeBitmap(string path)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static string GetLocalIPv4()
    {
        try
        {
            return Dns.GetHostEntry(Dns.GetHostName()).AddressList
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(a))?.ToString() ?? "IP غير معروف";
        }
        catch { return "IP غير معروف"; }
    }

    private async Task StartServerAsync()
    {
        try
        {
            _serverCts = new CancellationTokenSource();
            // Android Cast trusts the SHA-256 certificate fingerprint from the pairing QR.
            // Keep one DPAPI-protected identity for this Windows user so saved pins remain valid.
            _tlsIdentity = ReceiverTlsIdentity.LoadOrCreate();
            string stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AboEzzatReceiver");
            _pairingStore = new ReceiverPairingStore(stateDirectory);
            _requestAuthenticator = new ReceiverRequestAuthenticator(Path.Combine(stateDirectory, "request-replay.json"));
            _activePairingCode = _pairingStore.CreatePairingCode();
            UpdatePairingPresentation();
            _pairingRefreshTimer.Start();
            _listener = new TcpHttpListener(_tlsIdentity.Certificate);
            // The Cast endpoint is pinned HTTPS on the Android-compatible port 8081.
            _listener.Prefixes.Add($"https://+:{ReceiverPort}/");
            _listener.Start();
            ReceiverStatusText.Text = "● الاستقبال المشفر يعمل — جاهز للربط والاستقبال";
            ReceiverStatusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 222, 151));
            _ = Task.Run(() => ListenLoopAsync(_serverCts.Token));
            _ = Task.Run(() => ProcessIncomingRequestsAsync(_serverCts.Token));
            _ = Task.Run(() => DiscoveryLoopAsync(_serverCts.Token));
        }
        catch (Exception ex)
        {
            _pairingRefreshTimer.Stop();
            _listener?.Stop();
            ReceiverStatusText.Text = "● تعذّر تشغيل خدمة الاستقبال";
            ReceiverStatusText.Foreground = Brushes.OrangeRed;
            MessageBox.Show($"تعذّر تشغيل منفذ {ReceiverPort}. تأكد أن المنفذ غير مستخدم وأن جدار حماية Windows يسمح بالاتصال على الشبكة الخاصة.\n{ex.Message}",
                "AboEzzat Receiver", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RefreshPairingCode()
    {
        try
        {
            if (_pairingStore is null || _tlsIdentity is null) return;
            _activePairingCode = _pairingStore.CreatePairingCode();
            Dispatcher.Invoke(UpdatePairingPresentation);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not refresh receiver pairing code: {ex.Message}");
        }
    }

    private void UpdatePairingPresentation()
    {
        if (_tlsIdentity is null || string.IsNullOrWhiteSpace(_activePairingCode)) return;
        string host = GetLocalIPv4();
        string fingerprint = _tlsIdentity.Fingerprint;
        var payload = new
        {
            host,
            port = ReceiverPort,
            code = _activePairingCode,
            fingerprint,
            name = "AboEzzat Receiver"
        };
        byte[] png = new PngByteQRCode(new QRCodeGenerator().CreateQrCode(
            JsonSerializer.Serialize(payload), QRCodeGenerator.ECCLevel.M)).GetGraphic(7);
        var bitmap = new BitmapImage();
        using (var stream = new MemoryStream(png))
        {
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
        }
        PairingQrImage.Source = bitmap;
        PairingCodeText.Text = $"رمز الربط: {_activePairingCode}";
        PairingFingerprintText.Text = $"بصمة TLS: {fingerprint}";
        IpText.Text = $"{host}:{ReceiverPort}";
    }

    private async Task<bool> HandleSecureCastRequestAsync(TcpHttpListenerContext ctx)
    {
        var request = ctx.Request;
        string path = request.Url.AbsolutePath;
        if (!request.IsSecure)
        {
            await WriteReceiverResponseAsync(ctx, 426,
                "{\"error\":\"https-required\"}", "application/json; charset=utf-8");
            return true;
        }

        if (request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase)
            && path.Equals("/pair", StringComparison.Ordinal))
        {
            if (!ReceiverSecureRoutePolicy.TryClassify(request.HttpMethod, request.RawTarget,
                    request.ContentType, request.Body.Length, out var pairKind, out _, out var pairError)
                || pairKind != ReceiverSecureRouteKind.Pairing || request.RawTarget != "/pair")
            {
                await WriteReceiverResponseAsync(ctx, 400,
                    JsonSerializer.Serialize(new { error = pairError }), "application/json; charset=utf-8");
                return true;
            }
            try
            {
                using var json = JsonDocument.Parse(request.Body);
                var root = json.RootElement;
                string code = root.TryGetProperty("code", out var codeValue) ? codeValue.GetString() ?? "" : "";
                string pairClientId = root.TryGetProperty("client_id", out var idValue) ? idValue.GetString() ?? "" : "";
                string secret = string.Empty;
                string pairingError = "pairing-store-unavailable";
                bool paired = _pairingStore is not null
                    && _pairingStore.TryPair(code, pairClientId, DateTimeOffset.UtcNow, out secret, out pairingError);
                if (!paired)
                {
                    await WriteReceiverResponseAsync(ctx, 403,
                        JsonSerializer.Serialize(new { paired = false, error = pairingError }),
                        "application/json; charset=utf-8");
                    return true;
                }
                await WriteReceiverResponseAsync(ctx, 200,
                    JsonSerializer.Serialize(new { paired = true, secret }),
                    "application/json; charset=utf-8");
                RefreshPairingCode();
                return true;
            }
            catch (JsonException)
            {
                await WriteReceiverResponseAsync(ctx, 400,
                    "{\"paired\":false,\"error\":\"invalid-json\"}", "application/json; charset=utf-8");
                return true;
            }
        }

        if (!ReceiverSecureRoutePolicy.TryClassify(request.HttpMethod, request.RawTarget,
                request.ContentType, request.Body.Length, out _, out int maxBody, out string routeError)
            || request.Body.Length > maxBody)
        {
            await WriteReceiverResponseAsync(ctx, 404,
                JsonSerializer.Serialize(new { error = routeError }), "application/json; charset=utf-8");
            return true;
        }

        string? clientId = request.Headers.TryGetValue("X-AboEzzat-Client", out var id) ? id : null;
        string? secretValue = null;
        if (_pairingStore is null || !_pairingStore.TryGetSecret(clientId, out secretValue))
        {
            await WriteReceiverResponseAsync(ctx, 401,
                "{\"error\":\"pairing-required\"}", "application/json; charset=utf-8");
            return true;
        }
        string authError = "authenticator-unavailable";
        bool authenticated = _requestAuthenticator is not null
            && _requestAuthenticator.TryValidate(request.HttpMethod, request.RawTarget, request.Body.Span,
                request.Headers.TryGetValue("X-AboEzzat-Time", out var timestamp) ? timestamp : null,
                request.Headers.TryGetValue("X-AboEzzat-Nonce", out var nonce) ? nonce : null,
                request.Headers.TryGetValue("X-AboEzzat-Signature", out var signature) ? signature : null,
                clientId, secretValue, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out authError);
        if (!authenticated)
        {
            await WriteReceiverResponseAsync(ctx, 401,
                JsonSerializer.Serialize(new { error = authError }), "application/json; charset=utf-8");
            return true;
        }
        return false;
    }

    private async Task HandleQueueBatchRequestAsync(TcpHttpListenerContext ctx)
    {
        try
        {
            using var document = JsonDocument.Parse(ctx.Request.Body);
            var root = document.RootElement;
            string mode = root.TryGetProperty("mode", out var modeValue)
                ? (modeValue.GetString() ?? "replace").Trim().ToLowerInvariant() : "replace";
            if (mode is not ("replace" or "append")
                || !root.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() is < 1 or > MaxIncomingQueueItems)
            {
                await WriteReceiverResponseAsync(ctx, 400,
                    "{\"error\":\"invalid-queue-payload\"}", "application/json; charset=utf-8");
                return;
            }

            var parsedItems = new List<IncomingQueueItem>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("url", out var urlValue)
                    || urlValue.ValueKind != JsonValueKind.String
                    || !IsHttpUrl(urlValue.GetString()))
                {
                    await WriteReceiverResponseAsync(ctx, 400,
                        "{\"error\":\"invalid-queue-item\"}", "application/json; charset=utf-8");
                    return;
                }
                string url = urlValue.GetString()!;
                string? audio = item.TryGetProperty("audio", out var audioValue)
                    && audioValue.ValueKind == JsonValueKind.String ? audioValue.GetString() : null;
                if (!string.IsNullOrWhiteSpace(audio) && !IsHttpUrl(audio))
                {
                    await WriteReceiverResponseAsync(ctx, 400,
                        "{\"error\":\"invalid-queue-audio\"}", "application/json; charset=utf-8");
                    return;
                }
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (item.TryGetProperty("headers", out var headerObject)
                    && headerObject.ValueKind == JsonValueKind.Object)
                {
                    foreach (var header in headerObject.EnumerateObject())
                    {
                        if (header.Value.ValueKind != JsonValueKind.String) continue;
                        string value = header.Value.GetString() ?? string.Empty;
                        if (header.Name.Length is > 0 and <= 128 && value.Length <= 8192
                            && !value.Contains('\r') && !value.Contains('\n'))
                            headers[header.Name] = value;
                    }
                }
                parsedItems.Add(new IncomingQueueItem(ctx.AcceptSequence, url, audio, headers));
            }

            bool accepted = false;
            Dispatcher.Invoke(() =>
            {
                lock (_mediaOperationSync)
                {
                    if (mode == "append")
                    {
                        if (!_incomingQueueSessionActive
                            || _incomingQueue.Count + parsedItems.Count > MaxIncomingQueueItems)
                            return;
                        _incomingQueue.AddRange(parsedItems);
                        _incomingQueueItemCount = _incomingQueue.Count;
                        accepted = true;
                        return;
                    }

                    if (!_mediaOperationOrder.TryAdvance(ctx.AcceptSequence)) return;
                    _hasProcessedMediaOperation = true;
                    _incomingQueueSessionActive = true;
                    _incomingQueueSessionStartSequence = ctx.AcceptSequence;
                    _incomingQueueSessionInvalidationSequence = Math.Max(
                        _incomingQueueSessionInvalidationSequence, ctx.AcceptSequence - 1);
                    _pendingIncomingQueue.Clear();
                    _incomingQueue.Clear();
                    _incomingQueue.AddRange(parsedItems);
                    _incomingQueueIndex = 0;
                    _incomingQueueItemCount = parsedItems.Count;
                    accepted = true;
                }

                if (accepted)
                {
                    _playbackRequestGate.Invalidate();
                    var first = parsedItems[0];
                    ReceiveMedia(first.VideoUrl, first.AudioUrl, first.Headers);
                }
            });

            await WriteReceiverResponseAsync(ctx, accepted ? 200 : 409,
                accepted ? "{\"accepted\":true}" : "{\"error\":\"queue-session-unavailable\"}",
                "application/json; charset=utf-8");
        }
        catch (JsonException)
        {
            await WriteReceiverResponseAsync(ctx, 400,
                "{\"error\":\"invalid-json\"}", "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Queue batch rejected: {ex}");
            await WriteReceiverResponseAsync(ctx, 400,
                "{\"error\":\"queue-processing-failed\"}", "application/json; charset=utf-8");
        }
    }

    private static async Task WriteReceiverResponseAsync(TcpHttpListenerContext ctx, int status,
        string body, string contentType)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private async Task ListenLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener?.IsListening == true)
        {
            TcpHttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || _listener?.IsListening != true) break;
                // A malformed/disconnected client must not permanently stop the receiver.
                System.Diagnostics.Debug.WriteLine($"HTTP accept error; receiver remains active: {ex.Message}");
                continue;
            }

            try
            {
                // Apply backpressure instead of allowing parsed HTTP contexts to grow
                // without bound while the serialized request handler is busy.
                await _incomingRequests.Writer.WriteAsync(ctx, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { ctx.Response.Close(); } catch { }
                break;
            }
            catch (ChannelClosedException)
            {
                try { ctx.Response.Close(); } catch { }
                break;
            }
        }
        _incomingRequests.Writer.TryComplete();
    }

    private async Task ProcessIncomingRequestsAsync(CancellationToken token)
    {
        try
        {
            // Parsing may finish out of order. Handle each completed request serially;
            // AcceptSequence keeps media and stop/history operations in original socket order.
            await foreach (var ctx in _incomingRequests.Reader.ReadAllAsync(token))
                await HandleHttpRequestAsync(ctx);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            // Requests still buffered during shutdown must release their sockets.
            while (_incomingRequests.Reader.TryRead(out var pending))
            {
                try { pending.Response.Close(); } catch { }
            }
        }
    }

    // Compatible with Android Receiver's HTTP contract:
    // POST /play {"url":"...","audio":"...","headers":{...}}
    // GET /?url=... or /?video=...&audio=...; command=ping/status.
    private async Task HandleHttpRequestAsync(TcpHttpListenerContext ctx)
    {
        string? mediaUrl = null, audioUrl = null, command = null, queuedMediaUrl = null;
        List<string> imageUrls = new();
        var mediaHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (await HandleSecureCastRequestAsync(ctx)) return;
            var request = ctx.Request;
            if (request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase)
                && request.Url.AbsolutePath.Equals("/queue", StringComparison.Ordinal))
            {
                await HandleQueueBatchRequestAsync(ctx);
                return;
            }
            if (request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase)
                && request.Url?.AbsolutePath.Equals("/play", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
                var body = await reader.ReadToEndAsync();
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                if (root.TryGetProperty("url", out var u)) mediaUrl = u.GetString();
                if (root.TryGetProperty("audio", out var a)) audioUrl = a.GetString();
                if (root.TryGetProperty("command", out var jsonCommand))
                    command = jsonCommand.GetString()?.Trim().ToLowerInvariant();
                if (root.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object)
                {
                    foreach (var header in h.EnumerateObject())
                    {
                        if (header.Value.ValueKind != JsonValueKind.String) continue;
                        var headerValue = header.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(headerValue) && !headerValue.Contains('\r') && !headerValue.Contains('\n'))
                            mediaHeaders[header.Name] = headerValue;
                    }
                }
                if (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                    imageUrls.AddRange(images.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .Where(IsHttpUrl));
            }
            else
            {
                var q = request.QueryString;
                queuedMediaUrl = q["queue"];
                mediaUrl = q["url"] ?? q["video"];
                audioUrl = q["audio"];
                command = q["command"]?.Trim().ToLowerInvariant();
                string? imagesQuery = q["images"];
                if (!string.IsNullOrWhiteSpace(imagesQuery))
                    imageUrls.AddRange(imagesQuery.Split('|').Where(IsHttpUrl));
            }

            bool valid = (string.IsNullOrWhiteSpace(mediaUrl) || IsHttpUrl(mediaUrl))
                && (string.IsNullOrWhiteSpace(audioUrl) || IsHttpUrl(audioUrl));
            bool imagesValid = imageUrls.All(IsHttpUrl);
            bool isStatusCommand = command is "ping" or "status";
            bool isRemoteCommand = IsSupportedRemoteCommand(command);
            bool hasCommand = !string.IsNullOrWhiteSpace(command);
            bool isQueueRequest = !string.IsNullOrWhiteSpace(queuedMediaUrl);
            bool queueValid = !isQueueRequest || (IsHttpUrl(queuedMediaUrl)
                && Uri.TryCreate(queuedMediaUrl, UriKind.Absolute, out var queuedUri)
                && !IsImageUrl(queuedUri));
            bool appendQueueNow = false;
            bool queueAccepted = isQueueRequest && !hasCommand && queueValid
                && TryAcceptIncomingQueueRequest(ctx.AcceptSequence, queuedMediaUrl!, out appendQueueNow);
            bool accepted = isStatusCommand || isRemoteCommand || queueAccepted
                || (!isQueueRequest && !hasCommand && valid && imagesValid
                    && (!string.IsNullOrWhiteSpace(mediaUrl) || !string.IsNullOrWhiteSpace(audioUrl) || imageUrls.Count > 0));

            string responseText = accepted ? "OK" : "Invalid or unsupported request";
            string contentType = "text/plain; charset=utf-8";
            if (command == "status")
            {
                bool videoActive = VideoPlayer.Source is not null
                    && VideoPlayer.Visibility == Visibility.Visible && !_isPaused;
                bool imageActive = ReceivedImage.Source is not null
                    && ReceivedImage.Visibility == Visibility.Visible;
                bool mediaActive = videoActive || imageActive;
                string mediaType = imageActive ? "image" : videoActive ? "video" : "none";
                long stateUpdatedAt = mediaActive ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : 0;
                responseText = JsonSerializer.Serialize(new
                {
                    extracting = false, attempt = 0, status = "ready",
                    message = "Windows Receiver ready", mediaActive, mediaType,
                    mediaStateUpdatedAt = stateUpdatedAt
                });
                contentType = "application/json; charset=utf-8";
            }

            ctx.Response.StatusCode = accepted ? 200 : 400;
            ctx.Response.ContentType = contentType;
            var responseBytes = Encoding.UTF8.GetBytes(responseText);
            ctx.Response.ContentLength64 = responseBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(responseBytes);
            // The custom TCP listener transmits the buffered response on Close().
            // Acknowledge Cast before any optional CDN image probe so the sender does not time out.
            ctx.Response.Close();

            if (command is "ping" or "status") return;
            if (isRemoteCommand)
            {
                long? acceptedOperationSequence = null;
                // These commands replace or cancel the current media operation. Ignore
                // a delayed parse if a newer media/stop operation was accepted meanwhile.
                if (command is "stop" or "prev" or "previous" or "next")
                {
                    if (!TryBeginIncomingInvalidatingCommand(ctx.AcceptSequence, command!)) return;
                    acceptedOperationSequence = ctx.AcceptSequence;
                }

                Dispatcher.Invoke(() =>
                {
                    if (acceptedOperationSequence.HasValue
                        && !IsCurrentMediaOperation(acceptedOperationSequence.Value))
                        return;
                    HandleRemoteCommand(command!, acceptedOperationSequence);
                });
                return;
            }
            if (isQueueRequest)
            {
                if (queueAccepted && appendQueueNow)
                    Dispatcher.Invoke(() => AppendIncomingQueueItem(ctx.AcceptSequence, queuedMediaUrl!));
                return;
            }
            if (accepted && !isQueueRequest && (!string.IsNullOrWhiteSpace(mediaUrl)
                || !string.IsNullOrWhiteSpace(audioUrl) || imageUrls.Count > 0))
            {
                var video = mediaUrl;
                var audio = audioUrl;
                var images = imageUrls.ToArray();
                bool startsQueueSession = images.Length == 0
                    && !string.IsNullOrWhiteSpace(video) && IsHttpUrl(video)
                    && Uri.TryCreate(video, UriKind.Absolute, out var firstQueueUri)
                    && !IsImageUrl(firstQueueUri);
                if (!TryBeginIncomingMediaRequest(ctx.AcceptSequence, startsQueueSession, out long requestSequence))
                    return;
                if (!string.IsNullOrWhiteSpace(video) || images.Length > 0)
                {
                    // Invalidate an older PlayVideo continuation immediately after accepting
                    // this request. Do this BEFORE waiting for the UI dispatcher; otherwise
                    // the old 150 ms handoff can resume in the gap and re-attach the old source.
                    _playbackRequestGate.Invalidate();
                }
                Dispatcher.Invoke(() => ResetIncomingQueueSession(
                    ctx.AcceptSequence, video, audio, mediaHeaders, startsQueueSession));
                // Do optional CDN image detection away from the FIFO HTTP parser.
                // A newer Cast request can now pass an older slow HEAD probe.
                _ = DispatchIncomingMediaAsync(requestSequence, video, audio, images, mediaHeaders);
            }
        }
        catch (Exception ex)
        {
            try
            {
                ctx.Response.StatusCode = 400;
                var bytes = Encoding.UTF8.GetBytes("Invalid request");
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
            }
            catch { }
            System.Diagnostics.Debug.WriteLine($"Receiver request error: {ex}");
        }
        finally { try { ctx.Response.Close(); } catch { } }
    }

    private static bool RequiresHeaderProxy(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0) return false;
        return headers.Keys.Any(name =>
            !name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("Referer", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetRequestHeader(
        IReadOnlyDictionary<string, string>? headers, string name, out string value)
    {
        if (headers is not null)
        {
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    value = pair.Value;
                    return true;
                }
            }
        }
        value = string.Empty;
        return false;
    }

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private bool TryBeginIncomingMediaRequest(long acceptedSequence, bool startsQueueSession, out long requestSequence)
    {
        lock (_mediaOperationSync)
        {
            if (!_mediaOperationOrder.TryAdvance(acceptedSequence))
            {
                requestSequence = 0;
                return false;
            }

            _hasProcessedMediaOperation = true;
            _incomingQueueSessionActive = startsQueueSession;
            _incomingQueueSessionStartSequence = acceptedSequence;
            _incomingQueueSessionInvalidationSequence = acceptedSequence;
            if (!startsQueueSession)
            {
                _pendingIncomingQueue.Clear();
                _incomingQueueItemCount = 0;
            }
            requestSequence = Interlocked.Increment(ref _mediaRequestSequence);
            Interlocked.Exchange(ref _latestMediaRequestSequence, requestSequence);
            return true;
        }
    }

    // Queue clients can finish parsing before the first /play request. Buffer those
    // items until the first media request establishes a session, then sort by accept order.
    private bool TryAcceptIncomingQueueRequest(long acceptedSequence, string videoUrl, out bool appendNow)
    {
        lock (_mediaOperationSync)
        {
            appendNow = false;
            if (_incomingQueueSessionActive)
            {
                if (acceptedSequence <= _incomingQueueSessionStartSequence
                    || acceptedSequence <= _incomingQueueSessionInvalidationSequence
                    || _incomingQueueItemCount >= MaxIncomingQueueItems)
                    return false;
                _incomingQueueItemCount++;
                appendNow = true;
                return true;
            }

            if (acceptedSequence <= _mediaOperationOrder.LatestSequence
                || _hasProcessedMediaOperation
                || _pendingIncomingQueue.Count >= MaxIncomingQueueItems - 1)
                return false;

            _pendingIncomingQueue.Add(new PendingIncomingQueueItem(acceptedSequence, videoUrl));
            _incomingQueueItemCount++;
            return true;
        }
    }

    private void ResetIncomingQueueSession(
        long acceptedSequence, string? videoUrl, string? audioUrl,
        IReadOnlyDictionary<string, string> headers, bool startsQueueSession)
    {
        List<PendingIncomingQueueItem> pending;
        lock (_mediaOperationSync)
        {
            if (!_mediaOperationOrder.IsCurrent(acceptedSequence)
                || _incomingQueueSessionActive != startsQueueSession)
                return;

            _incomingQueue.Clear();
            _incomingQueueIndex = -1;
            if (!startsQueueSession || string.IsNullOrWhiteSpace(videoUrl))
            {
                _pendingIncomingQueue.Clear();
                _incomingQueueItemCount = 0;
                return;
            }

            pending = _pendingIncomingQueue
                .Where(x => x.AcceptSequence > acceptedSequence)
                .OrderBy(x => x.AcceptSequence)
                .ToList();
            _pendingIncomingQueue.Clear();
            _incomingQueueItemCount = 1 + pending.Count;
        }

        var headerCopy = headers.ToDictionary(
            x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        _incomingQueue.Add(new IncomingQueueItem(acceptedSequence, videoUrl, audioUrl, headerCopy));
        foreach (var item in pending)
            _incomingQueue.Add(new IncomingQueueItem(
                item.AcceptSequence, item.VideoUrl, null,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
        _incomingQueueIndex = 0;
    }

    private void AppendIncomingQueueItem(long acceptedSequence, string videoUrl)
    {
        lock (_mediaOperationSync)
        {
            if (!_incomingQueueSessionActive
                || acceptedSequence <= _incomingQueueSessionStartSequence
                || acceptedSequence <= _incomingQueueSessionInvalidationSequence)
                return;
        }

        var item = new IncomingQueueItem(
            acceptedSequence, videoUrl, null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        int insertAt = _incomingQueue.FindIndex(x => x.AcceptSequence > acceptedSequence);
        if (insertAt < 0)
            _incomingQueue.Add(item);
        else
        {
            _incomingQueue.Insert(insertAt, item);
            if (_incomingQueueIndex >= insertAt) _incomingQueueIndex++;
        }
    }

    private void ClearIncomingQueueSession()
    {
        lock (_mediaOperationSync)
        {
            _incomingQueueSessionActive = false;
            _hasProcessedMediaOperation = true;
            _incomingQueueSessionInvalidationSequence = Math.Max(
                _incomingQueueSessionInvalidationSequence, _listener?.LastAcceptedSequence ?? 0);
            _incomingQueueItemCount = 0;
            _pendingIncomingQueue.Clear();
        }
        _incomingQueue.Clear();
        _incomingQueueIndex = -1;
    }

    private bool PlayIncomingQueueRelative(int direction)
    {
        if (!_incomingQueueSessionActive || _incomingQueueIndex < 0)
            return false;
        return PlayIncomingQueueAt(_incomingQueueIndex + direction);
    }

    private bool PlayIncomingQueueAt(int target)
    {
        if (!_incomingQueueSessionActive || target < 0 || target >= _incomingQueue.Count)
            return false;

        _incomingQueueIndex = target;
        var item = _incomingQueue[target];
        ReceiveMedia(item.VideoUrl, item.AudioUrl, item.Headers);
        return true;
    }

    private bool ReplayCurrentVideo()
    {
        if (_incomingQueueSessionActive && _incomingQueueIndex >= 0
            && _incomingQueueIndex < _incomingQueue.Count)
        {
            var item = _incomingQueue[_incomingQueueIndex];
            ReceiveMedia(item.VideoUrl, item.AudioUrl, item.Headers);
            return true;
        }

        if (!IsHttpUrl(_currentVideoUrl)) return false;
        ReceiveMedia(_currentVideoUrl, _currentSeparateAudioUri?.AbsoluteUri, _currentMediaHeaders);
        return true;
    }

    private bool TryBeginIncomingInvalidatingCommand(long acceptedSequence, string command)
    {
        lock (_mediaOperationSync)
        {
            if (!_mediaOperationOrder.TryAdvance(acceptedSequence))
                return false;

            _hasProcessedMediaOperation = true;
            if (command is not ("prev" or "previous" or "next") || !_incomingQueueSessionActive)
            {
                _incomingQueueSessionActive = false;
                _incomingQueueSessionInvalidationSequence = acceptedSequence;
                _incomingQueueItemCount = 0;
                _pendingIncomingQueue.Clear();
            }
            long sequence = Interlocked.Increment(ref _mediaRequestSequence);
            Interlocked.Exchange(ref _latestMediaRequestSequence, sequence);
            return true;
        }
    }

    private bool IsCurrentMediaOperation(long acceptedSequence)
    {
        lock (_mediaOperationSync)
            return _mediaOperationOrder.IsCurrent(acceptedSequence);
    }

    private void InvalidatePendingMediaRequests()
    {
        ClearIncomingQueueSession();
        lock (_mediaOperationSync)
        {
            // A local Stop/Home action cancels every request accepted before the click,
            // while requests accepted afterward remain eligible to play.
            long acceptedSequence = _listener?.LastAcceptedSequence ?? 0;
            _mediaOperationOrder.AdvanceTo(acceptedSequence);
            _incomingQueueSessionActive = false;
            _hasProcessedMediaOperation = true;
            _incomingQueueSessionInvalidationSequence = acceptedSequence;
            _incomingQueueItemCount = 0;
            _pendingIncomingQueue.Clear();

            long sequence = Interlocked.Increment(ref _mediaRequestSequence);
            Interlocked.Exchange(ref _latestMediaRequestSequence, sequence);
        }
    }

    private async Task DispatchIncomingMediaAsync(
        long requestSequence, string? video, string? audio, string[] images,
        IReadOnlyDictionary<string, string> headers)
    {
        try
        {
            if (requestSequence != Interlocked.Read(ref _latestMediaRequestSequence)) return;

            if (images.Length == 0 && !string.IsNullOrWhiteSpace(video)
                && ShouldProbeRemoteImage(video) && await IsRemoteImageAsync(video, headers))
                images = new[] { video };

            if (requestSequence != Interlocked.Read(ref _latestMediaRequestSequence)) return;

            await Dispatcher.InvokeAsync(() =>
            {
                // Recheck on the UI thread: a newer request may have arrived
                // after the network probe completed but before this callback ran.
                if (requestSequence != Interlocked.Read(ref _latestMediaRequestSequence)) return;
                if (images.Length > 0) StartImagePlaylist(images, headers);
                else ReceiveMedia(video, audio, headers);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Media dispatch {requestSequence} failed: {ex}");
        }
    }

    private static bool IsSupportedRemoteCommand(string? command) => command is
        "stop" or "play_pause" or "rw" or "ff" or "prev" or "previous" or "next"
        or "volume_up" or "volume_down" or "mute";

    private void HandleRemoteCommand(string command, long? acceptedOperationSequence = null)
    {
        switch (command)
        {
            case "stop":
                ShowHome(acceptedOperationSequence);
                break;
            case "play_pause":
                PlayPause_Click(this, new RoutedEventArgs());
                break;
            case "rw":
                if (VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible)
                    Back10_Click(this, new RoutedEventArgs());
                else if (AudioPlayer.HasSource)
                    AudioPlayer.Seek(TimeSpan.FromSeconds(Math.Max(0, AudioPlayer.Position.TotalSeconds - 10)));
                break;
            case "ff":
                if (VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible)
                    Forward10_Click(this, new RoutedEventArgs());
                else if (AudioPlayer.HasSource)
                    AudioPlayer.Seek(AudioPlayer.Position + TimeSpan.FromSeconds(10));
                break;
            case "prev":
            case "previous": // Keep the descriptive alias for older/custom senders.
                if (_imagePlaylist.Count > 0) AdvanceImage(-1);
                else if (!PlayIncomingQueueRelative(-1)) NavigateHistory(1, acceptedOperationSequence);
                break;
            case "next":
                if (_imagePlaylist.Count > 0) AdvanceImage(1);
                else if (!PlayIncomingQueueRelative(1)) NavigateHistory(-1, acceptedOperationSequence);
                break;
            case "volume_up":
                VolumeSlider.Value = Math.Min(1, VolumeSlider.Value + 0.05);
                break;
            case "volume_down":
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 0.05);
                break;
            case "mute":
                Mute_Click(this, new RoutedEventArgs());
                break;
        }
    }

    private void NavigateHistory(int direction, long? acceptedOperationSequence = null)
    {
        if (_history.Count == 0) return;
        int target = _historyNavigationIndex + direction;
        if (target < 0 || target >= _history.Count) return;
        ClearIncomingQueueSession();
        _historyNavigationIndex = target;
        _navigatingHistory = true;
        if (!acceptedOperationSequence.HasValue)
            InvalidatePendingMediaRequests();
        ReceiveMedia(_history[target].Url, null);
    }

    private static bool ShouldProbeRemoteImage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || IsImageUrl(uri)) return false;
        string extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        string[] knownMediaExtensions =
        {
            ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv",
            ".m3u8", ".mpd", ".ts", ".m4s", ".mp3", ".m4a", ".aac", ".ogg",
            ".opus", ".wav", ".flac"
        };
        return !knownMediaExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<bool> IsRemoteImageAsync(
        string url, IReadOnlyDictionary<string, string>? headers = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var sourceUri) || !IsHttpUrl(url))
            return false;
        try
        {
            using var proxySession = RequiresHeaderProxy(headers)
                ? _mediaHeaderProxy.CreateSession(sourceUri, headers) : null;
            Uri probeUri = proxySession?.GetProxyUri(sourceUri) ?? sourceUri;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var request = new HttpRequestMessage(HttpMethod.Head, probeUri);
            if (proxySession is null)
            {
                request.Headers.TryAddWithoutValidation("User-Agent",
                    TryGetRequestHeader(headers, "User-Agent", out var userAgent)
                        ? userAgent : "AboEzzat-TV/1.0");
                request.Headers.TryAddWithoutValidation("Accept",
                    TryGetRequestHeader(headers, "Accept", out var accept) ? accept : "*/*");
                if (TryGetRequestHeader(headers, "Referer", out var referer))
                    request.Headers.TryAddWithoutValidation("Referer", referer);
            }
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            return response.IsSuccessStatusCode
                && response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch { return false; }
    }

    private void ReceiveMedia(string? videoUrl, string? audioUrl, IReadOnlyDictionary<string, string>? headers = null)
    {
        if (!string.IsNullOrWhiteSpace(videoUrl) && IsHttpUrl(videoUrl) && !IsImageUrl(new Uri(videoUrl))) AddHistory(videoUrl);
        // Cast may send video and audio as two independent URLs.
        if (!string.IsNullOrWhiteSpace(videoUrl) && IsHttpUrl(videoUrl)
            && Uri.TryCreate(videoUrl, UriKind.Absolute, out var videoUri))
        {
            if (IsImageUrl(videoUri))
            {
                _imageSlideshowTimer.Stop();
                _imagePlaylist.Clear();
                _imageIndex = 0;
                _imageSlideshowEnabled = false;
                StopAudioDeck();
                ShowImage(videoUri, headers);
                UpdateImageControls();
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(audioUrl) && IsHttpUrl(audioUrl)
                    && Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioUri))
                    PlayVideo(videoUri, headers, audioUri);
                else
                {
                    StopAudioDeck();
                    PlayVideo(videoUri, headers);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(audioUrl) && IsHttpUrl(audioUrl)
            && Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioOnlyUri))
        {
            // Cast can deliver the audio companion after the video request.
            if (!string.IsNullOrWhiteSpace(_currentVideoUrl) && VideoPlayer.Visibility == Visibility.Visible)
            {
                _pendingSeparateAudio = audioOnlyUri;
                _pendingAudioHeaders = headers;
                _currentSeparateAudioUri = audioOnlyUri;
                if (_resumePromptHandled && VideoPlayer.Source != null)
                {
                    _pendingSeparateAudio = null;
                    _pendingAudioHeaders = null;
                    PlaySeparateAudio(audioOnlyUri, headers, VideoPlayer.Position);
                }
            }
            else PlayAudioOnly(audioOnlyUri, headers);
        }
    }

    private void AddHistory(string url)
    {
        if (_navigatingHistory)
        {
            _navigatingHistory = false;
            return;
        }
        string title = GuessSubtitleTitle(new Uri(url));
        if (string.IsNullOrWhiteSpace(title)) title = url;
        _history.RemoveAll(x => string.Equals(x.Url, url, StringComparison.OrdinalIgnoreCase));
        _history.Insert(0, new HistoryEntry(title, url, DateTime.Now));
        _historyNavigationIndex = 0;
        if (_history.Count > 50) _history.RemoveRange(50, _history.Count - 50);
        SaveHistory();
        RefreshHistoryList();
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryFile)) return;
            var loaded = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(HistoryFile));
            if (loaded != null) _history.AddRange(loaded.Take(50));
        }
        catch { _history.Clear(); }
    }

    private void SaveHistory()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile)!);
            File.WriteAllText(HistoryFile, JsonSerializer.Serialize(_history));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Save history failed: {ex.Message}"); }
    }

    private void RefreshHistoryList()
    {
        if (HistoryList == null) return;
        HistoryList.ItemsSource = null;
        HistoryList.ItemsSource = _history.Select(x => $"{x.Title}  •  {x.PlayedAt:MM/dd HH:mm}").ToList();
    }

    private void HistoryToggle_Click(object sender, RoutedEventArgs e)
    {
        bool showHistory = HistoryList.Visibility != Visibility.Visible;
        HistoryList.Visibility = showHistory ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Height = showHistory ? 190 : 0;
        HistoryToggleButton.Content = showHistory ? "إخفاء سجل المشاهدة" : "سجل المشاهدة";
        if (showHistory) RefreshHistoryList();
    }

    private void HistoryList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        int index = HistoryList.SelectedIndex;
        if (index < 0 || index >= _history.Count) return;
        string url = _history[index].Url;
        HistoryList.SelectedIndex = -1;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsHttpUrl(url))
        {
            InvalidatePendingMediaRequests();
            ReceiveMedia(url, null);
        }
    }

    private void PlaySeparateAudio(Uri uri, IReadOnlyDictionary<string, string>? headers = null, TimeSpan startAt = default)
    {
        AudioPlayer.Stop();
        AudioPlayer.Source = null;
        _audioProxySession?.Dispose();
        _audioProxySession = null;

        Uri playbackUri = uri;
        if (RequiresHeaderProxy(headers))
        {
            try
            {
                // Keep cookies scoped to the original video origin for companion audio.
                Uri headerOrigin = Uri.TryCreate(_currentVideoUrl, UriKind.Absolute, out var videoOrigin)
                    ? videoOrigin : uri;
                _audioProxySession = _mediaHeaderProxy.CreateSession(headerOrigin, headers);
                playbackUri = _audioProxySession.GetProxyUri(uri);
                AudioPlayer.RequestHeaders = null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Audio header proxy unavailable; using direct VLC headers: {ex.Message}");
                _audioProxySession?.Dispose();
                _audioProxySession = null;
                AudioPlayer.RequestHeaders = headers;
            }
        }
        else
        {
            AudioPlayer.RequestHeaders = headers;
        }

        AudioPlayer.Source = playbackUri;
        AudioPlayer.Play(startAt);
    }

    private void PlayAudioOnly(Uri uri, IReadOnlyDictionary<string, string>? headers = null)
    {
        ClearIncomingQueueSession();
        _playbackRequestGate.Invalidate();
        SaveCurrentResumePosition();
        _resumeSaveTimer.Stop();
        _controlsTimer.Stop();
        _controlsHideTimer.Stop();
        PlaybackControls.Visibility = Visibility.Collapsed;
        ClearSubtitleOverlay();
        _currentVideoUrl = null;
        _currentSeparateAudioUri = null;
        _currentMediaHeaders = null;
        _resumePromptHandled = false;
        _pendingSeparateAudio = null;
        _pendingAudioHeaders = null;
        ExpandMediaForPlayback();
        StopImageSlideshowForMedia();
        StopAudioDeck();
        VideoPlayer.Stop();
        VideoPlayer.Source = null;
        VideoPlayer.Visibility = Visibility.Collapsed;
        ReceivedImage.Visibility = Visibility.Collapsed;
        WelcomePanel.Visibility = Visibility.Collapsed;
        PlaySeparateAudio(uri, headers);
        _isPaused = false;
        PlayPauseButton.Content = "Ⅱ";
    }

    private void StopImageSlideshowForMedia()
    {
        _imageSlideshowTimer.Stop();
        _imagePlaylist.Clear();
        _imagePlaylistHeaders = null;
        _imageIndex = 0;
        _imageSlideshowEnabled = false;
        ReceivedImage.Source = null;
        ReceivedImage.Visibility = Visibility.Collapsed;
        UpdateImageControls();
    }

    private void StopAudioDeck()
    {
        AudioPlayer.Stop();
        AudioPlayer.Source = null;
        AudioPlayer.RequestHeaders = null;
        _audioProxySession?.Dispose();
        _audioProxySession = null;
        _videoProxySession?.Dispose();
        _videoProxySession = null;
    }

    private void ClearSubtitleOverlay()
    {
        _subtitleTimer.Stop();
        _subtitleLines.Clear();
        SubtitleOverlay.Text = "";
        SubtitleOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Subtitle_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.Source == null || VideoPlayer.Visibility != Visibility.Visible)
        {
            MessageBox.Show("شغّل فيديو أولًا علشان نبحث عن الترجمة.", "الترجمة العربية");
            return;
        }

        Uri requestedVideo = VideoPlayer.Source;
        string requestedVideoUrl = requestedVideo.AbsoluteUri;
        string title = GuessSubtitleTitle(requestedVideo);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = AskSubtitleTitle();
            if (string.IsNullOrWhiteSpace(title)) return;
        }

        SubtitleButton.IsEnabled = false;
        SubtitleButton.Content = "جاري البحث…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            string endpoint = "https://subtitles.website/strapi/api/search/subtitles?title="
                + Uri.EscapeDataString(title) + "&language=ar&format=srt";
            using var response = await http.GetAsync(endpoint);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            JsonElement results;
            if (!root.TryGetProperty("data", out results) && !root.TryGetProperty("subtitles", out results))
                throw new InvalidOperationException("ملف الترجمة غير متاح في نتائج البحث.");

            string? downloadUrl = null;
            int bestDownloads = -1;
            foreach (var item in results.EnumerateArray())
            {
                string candidate = GetJsonString(item, "download_url");
                if (string.IsNullOrWhiteSpace(candidate)) candidate = GetJsonString(item, "url");
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                int downloads = item.TryGetProperty("downloads", out var d) && d.TryGetInt32(out var n) ? n : 0;
                if (downloadUrl == null || downloads > bestDownloads) { downloadUrl = candidate; bestDownloads = downloads; }
            }
            if (downloadUrl == null) throw new InvalidOperationException("ملقيناش ترجمة عربية للفيديو ده.");
            if (downloadUrl.StartsWith("/")) downloadUrl = "https://subtitles.website" + downloadUrl;
            else if (!downloadUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                downloadUrl = "https://subtitles.website/" + downloadUrl;

            var subtitleBytes = await http.GetByteArrayAsync(downloadUrl);
            string subtitleText;
            if (subtitleBytes.Length >= 2 && subtitleBytes[0] == (byte)'P' && subtitleBytes[1] == (byte)'K')
            {
                using var zipStream = new MemoryStream(subtitleBytes);
                using var archive = new System.IO.Compression.ZipArchive(zipStream);
                var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".srt", StringComparison.OrdinalIgnoreCase));
                if (entry == null) throw new InvalidOperationException("ملف ZIP مفيهوش ترجمة SRT.");
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8, true);
                subtitleText = await reader.ReadToEndAsync();
            }
            else subtitleText = Encoding.UTF8.GetString(subtitleBytes);

            if (VideoPlayer.Source == null
                || !string.Equals(VideoPlayer.Source.AbsoluteUri, requestedVideoUrl, StringComparison.OrdinalIgnoreCase)
                || VideoPlayer.Visibility != Visibility.Visible)
            {
                MessageBox.Show("الفيديو اتغير أثناء البحث؛ لم يتم تطبيق الترجمة عليه.", "الترجمة العربية");
                return;
            }

            _subtitleLines = ParseSrt(subtitleText);
            if (_subtitleLines.Count == 0) throw new InvalidOperationException("ملف الترجمة فارغ أو غير مفهوم.");
            SubtitleOverlay.Visibility = Visibility.Visible;
            _subtitleTimer.Start();
            MessageBox.Show("تم تحميل الترجمة العربية. هتظهر متزامنة مع الفيديو.", "الترجمة العربية");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "تعذّر البحث عن الترجمة العربية", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            SubtitleButton.IsEnabled = true;
            SubtitleButton.Content = "CC";
        }
    }

    private string AskSubtitleTitle()
    {
        var dialog = new Window { Title = "اسم الفيلم أو المسلسل", Width = 420, Height = 155, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, ResizeMode = ResizeMode.NoResize };
        var input = new TextBox { Margin = new Thickness(12), FontSize = 16 };
        var search = new Button { Content = "بحث", Width = 90, Margin = new Thickness(8), IsDefault = true };
        var cancel = new Button { Content = "إلغاء", Width = 90, Margin = new Thickness(8), IsCancel = true };
        string result = "";
        search.Click += (_, _) => { result = input.Text.Trim(); dialog.DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        buttons.Children.Add(search); buttons.Children.Add(cancel);
        var panel = new DockPanel(); DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons); panel.Children.Add(input);
        dialog.Content = panel; dialog.ShowDialog(); return result;
    }

    private static string GetJsonString(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value)) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private static string GuessSubtitleTitle(Uri uri)
    {
        string name = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "");
        name = Path.GetFileNameWithoutExtension(name).Replace('_', ' ').Replace('.', ' ').Replace('-', ' ');
        name = Regex.Replace(name, @"(?i)\b(480p|720p|1080p|2160p|4k|web[- ]?dl|webrip|bluray|x264|x265|h264|h265|hevc|aac|dts)\b", " ");
        name = Regex.Replace(name, @"\s+", " ").Trim();
        return Regex.IsMatch(name, @"(?i)^(index|master|playlist|video|stream|manifest|segment|file|media)$") ? "" : name;
    }

    private static List<(TimeSpan Start, TimeSpan End, string Text)> ParseSrt(string subtitleText)
    {
        string normalized = subtitleText.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        var list = new List<(TimeSpan Start, TimeSpan End, string Text)>();
        var blocks = Regex.Split(normalized, @"\n\s*\n");
        foreach (var block in blocks)
        {
            var match = Regex.Match(block, @"(?<start>\d{2}:\d{2}:\d{2}[,.]\d{3})\s*-->\s*(?<end>\d{2}:\d{2}:\d{2}[,.]\d{3})");
            if (!match.Success) continue;
            if (!TimeSpan.TryParse(match.Groups["start"].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture, out var start)
                || !TimeSpan.TryParse(match.Groups["end"].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture, out var end) || end <= start) continue;
            string text = block[(match.Index + match.Length)..];
            text = Regex.Replace(text, @"(?m)^\s*\d+\s*$", "");
            text = Regex.Replace(text, @"<[^>]+>", "").Trim();
            if (!string.IsNullOrWhiteSpace(text)) list.Add((start, end, text));
        }
        return list.OrderBy(x => x.Start).ToList();
    }

    private void UpdateSubtitleOverlay()
    {
        if (VideoPlayer.Source == null || VideoPlayer.Visibility != Visibility.Visible || VideoPlayer.NaturalDuration.HasTimeSpan == false)
        { SubtitleOverlay.Text = ""; return; }
        var position = VideoPlayer.Position;
        var line = _subtitleLines.FirstOrDefault(x => position >= x.Start && position <= x.End);
        SubtitleOverlay.Text = line.Text ?? "";
        SubtitleOverlay.Visibility = string.IsNullOrWhiteSpace(SubtitleOverlay.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool IsImageUrl(Uri uri)
    {
        // Social media image links often have no extension or encode the image
        // format in query parameters (for example ?format=jpg or mime=image/jpeg).
        var path = Uri.UnescapeDataString(uri.AbsolutePath).ToLowerInvariant();
        var query = Uri.UnescapeDataString(uri.Query).ToLowerInvariant();
        var full = Uri.UnescapeDataString(uri.AbsoluteUri).ToLowerInvariant();
        return path.EndsWith(".jpg") || path.EndsWith(".jpeg") || path.EndsWith(".png")
            || path.EndsWith(".webp") || path.EndsWith(".gif") || path.EndsWith(".bmp")
            || path.EndsWith(".avif") || path.EndsWith(".heic") || path.EndsWith(".heif")
            || path.EndsWith(".tif") || path.EndsWith(".tiff")
            || Regex.IsMatch(query, @"(?:^|[&?])(?:format|fm|type)=(?:jpg|jpeg|png|webp|gif|bmp|avif|heic|heif)(?:&|$)")
            || query.Contains("mime=image/") || query.Contains("media_type=image/")
            || full.Contains("mime=image%2f") || full.Contains("media_type=image%2f");
    }

    private async Task DiscoveryLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var udp = new UdpClient();
                udp.EnableBroadcast = true;
                var data = Encoding.UTF8.GetBytes($"ABOEZZAT_RECEIVER|{GetLocalIPv4()}|{ReceiverPort}");
                await udp.SendAsync(data, new IPEndPoint(IPAddress.Parse(DiscoveryGroup), DiscoveryPort));
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Discovery heartbeat: {ex.Message}"); }
            try { await Task.Delay(1200, token); } catch (OperationCanceledException) { break; }
        }
    }

    private async void PlayVideo(Uri uri, IReadOnlyDictionary<string, string>? headers = null, Uri? separateAudio = null)
    {
        int requestVersion = _playbackRequestGate.BeginRequest();
        StopAudioDeck();
        _pendingSeparateAudio = separateAudio;
        _pendingAudioHeaders = headers;
        SaveCurrentResumePosition();
        _resumeSaveTimer.Stop();
        _controlsTimer.Stop();
        _controlsHideTimer.Stop();
        PlaybackControls.Visibility = Visibility.Collapsed;
        ClearSubtitleOverlay();
        _currentVideoUrl = uri.AbsoluteUri;
        _currentSeparateAudioUri = separateAudio;
        _currentMediaHeaders = headers;
        _isPaused = false;
        PlayPauseButton.Content = "Ⅱ";
        _resumePromptHandled = false;
        ExpandMediaForPlayback();
        StopImageSlideshowForMedia();
        VideoPlayer.Stop();
        VideoPlayer.Source = null;

        Uri playbackUri = uri;
        if (RequiresHeaderProxy(headers))
        {
            try
            {
                _videoProxySession = _mediaHeaderProxy.CreateSession(uri, headers);
                playbackUri = _videoProxySession.GetProxyUri(uri);
                VideoPlayer.RequestHeaders = null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Video header proxy unavailable; using direct VLC headers: {ex.Message}");
                _videoProxySession?.Dispose();
                _videoProxySession = null;
                VideoPlayer.RequestHeaders = headers;
            }
        }
        else
        {
            VideoPlayer.RequestHeaders = headers;
        }

        WelcomePanel.Visibility = Visibility.Collapsed;
        VideoPlayer.Visibility = Visibility.Visible;
        await Task.Delay(150);
        // A newer Cast request may have arrived while the old source was clearing.
        // Atomically validate and attach. Without TryCommit, a newer request
        // could invalidate this generation after IsCurrent() but before Source=.
        _playbackRequestGate.TryCommit(requestVersion, () =>
        {
            if (!string.Equals(_currentVideoUrl, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                return;
            VideoPlayer.Source = playbackUri;
            VideoPlayer.Position = TimeSpan.Zero;
            VideoPlayer.Play();
        });
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        bool videoActive = VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible;
        bool imageActive = ReceivedImage.Source != null && ReceivedImage.Visibility == Visibility.Visible;
        bool mediaActive = videoActive || imageActive;

        // Fullscreen and back navigation must work for images as well as videos.
        switch (e.Key)
        {
            case System.Windows.Input.Key.F:
                if (mediaActive) { Fullscreen_Click(this, new RoutedEventArgs()); e.Handled = true; }
                break;
            case System.Windows.Input.Key.Escape:
                if (_isFullscreen) Fullscreen_Click(this, new RoutedEventArgs());
                else if (mediaActive) ShowHome();
                e.Handled = mediaActive || _isFullscreen;
                break;
            case System.Windows.Input.Key.Back:
                if (mediaActive) { ShowHome(); e.Handled = true; }
                break;
        }

        // Playback shortcuts are video-only.
        if (videoActive && !e.Handled)
        {
            switch (e.Key)
            {
                case System.Windows.Input.Key.Space: PlayPause_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case System.Windows.Input.Key.Left: Back10_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case System.Windows.Input.Key.Right: Forward10_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case System.Windows.Input.Key.Up: VolumeSlider.Value = Math.Min(1, VolumeSlider.Value + 0.05); e.Handled = true; break;
                case System.Windows.Input.Key.Down: VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 0.05); e.Handled = true; break;
                case System.Windows.Input.Key.M: Mute_Click(this, new RoutedEventArgs()); e.Handled = true; break;
            }
        }

        if (e.Handled && videoActive) ShowPlaybackControls();
    }

    private void MediaPanel_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible) ShowPlaybackControls();
    }

    private void ShowPlaybackControls()
    {
        PlaybackControls.Visibility = Visibility.Visible;
        _controlsHideTimer.Stop();
        if (!_isPaused) _controlsHideTimer.Start();
    }

    private void HidePlaybackControlsIfNeeded()
    {
        _controlsHideTimer.Stop();
        if (VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible
            && !_isPaused && !PlaybackControls.IsMouseOver)
            PlaybackControls.Visibility = Visibility.Collapsed;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        bool videoActive = VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible;
        if (!videoActive && !AudioPlayer.HasSource) return;
        if (_isPaused)
        {
            if (videoActive) VideoPlayer.Play();
            if (AudioPlayer.HasSource) AudioPlayer.Resume();
            _isPaused = false;
            PlayPauseButton.Content = "Ⅱ";
            if (videoActive) ShowPlaybackControls();
        }
        else
        {
            if (videoActive) VideoPlayer.Pause();
            if (AudioPlayer.HasSource) AudioPlayer.Pause();
            _isPaused = true;
            PlayPauseButton.Content = "▶";
            _controlsHideTimer.Stop();
            if (videoActive) PlaybackControls.Visibility = Visibility.Visible;
        }
    }

    private void Back10_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.Source != null)
        {
            VideoPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, VideoPlayer.Position.TotalSeconds - 10));
            if (AudioPlayer.HasSource) AudioPlayer.Seek(VideoPlayer.Position);
        }
    }

    private void Forward10_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.Source != null && VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            VideoPlayer.Position = TimeSpan.FromSeconds(Math.Min(VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds, VideoPlayer.Position.TotalSeconds + 10));
            if (AudioPlayer.HasSource) AudioPlayer.Seek(VideoPlayer.Position);
        }
    }

    private void SeekSlider_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (VideoPlayer.Source != null && VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            VideoPlayer.Position = TimeSpan.FromSeconds(VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds * SeekSlider.Value / 100.0);
            if (AudioPlayer.HasSource) AudioPlayer.Seek(VideoPlayer.Position);
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VideoPlayer != null) VideoPlayer.Volume = e.NewValue;
        if (AudioPlayer != null) AudioPlayer.Volume = e.NewValue;
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        VideoPlayer.IsMuted = _isMuted;
        AudioPlayer.IsMuted = _isMuted;
        MuteButton.Content = _isMuted ? "×" : "🔊";
        MuteButton.ToolTip = _isMuted ? "إلغاء الكتم" : "كتم الصوت";
    }

    private void Repeat_Click(object sender, RoutedEventArgs e)
    {
        _repeatMode = _repeatMode switch
        {
            RepeatMode.Off => RepeatMode.One,
            RepeatMode.One => RepeatMode.Playlist,
            _ => RepeatMode.Off
        };
        (RepeatButton.Content, RepeatButton.ToolTip) = _repeatMode switch
        {
            RepeatMode.One => ("↻ 1", "تكرار الفيديو الحالي"),
            RepeatMode.Playlist => ("↻ ∞", "تكرار قائمة التشغيل"),
            _ => ("↻", "إيقاف التكرار")
        };
        if (VideoPlayer.Source != null && VideoPlayer.Visibility == Visibility.Visible)
            ShowPlaybackControls();
    }

    private async void DownloadCurrentMedia_Click(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(_currentVideoUrl, UriKind.Absolute, out var sourceUri) || !IsHttpUrl(_currentVideoUrl))
        {
            MessageBox.Show("لا يوجد فيديو قابل للتنزيل حاليًا.", "تنزيل الفيديو");
            return;
        }

        string extension = Path.GetExtension(sourceUri.AbsolutePath).ToLowerInvariant();
        string[] supported = { ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg" };
        if (!supported.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            MessageBox.Show("التنزيل المباشر متاح حاليًا للملفات ذات الامتداد المعروف فقط. قوائم HLS وDASH والبث الحي تحتاج تنزيلًا مخصصًا حتى لا نحفظ ملف قائمة بدل الفيديو.",
                "نوع البث غير مدعوم للتنزيل", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string fileName = Uri.UnescapeDataString(Path.GetFileName(sourceUri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "AboEzzat-video" + extension;
        foreach (char invalid in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(invalid, '_');
        var dialog = new SaveFileDialog
        {
            Title = "حفظ الفيديو",
            FileName = fileName,
            DefaultExt = extension,
            AddExtension = true,
            OverwritePrompt = true,
            Filter = $"ملفات {extension}|*{extension}|كل الملفات|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;

        DownloadButton.IsEnabled = false;
        DownloadStatusText.Text = "جاري التنزيل…";
        try
        {
            using var session = _mediaHeaderProxy.CreateSession(sourceUri, _currentMediaHeaders);
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await http.GetAsync(session.GetProxyUri(sourceUri), HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync();
            await using var output = new FileStream(dialog.FileName, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await input.CopyToAsync(output);
            DownloadStatusText.Text = "اكتمل التنزيل";
            MessageBox.Show("تم حفظ الملف بنجاح.", "تنزيل الفيديو", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            DownloadStatusText.Text = "فشل التنزيل";
            MessageBox.Show("تعذّر تنزيل الملف: " + ex.Message, "تنزيل الفيديو", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            DownloadButton.IsEnabled = true;
        }
    }

    private void UpdatePlaybackControls()
    {
        if (VideoPlayer.Source == null || !VideoPlayer.NaturalDuration.HasTimeSpan) return;
        var pos = VideoPlayer.Position;
        var duration = VideoPlayer.NaturalDuration.TimeSpan;
        PlaybackTimeText.Text = $"{FormatPlaybackTime(pos)} / {FormatPlaybackTime(duration)}";
        if (!SeekSlider.IsMouseCaptureWithin)
            SeekSlider.Value = duration.TotalSeconds > 0 ? pos.TotalSeconds / duration.TotalSeconds * 100 : 0;
    }

    private static string FormatPlaybackTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_resumePromptHandled
            || VideoPlayer.Source == null
            || VideoPlayer.Visibility != Visibility.Visible
            || string.IsNullOrWhiteSpace(_currentVideoUrl)) return;
        _resumePromptHandled = true;
        VideoPlayer.Pause();

        if (!string.IsNullOrWhiteSpace(_currentVideoUrl)
            && _resumePositions.TryGetValue(_currentVideoUrl, out double savedSeconds)
            && savedSeconds >= 10
            && VideoPlayer.NaturalDuration.HasTimeSpan
            && savedSeconds < VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds - 15)
        {
            var saved = TimeSpan.FromSeconds(savedSeconds);
            if (AskResumeChoice(saved) == ResumeChoice.Continue)
                VideoPlayer.Position = saved;
            else
            {
                VideoPlayer.Position = TimeSpan.Zero;
                _resumePositions.Remove(_currentVideoUrl);
                SaveResumePositions();
            }
        }
        else VideoPlayer.Position = TimeSpan.Zero;

        VideoPlayer.Play();
        // Start separate audio only after the resume/restart choice is settled.
        // VLC seeks the audio deck on its Playing event so both streams begin at the same position.
        if (_pendingSeparateAudio is not null)
        {
            var audioUri = _pendingSeparateAudio;
            var audioHeaders = _pendingAudioHeaders;
            _pendingSeparateAudio = null;
            _pendingAudioHeaders = null;
            PlaySeparateAudio(audioUri, audioHeaders, VideoPlayer.Position);
        }
        _resumeSaveTimer.Start();
        PlaybackControls.Visibility = Visibility.Visible;
        _isPaused = false;
        PlayPauseButton.Content = "Ⅱ";
        _controlsTimer.Start();
        ShowPlaybackControls();
    }

    private enum ResumeChoice { Continue, Restart }

    private ResumeChoice AskResumeChoice(TimeSpan savedPosition)
    {
        string FormatTime(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
        var dialog = new Window
        {
            Title = "استكمال المشاهدة؟", Width = 460, Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.ToolWindow,
            Background = new SolidColorBrush(Color.FromRgb(18, 29, 59)),
            Foreground = Brushes.White, ShowInTaskbar = false
        };
        var heading = new TextBlock
        {
            Text = "استكمال المشاهدة؟", FontSize = 23, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(10, 12, 10, 6)
        };
        var detail = new TextBlock
        {
            Text = $"هل تريد استكمال الفيديو من آخر نقطة؟ ({FormatTime(savedPosition)})",
            FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 4, 16, 14)
        };
        var continueButton = new Button
        {
            Content = "استكمال المشاهدة", MinWidth = 160, Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(8), IsDefault = true,
            Background = new SolidColorBrush(Color.FromRgb(35, 143, 112)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0)
        };
        var restartButton = new Button
        {
            Content = "البدء من البداية", MinWidth = 145, Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(8), IsCancel = true,
            Background = new SolidColorBrush(Color.FromRgb(47, 62, 101)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0)
        };
        ResumeChoice result = ResumeChoice.Restart;
        continueButton.Click += (_, _) => { result = ResumeChoice.Continue; dialog.DialogResult = true; };
        restartButton.Click += (_, _) => { result = ResumeChoice.Restart; dialog.DialogResult = false; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        buttons.Children.Add(continueButton); buttons.Children.Add(restartButton);
        var panel = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        DockPanel.SetDock(heading, Dock.Top); panel.Children.Add(heading); panel.Children.Add(detail);
        dialog.Content = panel;
        dialog.ShowDialog();
        return result;
    }

    private void LoadResumePositions()
    {
        try
        {
            if (!File.Exists(ResumeFile)) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(ResumeFile));
            if (saved != null)
                foreach (var item in saved.Where(x => IsHttpUrl(x.Key) && x.Value > 0))
                    _resumePositions[item.Key] = item.Value;
        }
        catch { _resumePositions.Clear(); }
    }

    private void SaveResumePositions()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ResumeFile)!);
            File.WriteAllText(ResumeFile, JsonSerializer.Serialize(_resumePositions));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Save resume positions failed: {ex.Message}"); }
    }

    private void SaveCurrentResumePosition()
    {
        if (string.IsNullOrWhiteSpace(_currentVideoUrl) || VideoPlayer.Source == null
            || VideoPlayer.Visibility != Visibility.Visible || !VideoPlayer.NaturalDuration.HasTimeSpan)
            return;
        double current = VideoPlayer.Position.TotalSeconds;
        double duration = VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        if (current >= 10 && duration > 0 && current < duration - 15)
            _resumePositions[_currentVideoUrl] = current;
        else if (duration > 0 && current >= duration - 15)
            _resumePositions.Remove(_currentVideoUrl);
        SaveResumePositions();
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.Source == null
            || VideoPlayer.Visibility != Visibility.Visible
            || string.IsNullOrWhiteSpace(_currentVideoUrl))
            return;
        _resumeSaveTimer.Stop();
        _controlsTimer.Stop();
        _controlsHideTimer.Stop();
        PlaybackControls.Visibility = Visibility.Collapsed;
        _isPaused = true;
        PlayPauseButton.Content = "▶";
        if (!string.IsNullOrWhiteSpace(_currentVideoUrl)) _resumePositions.Remove(_currentVideoUrl);
        SaveResumePositions();

        if (_repeatMode == RepeatMode.One && ReplayCurrentVideo()) return;
        if (_repeatMode == RepeatMode.Playlist)
        {
            if (_incomingQueueSessionActive && _incomingQueue.Count > 0)
            {
                if (PlayIncomingQueueRelative(1) || PlayIncomingQueueAt(0)) return;
            }
            else if (ReplayCurrentVideo()) return;
        }

        if (_incomingQueueSessionActive && _incomingQueueIndex >= 0
            && _incomingQueueIndex < _incomingQueue.Count
            && string.Equals(_currentVideoUrl, _incomingQueue[_incomingQueueIndex].VideoUrl,
                StringComparison.OrdinalIgnoreCase)
            && PlayIncomingQueueRelative(1))
            return;
    }

    private void ExpandMediaForPlayback()
    {
        if (_isMediaExpanded) return;
        _isMediaExpanded = true;
        HomeQuickActions.Visibility = Visibility.Collapsed;
        FullscreenButton.Visibility = Visibility.Visible;
        InfoColumn.Width = new GridLength(0);
        GapColumn.Width = new GridLength(0);
        InfoPanel.Visibility = Visibility.Collapsed;
        StopButton.Visibility = Visibility.Collapsed;
        MediaPanel.Padding = new Thickness(0);
        MediaPanel.CornerRadius = new CornerRadius(0);

        // Android Receiver switches to a clean, edge-to-edge media screen.
        _savedStyle = WindowStyle;
        _savedResizeMode = ResizeMode;
        _savedWindowState = WindowState;
        _savedWidth = RestoreBounds.Width;
        _savedHeight = RestoreBounds.Height;
        _savedLeft = RestoreBounds.Left;
        _savedTop = RestoreBounds.Top;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        _isFullscreen = true;
    }

    private void RestoreHomeLayout()
    {
        _isMediaExpanded = false;
        HomeQuickActions.Visibility = Visibility.Visible;
        FullscreenButton.Visibility = Visibility.Collapsed;
        if (_isFullscreen)
        {
            WindowStyle = _savedStyle;
            ResizeMode = _savedResizeMode;
            WindowState = _savedWindowState;
            if (_savedWindowState == WindowState.Normal)
            {
                Width = _savedWidth; Height = _savedHeight; Left = _savedLeft; Top = _savedTop;
            }
            _isFullscreen = false;
        }
        InfoColumn.Width = new GridLength(0);
        GapColumn.Width = new GridLength(0);
        InfoPanel.Visibility = Visibility.Visible;
        StopButton.Visibility = Visibility.Collapsed;
        MediaPanel.Padding = new Thickness(0);
        MediaPanel.CornerRadius = new CornerRadius(0);
    }

    private void StartImagePlaylist(IEnumerable<string> urls, IReadOnlyDictionary<string, string>? headers = null)
    {
        ClearIncomingQueueSession();
        _imagePlaylistHeaders = headers;
        _imageSlideshowTimer.Stop();
        _imagePlaylist.Clear();
        _imagePlaylist.AddRange(urls.Where(IsHttpUrl)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(x => new Uri(x)));
        if (_imagePlaylist.Count == 0) return;

        // Switching from video/audio to images must stop the previous media deck.
        SaveCurrentResumePosition();
        _resumeSaveTimer.Stop();
        _controlsTimer.Stop();
        _controlsHideTimer.Stop();
        PlaybackControls.Visibility = Visibility.Collapsed;
        _subtitleTimer.Stop();
        _subtitleLines.Clear();
        SubtitleOverlay.Text = "";
        SubtitleOverlay.Visibility = Visibility.Collapsed;
        StopAudioDeck();
        VideoPlayer.Stop();
        VideoPlayer.Source = null;
        VideoPlayer.Visibility = Visibility.Collapsed;
        _currentVideoUrl = null;
        _currentSeparateAudioUri = null;
        _currentMediaHeaders = null;
        _imageIndex = 0;
        ShowImage(_imagePlaylist[_imageIndex], _imagePlaylistHeaders);
        _imageSlideshowEnabled = _imagePlaylist.Count > 1;
        if (_imageSlideshowEnabled) _imageSlideshowTimer.Start();
        UpdateImageControls();
    }

    private void AdvanceImage(int direction)
    {
        if (_imagePlaylist.Count == 0) return;
        _imageIndex = (_imageIndex + direction + _imagePlaylist.Count) % _imagePlaylist.Count;
        ShowImage(_imagePlaylist[_imageIndex], _imagePlaylistHeaders);
        UpdateImageControls();
    }

    private void ImagePrevious_Click(object sender, RoutedEventArgs e) => AdvanceImage(-1);
    private void ImageNext_Click(object sender, RoutedEventArgs e) => AdvanceImage(1);

    private void ImageSlideshow_Click(object sender, RoutedEventArgs e)
    {
        if (_imagePlaylist.Count < 2) return;
        _imageSlideshowEnabled = !_imageSlideshowEnabled;
        if (_imageSlideshowEnabled) _imageSlideshowTimer.Start();
        else _imageSlideshowTimer.Stop();
        UpdateImageControls();
    }

    private void ImageInterval_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ImageInterval.SelectedItem is System.Windows.Controls.ComboBoxItem item
            && int.TryParse(item.Tag?.ToString(), out int seconds))
        {
            _imageSlideshowTimer.Interval = TimeSpan.FromSeconds(seconds);
        }
    }

    private void UpdateImageControls()
    {
        if (ImageControls == null) return;
        ImageControls.Visibility = _imagePlaylist.Count > 0 && ReceivedImage.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        ImagePositionText.Text = _imagePlaylist.Count == 0 ? "" : $"{_imageIndex + 1} / {_imagePlaylist.Count}";
        ImageSlideshowButton.Content = _imageSlideshowEnabled ? "إيقاف العرض" : "تشغيل العرض";
    }

    private async void ShowImage(Uri uri, IReadOnlyDictionary<string, string>? headers = null)
    {
        ClearIncomingQueueSession();
        int imageRequestVersion = _playbackRequestGate.BeginRequest();
        SaveCurrentResumePosition();
        _resumeSaveTimer.Stop();
        _controlsTimer.Stop();
        _controlsHideTimer.Stop();
        PlaybackControls.Visibility = Visibility.Collapsed;
        ClearSubtitleOverlay();
        StopAudioDeck();
        _pendingSeparateAudio = null;
        _pendingAudioHeaders = null;
        _currentVideoUrl = null;
        _currentSeparateAudioUri = null;
        _currentMediaHeaders = null;
        _resumePromptHandled = false;
        ExpandMediaForPlayback();
        VideoPlayer.Stop();
        VideoPlayer.Source = null;
        VideoPlayer.Visibility = Visibility.Collapsed;
        WelcomePanel.Visibility = Visibility.Collapsed;
        try
        {
            // Download to a local stream rather than relying on WPF's direct URI
            // loader; social CDN URLs may redirect or contain long query strings.
            using var proxySession = RequiresHeaderProxy(headers)
                ? _mediaHeaderProxy.CreateSession(uri, headers) : null;
            Uri imageRequestUri = proxySession?.GetProxyUri(uri) ?? uri;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var request = new HttpRequestMessage(HttpMethod.Get, imageRequestUri);
            if (proxySession is null)
            {
                request.Headers.TryAddWithoutValidation("User-Agent",
                    TryGetRequestHeader(headers, "User-Agent", out var userAgent)
                        ? userAgent : "AboEzzat-TV/1.0");
                request.Headers.TryAddWithoutValidation("Accept",
                    TryGetRequestHeader(headers, "Accept", out var accept) ? accept : "image/*");
                if (TryGetRequestHeader(headers, "Referer", out var referer))
                    request.Headers.TryAddWithoutValidation("Referer", referer);
            }
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (!_playbackRequestGate.IsCurrent(imageRequestVersion)) return;
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            // Commit the downloaded image only while this request still owns playback.
            if (!_playbackRequestGate.TryCommit(imageRequestVersion, () =>
            {
                ReceivedImage.Source = bitmap;
                ReceivedImage.Visibility = Visibility.Visible;
            })) return;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Image load failed ({uri}): {ex}");
            if (_playbackRequestGate.IsCurrent(imageRequestVersion))
                ShowHome();
        }
    }

    private void ShowHome(long? acceptedOperationSequence = null)
    {
        ClearIncomingQueueSession();
        if (!acceptedOperationSequence.HasValue)
            InvalidatePendingMediaRequests();
        _playbackRequestGate.Invalidate();
        _pendingSeparateAudio = null;
        _pendingAudioHeaders = null;
        SaveCurrentResumePosition();
        _resumeSaveTimer.Stop();
        _controlsTimer.Stop();
        _controlsHideTimer.Stop();
        PlaybackControls.Visibility = Visibility.Collapsed;
        RestoreHomeLayout();
        _currentVideoUrl = null;
        _currentSeparateAudioUri = null;
        _currentMediaHeaders = null;
        _isPaused = false;
        ClearSubtitleOverlay();
        StopAudioDeck();
        VideoPlayer.Stop();
        VideoPlayer.Source = null;
        VideoPlayer.Visibility = Visibility.Collapsed;
        _imageSlideshowTimer.Stop();
        _imagePlaylist.Clear();
        _imagePlaylistHeaders = null;
        _imageIndex = 0;
        _imageSlideshowEnabled = false;
        ReceivedImage.Source = null;
        ReceivedImage.Visibility = Visibility.Collapsed;
        UpdateImageControls();
        WelcomePanel.Visibility = Visibility.Visible;
    }

    private void LoadWelcomePreferences()
    {
        try
        {
            if (File.Exists(WelcomePreferencesFile))
            {
                var loaded = JsonSerializer.Deserialize<WelcomePreferences>(
                    File.ReadAllText(WelcomePreferencesFile));
                if (loaded is not null) _welcomePreferences = loaded;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Welcome settings load failed: {ex.Message}");
        }
    }

    private void ApplyWelcomePreferences()
    {
        WelcomeBrandText.Text = _welcomePreferences.Brand;
        WelcomeGreetingText.Text = _welcomePreferences.Greeting;
        WelcomeHintText.Text = _welcomePreferences.Hint;
        WelcomeBrandText.Visibility = _welcomePreferences.ShowBrand && !string.IsNullOrWhiteSpace(_welcomePreferences.Brand)
            ? Visibility.Visible : Visibility.Collapsed;
        WelcomeGreetingText.Visibility = _welcomePreferences.ShowGreeting && !string.IsNullOrWhiteSpace(_welcomePreferences.Greeting)
            ? Visibility.Visible : Visibility.Collapsed;
        WelcomeHintText.Visibility = _welcomePreferences.ShowHint && !string.IsNullOrWhiteSpace(_welcomePreferences.Hint)
            ? Visibility.Visible : Visibility.Collapsed;
        InfoPanel.Visibility = _welcomePreferences.ShowConnectionCard ? Visibility.Visible : Visibility.Collapsed;
        ApplyWelcomeArtworkPreferences();
    }

    private void ApplyWelcomeArtworkPreferences()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_welcomePreferences.BackgroundPath)
                && File.Exists(_welcomePreferences.BackgroundPath))
                WelcomeBackgroundImage.Source = DecodeBitmap(_welcomePreferences.BackgroundPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Custom welcome background could not be loaded: {ex.Message}");
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(_welcomePreferences.PortraitPath)
                && File.Exists(_welcomePreferences.PortraitPath))
            {
                WelcomePortraitImage.Source = DecodeBitmap(_welcomePreferences.PortraitPath);
                double size = Math.Clamp(_welcomePreferences.PortraitSize <= 0 ? 172 : _welcomePreferences.PortraitSize, 96, 280);
                WelcomePortraitFrame.Width = size;
                WelcomePortraitFrame.Height = size;
                WelcomePortraitFrame.CornerRadius = new CornerRadius(size / 2);
                WelcomePortraitFrame.Visibility = _welcomePreferences.ShowPortrait ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                WelcomePortraitImage.Source = null;
                WelcomePortraitFrame.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            WelcomePortraitFrame.Visibility = Visibility.Collapsed;
            System.Diagnostics.Debug.WriteLine($"Custom welcome portrait could not be loaded: {ex.Message}");
        }
    }

    private string? CopyWelcomeImageToAssets(string sourcePath, string fileName)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AboEzzatTV", "assets");
            Directory.CreateDirectory(folder);
            var destination = Path.Combine(folder, fileName);
            var temporary = destination + ".tmp";
            var info = new FileInfo(sourcePath);
            if (!info.Exists || info.Length <= 0 || info.Length > 30L * 1024 * 1024)
                throw new InvalidDataException("حجم الصورة غير صالح (الحد الأقصى 30 ميجابايت).");
            _ = DecodeBitmap(sourcePath);
            File.Copy(sourcePath, temporary, true);
            _ = DecodeBitmap(temporary);
            File.Move(temporary, destination, true);
            return destination;
        }
        catch (Exception ex)
        {
            MessageBox.Show("تعذر حفظ الصورة: " + ex.Message, "شاشة الترحيب",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    private void ChooseWelcomeBackground_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "اختيار خلفية شاشة الترحيب",
            Filter = "صور|*.png;*.jpg;*.jpeg;*.bmp;*.webp|كل الملفات|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        var saved = CopyWelcomeImageToAssets(picker.FileName, "welcome_background_custom.img");
        if (saved is null) return;
        SaveWelcomePreferences(_welcomePreferences with { BackgroundPath = saved });
    }

    private async Task ChooseAndroidWelcomeBackgroundAsync(string fileName, Button sourceButton)
    {
        string? temporary = null;
        try
        {
            sourceButton.IsEnabled = false;
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AboEzzatTV", "assets");
            Directory.CreateDirectory(folder);
            temporary = Path.Combine(folder, "android-background-download.tmp");
            string url = "https://raw.githubusercontent.com/mohamedezzat19/AboEzzat-Receiver/main/app/src/main/assets/welcome_backgrounds/"
                + Uri.EscapeDataString(fileName);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AboEzzat-TV/1.0");
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && (length <= 0 || length > 30L * 1024 * 1024))
                throw new InvalidDataException("حجم الخلفية غير صالح (الحد الأقصى 30 ميجابايت).");
            await using (var input = await response.Content.ReadAsStreamAsync())
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                int count;
                long total = 0;
                while ((count = await input.ReadAsync(buffer)) > 0)
                {
                    total += count;
                    if (total > 30L * 1024 * 1024)
                        throw new InvalidDataException("حجم الخلفية أكبر من 30 ميجابايت.");
                    await output.WriteAsync(buffer.AsMemory(0, count));
                }
            }
            string? saved = CopyWelcomeImageToAssets(temporary, "welcome_background_" + Path.GetFileNameWithoutExtension(fileName) + ".img");
            if (saved is null) return;
            SaveWelcomePreferences(_welcomePreferences with { BackgroundPath = saved });
        }
        catch (Exception ex)
        {
            MessageBox.Show("تعذر تنزيل خلفية Android: " + ex.Message, "شاشة الترحيب",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (temporary is not null) { try { File.Delete(temporary); } catch { } }
            sourceButton.IsEnabled = true;
        }
    }

    private async void ChooseAndroidWelcomeBackground_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string fileName)
            await ChooseAndroidWelcomeBackgroundAsync(fileName, button);
    }

    private void ResetWelcomeBackground_Click(object sender, RoutedEventArgs e)
    {
        SaveWelcomePreferences(_welcomePreferences with { BackgroundPath = null });
        _ = LoadCachedImageAsync(AndroidWelcomeBackgroundUrl, "welcome_background.png")
            .ContinueWith(task => Dispatcher.Invoke(() =>
            {
                if (task.Status == TaskStatus.RanToCompletion && task.Result is not null)
                    WelcomeBackgroundImage.Source = task.Result;
            }));
    }

    private void ChooseWelcomePortrait_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "اختيار الصورة الشخصية لشاشة الترحيب",
            Filter = "صور|*.png;*.jpg;*.jpeg;*.bmp;*.webp|كل الملفات|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        var saved = CopyWelcomeImageToAssets(picker.FileName, "welcome_portrait_custom.img");
        if (saved is null) return;
        SaveWelcomePreferences(_welcomePreferences with { PortraitPath = saved, ShowPortrait = true });
    }

    private void RemoveWelcomePortrait_Click(object sender, RoutedEventArgs e)
    {
        SaveWelcomePreferences(_welcomePreferences with { PortraitPath = null, ShowPortrait = false });
    }

    private void SaveWelcomePreferences(WelcomePreferences preferences)
    {
        string folder = Path.GetDirectoryName(WelcomePreferencesFile)!;
        Directory.CreateDirectory(folder);
        string temp = WelcomePreferencesFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, WelcomePreferencesFile, true);
        _welcomePreferences = preferences;
        ApplyWelcomePreferences();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Title = "إعدادات شاشة الترحيب والريسيفر",
            Width = 540,
            Height = 720,
            MinWidth = 520,
            MinHeight = 600,
            ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(8, 15, 43)),
            Foreground = new SolidColorBrush(Color.FromRgb(232, 233, 245))
        };

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock
        {
            Text = "تخصيص شاشة الترحيب",
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 16)
        });

        TextBox AddEditor(string label, string value, int height = 38)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(174, 195, 230)),
                Margin = new Thickness(0, 8, 0, 5)
            });
            var input = new TextBox
            {
                Text = value, Height = height, Padding = new Thickness(9, 7, 9, 7),
                FontSize = 15, TextWrapping = TextWrapping.Wrap, AcceptsReturn = height > 38,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            panel.Children.Add(input);
            return input;
        }

        var brand = AddEditor("اسم / علامة شاشة الترحيب", _welcomePreferences.Brand);
        var greeting = AddEditor("رسالة الترحيب", _welcomePreferences.Greeting);
        var hint = AddEditor("النص الإرشادي", _welcomePreferences.Hint, 58);

        CheckBox AddToggle(string label, bool value)
        {
            var check = new CheckBox
            {
                Content = label, IsChecked = value, Margin = new Thickness(0, 7, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(232, 233, 245)), FontSize = 14
            };
            panel.Children.Add(check);
            return check;
        }

        var showBrand = AddToggle("إظهار العلامة", _welcomePreferences.ShowBrand);
        var showGreeting = AddToggle("إظهار رسالة الترحيب", _welcomePreferences.ShowGreeting);
        var showHint = AddToggle("إظهار النص الإرشادي", _welcomePreferences.ShowHint);
        var showCard = AddToggle("إظهار بطاقة حالة الاتصال وعنوان IP", _welcomePreferences.ShowConnectionCard);
        var showPortrait = AddToggle("إظهار الصورة الشخصية", _welcomePreferences.ShowPortrait);
        panel.Children.Add(new TextBlock
        {
            Text = "الخلفية والصورة الشخصية",
            FontSize = 17, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 18, 0, 7)
        });
        var artworkButtons = new WrapPanel { Margin = new Thickness(0, 3, 0, 4) };
        var chooseBackground = new Button { Content = "اختيار خلفية", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8) };
        chooseBackground.Click += ChooseWelcomeBackground_Click;
        var resetBackground = new Button { Content = "استعادة خلفية Android", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8) };
        resetBackground.Click += ResetWelcomeBackground_Click;
        var choosePortrait = new Button { Content = "اختيار صورة شخصية", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8) };
        choosePortrait.Click += ChooseWelcomePortrait_Click;
        var removePortrait = new Button { Content = "حذف الصورة", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8) };
        removePortrait.Click += RemoveWelcomePortrait_Click;
        foreach (var preset in new[] { "Abo Adam 1.png", "Abo Adam 2.png", "Abo Adam 3.png" })
        {
            var presetButton = new Button
            {
                Content = "خلفية " + Path.GetFileNameWithoutExtension(preset),
                Tag = preset,
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 8, 8)
            };
            presetButton.Click += ChooseAndroidWelcomeBackground_Click;
            artworkButtons.Children.Add(presetButton);
        }
        artworkButtons.Children.Add(chooseBackground);
        artworkButtons.Children.Add(resetBackground);
        artworkButtons.Children.Add(choosePortrait);
        artworkButtons.Children.Add(removePortrait);
        panel.Children.Add(artworkButtons);
        panel.Children.Add(new TextBlock { Text = "حجم الصورة الشخصية", Foreground = new SolidColorBrush(Color.FromRgb(174, 195, 230)), Margin = new Thickness(0, 5, 0, 2) });
        var portraitSize = new Slider { Minimum = 96, Maximum = 280, Value = Math.Clamp(_welcomePreferences.PortraitSize <= 0 ? 172 : _welcomePreferences.PortraitSize, 96, 280), TickFrequency = 8, IsSnapToTickEnabled = false };
        panel.Children.Add(portraitSize);

        panel.Children.Add(new TextBlock
        {
            Text = "حالة الاستقبال: " + ReceiverStatusText.Text + "\nالعنوان: " + IpText.Text + "    •    المنفذ: " + ReceiverPort,
            FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(174, 185, 220)),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 12)
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "حفظ التغييرات", Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        save.Click += (_, _) =>
        {
            try
            {
                SaveWelcomePreferences(new WelcomePreferences(
                    brand.Text.Trim(), greeting.Text.Trim(), hint.Text.Trim(),
                    showBrand.IsChecked == true, showGreeting.IsChecked == true,
                    showHint.IsChecked == true, showCard.IsChecked == true,
                    _welcomePreferences.BackgroundPath, _welcomePreferences.PortraitPath,
                    showPortrait.IsChecked == true, portraitSize.Value));
                dialog.DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("تعذر حفظ إعدادات الترحيب: " + ex.Message, "إعدادات الريسيفر",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        var copy = new Button { Content = "نسخ عنوان الاستقبال", Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(IpText.Text); copy.Content = "تم النسخ"; }
            catch (Exception ex) { MessageBox.Show("تعذر النسخ: " + ex.Message); }
        };
        var network = new Button { Content = "إعدادات الشبكة", Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 8, 0) };
        network.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:network") { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show("تعذّر فتح إعدادات الشبكة: " + ex.Message, "إعدادات الريسيفر"); }
        };
        var close = new Button { Content = "إغلاق", Padding = new Thickness(16, 9, 16, 9), IsCancel = true };
        buttons.Children.Add(save);
        buttons.Children.Add(copy);
        buttons.Children.Add(network);
        buttons.Children.Add(close);
        panel.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.ShowDialog();
    }

    private void Browser_Click(object sender, RoutedEventArgs e)
    {
        if (_browserWindow is { IsVisible: true })
        {
            _browserWindow.Activate();
            return;
        }

        _browserWindow = new BrowserWindow { Owner = this };
        _browserWindow.Closed += (_, _) => _browserWindow = null;
        _browserWindow.Show();
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => ShowHome();

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (!_isFullscreen)
        {
            _savedStyle = WindowStyle; _savedResizeMode = ResizeMode;
            _savedWindowState = WindowState;
            _savedWidth = RestoreBounds.Width; _savedHeight = RestoreBounds.Height;
            _savedLeft = RestoreBounds.Left; _savedTop = RestoreBounds.Top;
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized; _isFullscreen = true;
        }
        else
        {
            WindowStyle = _savedStyle; ResizeMode = _savedResizeMode;
            WindowState = _savedWindowState;
            if (_savedWindowState == WindowState.Normal)
            {
                Width = _savedWidth; Height = _savedHeight; Left = _savedLeft; Top = _savedTop;
            }
            _isFullscreen = false;
        }
    }

    private void StopServer()
    {
        try
        {
            _pairingRefreshTimer.Stop();
            _serverCts?.Cancel();
            _incomingRequests.Writer.TryComplete();
            while (_incomingRequests.Reader.TryRead(out var pending))
                try { pending.Response.Close(); } catch { }
            _listener?.Stop();
            _listener?.Close();
            _mediaHeaderProxy.Dispose();
        }
        catch { }
    }
}