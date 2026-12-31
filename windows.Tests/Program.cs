using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using AboEzzatReceiver.Windows;

RunPlaybackRequestGateTests();
RunReceiverRequestAuthenticatorTests();
await RunTcpRequestOrderingTestAsync();
await TcpAdmissionSaturationTests.RunAsync();
await RunBoundedPlaylistTestsAsync();
await RunHeaderAndRangeProxyTestAsync();
await RunHlsRewriteProxyTestAsync();
RunAddressPolicyTests();
await RunRedirectToOtherLoopbackIsBlockedAsync();

Console.WriteLine("All Windows receiver and MediaHeaderProxy regression checks passed.");



static void RunReceiverRequestAuthenticatorTests()
{
    string replayPath = Path.Combine(Path.GetTempPath(), "AboEzzatAuthTests", Guid.NewGuid().ToString("N") + ".json");
    const string secret = "0123456789abcdef0123456789abcdef01234567890";
    const string clientId = "6a4b8c2d-3e1f-4a5b-9c7d-1234567890ab";
    const string target = "/play?source=cast";
    byte[] body = Encoding.UTF8.GetBytes("{\"url\":\"https://media.example/video.mp4\"}");
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    string timestamp = now.ToString(System.Globalization.CultureInfo.InvariantCulture);
    string nonce = "nonce-0123456789-abcdef";
    string signature = SignReceiverRequest("POST", target, body, timestamp, nonce, clientId, secret);

    try
    {
        var authenticator = new ReceiverRequestAuthenticator(replayPath);
        Assert(authenticator.TryValidate("POST", target, body, timestamp, nonce, signature,
            clientId, secret, now, out string validError),
            "A correctly signed Cast request was rejected: " + validError);

        var afterRestart = new ReceiverRequestAuthenticator(replayPath);
        Assert(!afterRestart.TryValidate("POST", target, body, timestamp, nonce, signature,
            clientId, secret, now, out string replayError) && replayError == "replayed-nonce",
            "A previously accepted nonce was not rejected after authenticator restart.");

        string tamperNonce = "nonce-9876543210-fedcba";
        string tamperSignature = SignReceiverRequest("POST", target, body, timestamp, tamperNonce, clientId, secret);
        byte[] alteredBody = Encoding.UTF8.GetBytes("{\"url\":\"https://attacker.example/changed.mp4\"}");
        Assert(!authenticator.TryValidate("POST", target, alteredBody, timestamp, tamperNonce,
            tamperSignature, clientId, secret, now, out string tamperError)
            && tamperError == "signature-mismatch",
            "A request body changed after signing was accepted.");

        string expiredTimestamp = (now - 91_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        string expiredNonce = "nonce-expired-123456";
        string expiredSignature = SignReceiverRequest("POST", target, body, expiredTimestamp, expiredNonce, clientId, secret);
        Assert(!authenticator.TryValidate("POST", target, body, expiredTimestamp, expiredNonce,
            expiredSignature, clientId, secret, now, out string expiredError)
            && expiredError == "request-time-out-of-range",
            "A signed request outside the 90-second clock window was accepted.");

        string legacyNonce = "nonce-legacy-123456";
        string legacySignature = SignReceiverRequest("GET", "/?command=status", Array.Empty<byte>(),
            timestamp, legacyNonce, null, secret);
        Assert(authenticator.TryValidate("GET", "/?command=status", Array.Empty<byte>(), timestamp,
            legacyNonce, legacySignature, null, secret, now, out string legacyError),
            "A valid legacy request without a client ID was rejected: " + legacyError);

        Console.WriteLine("PASS: Cast HMAC canonical request accepted; altered body and expired signatures rejected.");
        Console.WriteLine("PASS: replay nonce remains rejected after authenticator restart.");
        Console.WriteLine("PASS: legacy signed request without client ID remains supported.");
    }
    finally
    {
        try { if (File.Exists(replayPath)) File.Delete(replayPath); } catch { }
        try { if (Directory.Exists(Path.GetDirectoryName(replayPath)!)) Directory.Delete(Path.GetDirectoryName(replayPath)!, true); } catch { }
    }
}

static string SignReceiverRequest(string method, string target, byte[] body, string timestamp,
    string nonce, string? clientId, string secret)
{
    string bodyHash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(body))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var canonicalParts = new List<string> { method, target, bodyHash, timestamp, nonce };
    if (!string.IsNullOrEmpty(clientId)) canonicalParts.Add(clientId);
    string canonical = string.Join(((char)10).ToString(), canonicalParts);
    using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret));
    return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

static void RunPlaybackRequestGateTests()
{
    var gate = new PlaybackRequestGate();

    int firstVideo = gate.BeginRequest();
    int secondVideo = gate.BeginRequest();
    Assert(!gate.IsCurrent(firstVideo),
        "A delayed first-video continuation remained valid after a newer video was accepted.");
    Assert(gate.IsCurrent(secondVideo),
        "The newest video request was not current.");

    // Simulate the old 150 ms UI handoff resuming after the new request.
    Assert(!gate.IsCurrent(firstVideo),
        "An older delayed continuation was allowed to re-attach its media source.");

    gate.Invalidate();
    Assert(!gate.IsCurrent(secondVideo),
        "Stop/Home did not invalidate the pending current video continuation.");

    int imageRequest = gate.BeginRequest();
    int laterVideo = gate.BeginRequest();
    Assert(!gate.IsCurrent(imageRequest),
        "A delayed image request remained valid after a newer video request.");
    Assert(gate.IsCurrent(laterVideo),
        "The newest media request was not current.");

    Console.WriteLine("PASS: a delayed old video continuation cannot re-attach its source after a newer request.");
    Console.WriteLine("PASS: Stop/Home invalidates pending playback; newer media supersedes delayed image work.");
}

static async Task RunTcpRequestOrderingTestAsync()
{
    // Reserve an ephemeral port, then let the production TCP listener bind it.
    using var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();

    using var listener = new TcpHttpListener();
    listener.Prefixes.Add($"http://+:{port}/");
    listener.Start();

    using var delayedClient = new TcpClient();
    await delayedClient.ConnectAsync(IPAddress.Loopback, port);
    await WaitForAcceptedSequenceAsync(listener, 1);

    // Leave request 1 incomplete so one parser worker is held on a slow client.
    NetworkStream delayedStream = delayedClient.GetStream();
    byte[] partialOldRequest = Encoding.ASCII.GetBytes(
        $"GET /?url=https%3A%2F%2Fmedia.example%2Fold.mp4 HTTP/1.1\r\n" +
        $"Host: 127.0.0.1:{port}\r\n");
    await delayedStream.WriteAsync(partialOldRequest);

    using var newestClient = new TcpClient();
    await newestClient.ConnectAsync(IPAddress.Loopback, port);
    await WaitForAcceptedSequenceAsync(listener, 2);
    byte[] newestRequest = Encoding.ASCII.GetBytes(
        $"GET /?url=https%3A%2F%2Fmedia.example%2Fnew.mp4 HTTP/1.1\r\n" +
        $"Host: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
    await newestClient.GetStream().WriteAsync(newestRequest);

    TcpHttpListenerContext newestContext =
        await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(newestContext.AcceptSequence == 2,
        "The complete newer request was not delivered while the older client was delayed.");

    var orderGate = new MediaRequestOrderGate();
    Assert(orderGate.TryAdvance(newestContext.AcceptSequence),
        "The newest accepted media request was not allowed to become current.");

    byte[] finishOldRequest = Encoding.ASCII.GetBytes(
        "Connection: close\r\n\r\n");
    await delayedStream.WriteAsync(finishOldRequest);

    TcpHttpListenerContext delayedContext =
        await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(delayedContext.AcceptSequence == 1,
        "The delayed request did not retain its original TCP accept sequence.");
    Assert(!orderGate.TryAdvance(delayedContext.AcceptSequence),
        "An older request that finished parsing late replaced the newer media request.");
    Assert(orderGate.IsCurrent(newestContext.AcceptSequence),
        "The newest media request stopped being current after the stale request was rejected.");

    using var stopClient = new TcpClient();
    await stopClient.ConnectAsync(IPAddress.Loopback, port);
    await WaitForAcceptedSequenceAsync(listener, 3);
    byte[] stopRequest = Encoding.ASCII.GetBytes(
        $"GET /?command=stop HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n" +
        "Connection: close\r\n\r\n");
    await stopClient.GetStream().WriteAsync(stopRequest);

    TcpHttpListenerContext stopContext =
        await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(stopContext.AcceptSequence == 3, "The stop request lost its TCP accept order.");
    Assert(orderGate.TryAdvance(stopContext.AcceptSequence),
        "A newer stop command did not invalidate the current media operation.");
    Assert(!orderGate.IsCurrent(newestContext.AcceptSequence),
        "The old media operation remained current after a newer stop command.");

    newestContext.Response.Close();
    delayedContext.Response.Close();
    stopContext.Response.Close();

    Console.WriteLine("PASS: newer TCP request is delivered while an older client is still sending headers.");
    Console.WriteLine("PASS: delayed older media request cannot replace a newer request.");
    Console.WriteLine("PASS: newer stop command invalidates the previously current media operation.");
}

static async Task WaitForAcceptedSequenceAsync(TcpHttpListener listener, long expected)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (listener.LastAcceptedSequence < expected)
        await Task.Delay(10, timeout.Token);
}

static async Task RunBoundedPlaylistTestsAsync()
{
    const int limit = MediaHeaderProxy.MaxPlaylistBytes;

    var exact = new GeneratedStream(limit);
    byte[] accepted = await MediaHeaderProxy.ReadBoundedAsync(exact, limit, CancellationToken.None);
    if (accepted.Length != limit || exact.BytesRead != limit)
        throw new InvalidOperationException("A playlist exactly at the configured limit was not accepted.");

    var oversized = new GeneratedStream(limit + 1024);
    try
    {
        _ = await MediaHeaderProxy.ReadBoundedAsync(oversized, limit, CancellationToken.None);
        throw new InvalidOperationException("An oversized playlist was unexpectedly accepted.");
    }
    catch (InvalidDataException)
    {
        if (oversized.BytesRead != limit + 1)
            throw new InvalidOperationException("The reader consumed more than one byte beyond the configured limit.");
    }

    Console.WriteLine("PASS: exact-limit HLS playlist accepted.");
    Console.WriteLine("PASS: oversized HLS playlist rejected after reading only limit + 1 bytes.");
}

static async Task RunHeaderAndRangeProxyTestAsync()
{
    await using var origin = new OneShotHttpServer(_ =>
    {
        const string body = "abc";
        string response =
            "HTTP/1.1 206 Partial Content\r\n" +
            "Content-Type: video/mp4\r\n" +
            "Content-Length: 3\r\n" +
            "Content-Range: bytes 0-2/10\r\n" +
            "Accept-Ranges: bytes\r\n" +
            "Connection: close\r\n\r\n" +
            body;
        return Encoding.ASCII.GetBytes(response);
    });

    using var proxy = new MediaHeaderProxy();
    Uri mediaUri = new(origin.BaseUri, "media.mp4");
    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Origin"] = origin.BaseUri.GetLeftPart(UriPartial.Authority),
        ["Referer"] = new Uri(origin.BaseUri, "watch").AbsoluteUri,
        ["Cookie"] = "session=test-cookie",
        ["Accept"] = "video/mp4",
        ["Accept-Language"] = "ar,en;q=0.8",
        ["User-Agent"] = "AboEzzat-Windows-Regression/1"
    };

    using var session = proxy.CreateSession(mediaUri, headers);
    using var client = new HttpClient();
    client.DefaultRequestHeaders.Range = new RangeHeaderValue(0, 2);

    using var response = await client.GetAsync(session.GetProxyUri(mediaUri));
    string body = await response.Content.ReadAsStringAsync();
    string upstreamRequest = await origin.RequestTask.WaitAsync(TimeSpan.FromSeconds(10));

    Assert(response.StatusCode == HttpStatusCode.PartialContent, "The proxy did not preserve HTTP 206.");
    Assert(body == "abc", "The proxy did not preserve the ranged response body.");
    Assert(response.Content.Headers.ContentRange?.ToString().Contains("0-2/10", StringComparison.Ordinal) == true,
        "The proxy did not preserve Content-Range.");
    Assert(response.Headers.AcceptRanges.Contains("bytes"), "The proxy did not preserve Accept-Ranges.");

    foreach (string expected in new[]
    {
        "Origin: " + origin.BaseUri.GetLeftPart(UriPartial.Authority),
        "Referer: " + new Uri(origin.BaseUri, "watch").AbsoluteUri,
        "Cookie: session=test-cookie",
        "Accept: video/mp4",
        "Accept-Language: ar,en;q=0.8",
        "User-Agent: AboEzzat-Windows-Regression/1",
        "Range: bytes=0-2"
    })
    {
        Assert(upstreamRequest.Contains(expected, StringComparison.OrdinalIgnoreCase),
            "The upstream request was missing " + expected);
    }

    Console.WriteLine("PASS: Origin, Referer, Cookie, Accept, Accept-Language and User-Agent forwarded.");
    Console.WriteLine("PASS: Range request and HTTP 206/Content-Range response preserved.");
}

static async Task RunHlsRewriteProxyTestAsync()
{
    const string playlist =
        "#EXTM3U\n" +
        "#EXT-X-VERSION:3\n" +
        "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n" +
        "#EXTINF:6.0,\n" +
        "segment.ts\n" +
        "#EXT-X-ENDLIST\n";

    await using var origin = new OneShotHttpServer(_ =>
    {
        byte[] body = Encoding.UTF8.GetBytes(playlist);
        string headers =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/vnd.apple.mpegurl\r\n" +
            "Content-Length: " + body.Length + "\r\n" +
            "Connection: close\r\n\r\n";
        return Encoding.ASCII.GetBytes(headers).Concat(body).ToArray();
    });

    using var proxy = new MediaHeaderProxy();
    Uri playlistUri = new(origin.BaseUri, "live/index.m3u8");
    using var session = proxy.CreateSession(playlistUri, null);
    using var client = new HttpClient();

    string rewritten = await client.GetStringAsync(session.GetProxyUri(playlistUri));
    await origin.RequestTask.WaitAsync(TimeSpan.FromSeconds(10));

    Assert(rewritten.Contains("/p/", StringComparison.Ordinal),
        "The HLS playlist did not contain local proxy URLs.");
    Assert(rewritten.Contains("segment.ts", StringComparison.Ordinal),
        "The rewritten HLS playlist lost its segment URL.");
    Assert(rewritten.Contains("key.bin", StringComparison.Ordinal),
        "The rewritten HLS playlist lost its encryption-key URL.");
    Assert(rewritten.Split("/p/", StringSplitOptions.None).Length >= 3,
        "Both the segment and EXT-X-KEY URI were not rewritten.");

    Console.WriteLine("PASS: HLS segment and EXT-X-KEY URIs rewritten through the local proxy.");
}

static void RunAddressPolicyTests()
{
    var publicRoot = new Uri("https://media.example/master.m3u8");
    var lanRoot = new Uri("http://192.168.1.10:8080/master.m3u8");
    var loopbackRoot = new Uri("http://127.0.0.1:8200/master.m3u8");
    var ipv6LoopbackRoot = new Uri("http://[::1]:8200/master.m3u8");
    var ulaRoot = new Uri("http://[fd00::10]:8080/master.m3u8");

    Assert(MediaHeaderProxy.IsAddressAllowed(publicRoot, "1.1.1.1", 443, IPAddress.Parse("1.1.1.1")),
        "A public media destination was unexpectedly blocked.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(publicRoot, "192.168.1.50", 80, IPAddress.Parse("192.168.1.50")),
        "A public media session was allowed to reach a private LAN address.");
    Assert(MediaHeaderProxy.IsAddressAllowed(lanRoot, "192.168.1.50", 80, IPAddress.Parse("192.168.1.50")),
        "An explicitly selected private-LAN media source could not reach another private LAN host.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(lanRoot, "169.254.1.1", 80, IPAddress.Parse("169.254.1.1")),
        "A private-LAN media source was allowed to reach a link-local address.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(publicRoot, "100.64.1.1", 80, IPAddress.Parse("100.64.1.1")),
        "A public media session was allowed to reach a carrier-grade NAT address.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(publicRoot, "fec0::1", 80, IPAddress.Parse("fec0::1")),
        "A public media session was allowed to reach a deprecated IPv6 site-local address.");
    Assert(MediaHeaderProxy.IsAddressAllowed(ulaRoot, "fd00::20", 80, IPAddress.Parse("fd00::20")),
        "An explicitly selected IPv6 ULA media source could not reach a ULA host.");
    Assert(MediaHeaderProxy.IsAddressAllowed(loopbackRoot, "127.0.0.1", 8200, IPAddress.Loopback),
        "A loopback test/source could not reach its exact origin.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(loopbackRoot, "127.0.0.1", 8201, IPAddress.Loopback),
        "A loopback media source was allowed to reach a different local service port.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(loopbackRoot, "192.168.1.50", 80, IPAddress.Parse("192.168.1.50")),
        "A loopback-only root was incorrectly treated as permission to access the LAN.");
    Assert(!MediaHeaderProxy.IsAddressAllowed(lanRoot, "127.0.0.1", 8200, IPAddress.Loopback),
        "A private-LAN media source was allowed to reach a loopback service.");
    Assert(MediaHeaderProxy.IsAddressAllowed(ipv6LoopbackRoot, "::1", 8200, IPAddress.IPv6Loopback),
        "An IPv6 loopback media source could not reach its exact origin.");

    Console.WriteLine("PASS: public roots cannot reach private LAN destinations.");
    Console.WriteLine("PASS: explicitly selected LAN roots retain private IPv4/IPv6 source support.");
    Console.WriteLine("PASS: link-local and unrelated loopback services are blocked.");
}

static async Task RunRedirectToOtherLoopbackIsBlockedAsync()
{
    await using var blockedTarget = new OneShotHttpServer(_ =>
        Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nnope"));

    await using var redirectOrigin = new OneShotHttpServer(_ =>
    {
        string location = new Uri(blockedTarget.BaseUri, "private-service").AbsoluteUri;
        return Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\n" +
            "Location: " + location + "\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n\r\n");
    });

    using var proxy = new MediaHeaderProxy();
    Uri source = new(redirectOrigin.BaseUri, "redirect.m3u8");
    using var session = proxy.CreateSession(source, null);
    using var client = new HttpClient();
    using var response = await client.GetAsync(session.GetProxyUri(source));
    await redirectOrigin.RequestTask.WaitAsync(TimeSpan.FromSeconds(10));

    Assert(response.StatusCode == HttpStatusCode.BadGateway,
        "A redirect from the selected loopback origin to another local service was not blocked.");
    Assert(!blockedTarget.RequestTask.IsCompleted,
        "The proxy connected to the unrelated local service after a redirect.");

    Console.WriteLine("PASS: redirects to a different loopback service are blocked before connection.");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class GeneratedStream : Stream
{
    private readonly long _length;
    private long _position;

    public long BytesRead => _position;
    public GeneratedStream(long length) => _length = length;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int count = (int)Math.Min(buffer.Length, _length - _position);
        if (count > 0)
        {
            buffer.Span[..count].Fill(0x41);
            _position += count;
        }
        return ValueTask.FromResult(count);
    }
}

sealed class OneShotHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<string, byte[]> _responseFactory;
    private readonly CancellationTokenSource _lifetime = new();

    public Uri BaseUri { get; }
    public Task<string> RequestTask { get; }

    public OneShotHttpServer(Func<string, byte[]> responseFactory)
    {
        _responseFactory = responseFactory;
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        RequestTask = ServeOneAsync();
    }

    private async Task<string> ServeOneAsync()
    {
        using TcpClient client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
        using NetworkStream stream = client.GetStream();
        var bytes = new List<byte>(1024);
        byte[] one = new byte[1];

        while (bytes.Count < 32 * 1024)
        {
            int read = await stream.ReadAsync(one.AsMemory(), _lifetime.Token);
            if (read == 0) throw new EndOfStreamException("The proxy closed before sending its HTTP request.");
            bytes.Add(one[0]);
            int count = bytes.Count;
            if (count >= 4 && bytes[count - 4] == 13 && bytes[count - 3] == 10
                && bytes[count - 2] == 13 && bytes[count - 1] == 10)
                break;
        }

        if (bytes.Count >= 32 * 1024)
            throw new InvalidDataException("The test origin received oversized HTTP request headers.");

        string request = Encoding.ASCII.GetString(bytes.ToArray());
        byte[] response = _responseFactory(request);
        await stream.WriteAsync(response, _lifetime.Token);
        await stream.FlushAsync(_lifetime.Token);
        return request;
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _listener.Stop();
        try { await RequestTask; } catch { }
        _lifetime.Dispose();
    }
}
