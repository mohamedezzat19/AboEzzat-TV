using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AboEzzatReceiver.Windows;

ReceiverTlsIdentityTests.Run();
ReceiverRequestAuthenticatorTests.Run();
ReceiverPairingStoreTests.Run();
ReceiverSecureRoutePolicyTests.Run();
RunSecureRoutePolicyIntegrationTests();
await RunPlaybackRequestGateTestsAsync();
await RunTcpRequestOrderingTestAsync();
await RunTlsListenerHandshakeTestAsync();
await RunAmbiguousHttpHeaderRejectionTestAsync();
await TcpAdmissionSaturationTests.RunAsync();
await RunBoundedPlaylistTestsAsync();
await RunHeaderAndRangeProxyTestAsync();
await RunHlsRewriteProxyTestAsync();
RunAddressPolicyTests();
await RunRedirectToOtherLoopbackIsBlockedAsync();

Console.WriteLine("All Windows receiver and MediaHeaderProxy regression checks passed.");


static void RunSecureRoutePolicyIntegrationTests()
{
    Assert(ReceiverSecureRoutePolicy.TryClassify("GET", "/?command=status", null, 0,
        out var statusKind, out var statusLimit, out var statusError)
        && statusKind == ReceiverSecureRouteKind.Diagnostics && statusLimit == 0 && statusError.Length == 0,
        "Pinned status probe route was not accepted.");
    Assert(ReceiverSecureRoutePolicy.TryClassify("GET", "/?command=ping", null, 0,
        out var pingKind, out _, out _) && pingKind == ReceiverSecureRouteKind.Diagnostics,
        "Pinned ping route was not accepted.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("GET", "/?command=status&url=https://evil.test", null, 0,
        out _, out _, out _), "Status route accepted extra query parameters.");
    Assert(ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "application/json; charset=utf-8", 64,
        out var pairKind, out var pairLimit, out _) && pairKind == ReceiverSecureRouteKind.Pairing
        && pairLimit == 1024, "Android-compatible POST /pair was rejected.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "/pair?code=12345678", "application/json", 64,
        out _, out _, out _), "Pairing code was accepted in the URL.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "text/plain", 64,
        out _, out _, out _), "Pairing accepted a non-JSON content type.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "/pair", "application/json", 1025,
        out _, out _, out _), "Pairing accepted an oversized payload.");
    Assert(ReceiverSecureRoutePolicy.TryClassify("POST", "/play", "application/json", 65536,
        out var playKind, out var playLimit, out _) && playKind == ReceiverSecureRouteKind.AuthenticatedCommand
        && playLimit == 65536, "Authenticated /play boundary was rejected.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "/play", "application/json", 65537,
        out _, out _, out _), "Authenticated /play accepted an oversized payload.");
    Assert(ReceiverSecureRoutePolicy.TryClassify("POST", "/queue", "application/json", 524288,
        out var queueKind, out var queueLimit, out _) && queueKind == ReceiverSecureRouteKind.AuthenticatedCommand
        && queueLimit == 524288, "Authenticated /queue boundary was rejected.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "/queue", "application/json", 524289,
        out _, out _, out _), "Authenticated /queue accepted an oversized payload.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("DELETE", "/play", "application/json", 0,
        out _, out _, out _), "Unsupported HTTP method was accepted.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "//pair", "application/json", 20,
        out _, out _, out _), "Network-path request target was accepted.");
    Assert(!ReceiverSecureRoutePolicy.TryClassify("POST", "/play#fragment", "application/json", 20,
        out _, out _, out _), "Fragment-bearing request target was accepted.");
    Console.WriteLine("PASS: 14 secure Cast route-policy assertions cover pairing, status, methods, canonical paths, and body limits.");
}

static async Task RunPlaybackRequestGateTestsAsync()
{
    var gate = new PlaybackRequestGate();
    int firstVideo = gate.BeginRequest();
    int secondVideo = gate.BeginRequest();
    Assert(firstVideo != 0 && secondVideo != 0, "Request generations must never be zero.");
    Assert(!gate.IsCurrent(firstVideo), "A delayed first-video continuation remained valid.");
    Assert(gate.IsCurrent(secondVideo), "The newest video request was not current.");

    int committed = 0;
    Assert(!gate.TryCommit(firstVideo, () => committed++), "A stale video generation committed.");
    Assert(committed == 0, "A stale commit executed its callback.");
    Assert(gate.TryCommit(secondVideo, () => committed++), "The current generation could not commit.");
    Assert(committed == 1, "The current commit callback did not run exactly once.");

    int afterInvalidate = gate.Invalidate();
    Assert(afterInvalidate != secondVideo, "Invalidation did not advance the generation.");
    Assert(!gate.IsCurrent(secondVideo), "Stop/Home did not invalidate the pending video.");
    Assert(!gate.TryCommit(secondVideo, () => committed++), "An invalidated video committed.");
    Assert(committed == 1, "Invalidated callback changed player state.");

    int imageRequest = gate.BeginRequest();
    int laterVideo = gate.BeginRequest();
    Assert(!gate.IsCurrent(imageRequest), "A delayed image remained valid after a newer video.");
    Assert(gate.IsCurrent(laterVideo), "The newest video was not current after image replacement.");
    Assert(!gate.TryCommit(imageRequest, () => committed++), "A stale image attached after a video.");
    Assert(gate.TryCommit(laterVideo, () => committed++), "The latest video could not attach.");
    Assert(committed == 2, "Latest video callback count was incorrect.");

    Assert(!gate.IsCurrent(0), "Generation zero must never be current.");
    Assert(!gate.TryCommit(0, () => committed++), "Generation zero must never commit.");
    Assert(!gate.IsCurrent(-1), "Negative generations must never be current.");
    Assert(!gate.TryCommit(-1, () => committed++), "Negative generations must never commit.");

    int repeatedInvalidationA = gate.Invalidate();
    int repeatedInvalidationB = gate.Invalidate();
    Assert(repeatedInvalidationB != repeatedInvalidationA, "Repeated invalidation did not advance.");
    Assert(!gate.TryCommit(repeatedInvalidationA, () => committed++), "An older invalidation token committed.");
    Assert(gate.TryCommit(repeatedInvalidationB, () => committed++), "The newest invalidation token could not commit.");

    int beforeConcurrentCommit = gate.BeginRequest();
    using var entered = new ManualResetEventSlim(false);
    using var release = new ManualResetEventSlim(false);
    Task<bool> commitTask = Task.Run(() => gate.TryCommit(beforeConcurrentCommit, () =>
    {
        entered.Set();
        if (!release.Wait(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Test commit callback was not released.");
        committed++;
    }));
    Assert(entered.Wait(TimeSpan.FromSeconds(5)), "Concurrent commit callback did not start.");
    Task<int> newerRequestTask = Task.Run(gate.BeginRequest);
    await Task.Delay(60);
    Assert(!newerRequestTask.IsCompleted, "A newer generation crossed an in-progress atomic commit.");
    release.Set();
    Assert(await commitTask, "The in-progress current commit unexpectedly failed.");
    int concurrentNewer = await newerRequestTask;
    Assert(gate.IsCurrent(concurrentNewer), "The request arriving after commit did not become current.");
    Assert(!gate.TryCommit(beforeConcurrentCommit, () => committed++),
        "A commit from before the concurrent newer request was accepted.");

    int finalGeneration = gate.BeginRequest();
    int callbackCount = 0;
    Assert(gate.TryCommit(finalGeneration, () => callbackCount++), "Final current generation did not commit.");
    Assert(gate.TryCommit(finalGeneration, () => callbackCount++), "A still-current generation could not commit twice.");
    Assert(callbackCount == 2, "Repeated valid commits were not executed exactly twice.");
    Assert(committed == 4, "Unexpected callback count in generation ordering tests.");

    Console.WriteLine("PASS: playback generation gate rejects stale video/image commits and atomically serializes source attachment against newer requests.");
    Console.WriteLine("PASS: 32 playback gate assertions cover invalidation, zero/negative tokens, repeated requests, and concurrent commit ordering.");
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
    Assert(newestContext.Request.RawTarget == "/?url=https%3A%2F%2Fmedia.example%2Fnew.mp4",
        "The HTTP parser did not preserve the exact encoded request target for HMAC signing.");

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


static async Task RunTlsListenerHandshakeTestAsync()
{
    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=AboEzzat Receiver Test", key, HashAlgorithmName.SHA256);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
        new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
    using X509Certificate2 generated = request.CreateSelfSigned(
        DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(2));
    byte[] pfx = generated.Export(X509ContentType.Pkcs12);
    using X509Certificate2 certificate = new(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    CryptographicOperations.ZeroMemory(pfx);

    using var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();

    using var listener = new TcpHttpListener(certificate);
    listener.Prefixes.Add($"https://+:{port}/");
    listener.Start();

    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    await WaitForAcceptedSequenceAsync(listener, 1);
    using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
    try
    {
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "AboEzzat Receiver Test",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, new CancellationTokenSource(TimeSpan.FromSeconds(8)).Token);
    }
    catch (Exception ex)
    {
        await Task.Delay(50);
        throw new InvalidOperationException(
            "TLS listener handshake failed. Server parser: " + (listener.LastParseError?.ToString() ?? "none"), ex);
    }

    const string rawTarget = "/play?source=cast%2Fmobile&token=a%2Fb";
    const string bodyText = "{\"url\":\"https://media.example/new.mp4\",\"command\":\"play\"}";
    byte[] body = Encoding.UTF8.GetBytes(bodyText);
    string nonce = "0123456789abcdef0123456789abcdef";
    string signature = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklm";
    string wireHeaders =
        $"POST {rawTarget} HTTP/1.1\r\n" +
        $"Host: 127.0.0.1:{port}\r\n" +
        "Content-Type: application/json; charset=utf-8\r\n" +
        $"Content-Length: {body.Length}\r\n" +
        "X-AboEzzat-Time: 1798850000000\r\n" +
        $"X-AboEzzat-Nonce: {nonce}\r\n" +
        $"X-AboEzzat-Signature: {signature}\r\n" +
        "X-AboEzzat-Client: 123e4567-e89b-12d3-a456-426614174000\r\n" +
        "Connection: close\r\n\r\n";
    await tls.WriteAsync(Encoding.ASCII.GetBytes(wireHeaders));
    await tls.WriteAsync(body);
    await tls.FlushAsync();

    TcpHttpListenerContext context;
    try { context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            "TLS request was not parsed. Server parser: " + (listener.LastParseError?.ToString() ?? "none"), ex);
    }

    Assert(context.Request.Url.Scheme == "https", "TLS listener did not mark the request as HTTPS.");
    Assert(context.Request.IsSecure, "TLS request security flag was not set.");
    Assert(context.Request.HttpMethod == "POST", "TLS parser changed the HTTP method.");
    Assert(context.Request.RawTarget == rawTarget, "TLS listener changed the raw encoded request target.");
    Assert(context.Request.RawTarget.Contains("%2F", StringComparison.Ordinal), "Encoded slash was normalized.");
    Assert(context.Request.RawTarget.Contains("token=a%2Fb", StringComparison.Ordinal), "Encoded query value was normalized.");
    Assert(context.Request.ContentType == "application/json; charset=utf-8", "Content-Type metadata was lost.");
    Assert(context.Request.Headers.TryGetValue("X-AboEzzat-Time", out var timestamp)
        && timestamp == "1798850000000", "Signed timestamp header was not preserved.");
    Assert(context.Request.Headers.TryGetValue("X-AboEzzat-Nonce", out var parsedNonce)
        && parsedNonce == nonce, "Signed nonce header was not preserved.");
    Assert(context.Request.Headers.TryGetValue("X-AboEzzat-Signature", out var parsedSignature)
        && parsedSignature == signature, "HMAC signature header was not preserved.");
    Assert(context.Request.Headers.TryGetValue("X-AboEzzat-Client", out var clientId)
        && clientId == "123e4567-e89b-12d3-a456-426614174000", "Client identity header was not preserved.");
    Assert(context.Request.Headers.TryGetValue("Host", out var host) && host == $"127.0.0.1:{port}",
        "Host header was not preserved.");
    Assert(context.Request.Body.Length == body.Length, "Raw request body length changed.");
    Assert(context.Request.Body.Span.SequenceEqual(body), "Raw request body bytes changed.");
    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8, leaveOpen: true))
        Assert(await reader.ReadToEndAsync() == bodyText, "Compatibility InputStream no longer exposes the request body.");
    Assert(context.Request.QueryString["source"] == "cast/mobile", "Decoded query string compatibility changed.");
    Assert(context.Request.QueryString["token"] == "a/b", "Decoded query parameter compatibility changed.");
    Assert(tls.SslProtocol is SslProtocols.Tls12 or SslProtocols.Tls13,
        "TLS listener negotiated an unsupported protocol.");

    context.Response.StatusCode = 204;
    context.Response.Close();
    byte[] response = new byte[512];
    int read = await tls.ReadAsync(response.AsMemory(), new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
    string responseText = Encoding.ASCII.GetString(response, 0, read);
    Assert(responseText.StartsWith("HTTP/1.1 204 No Content", StringComparison.Ordinal),
        "TLS listener did not return its HTTP response through the encrypted stream.");

    Console.WriteLine("PASS: HTTPS listener completes TLS 1.2/1.3 handshake and serves requests over SslStream.");
    Console.WriteLine("PASS: 19 TLS metadata assertions preserve raw target, signed headers, JSON bytes, query compatibility, and secure transport state.");
}

static async Task RunAmbiguousHttpHeaderRejectionTestAsync()
{
    using var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();

    using var listener = new TcpHttpListener();
    listener.Prefixes.Add($"http://+:{port}/");
    listener.Start();

    async Task SendAsync(long sequence, string headers)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        string request = $"GET /probe?seq={sequence} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{headers}Connection: close\r\n\r\n";
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));
        await WaitForAcceptedSequenceAsync(listener, sequence);
    }

    await SendAsync(1, "X-AboEzzat-Time: 100\r\nX-AboEzzat-Time: 101\r\n");
    await SendAsync(2, "Content-Length: 0\r\nContent-Length: 0\r\n");
    await SendAsync(3, "Transfer-Encoding: chunked\r\n");
    await SendAsync(4, "Host: attacker.example\r\n");

    using var validClient = new TcpClient();
    await validClient.ConnectAsync(IPAddress.Loopback, port);
    await WaitForAcceptedSequenceAsync(listener, 5);
    await validClient.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
        $"GET /probe?seq=5 HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n"));

    TcpHttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(context.AcceptSequence == 5, "An ambiguous request was allowed through ahead of the valid request.");
    Assert(context.Request.RawTarget == "/probe?seq=5", "Valid request target changed after malformed requests.");
    context.Response.Close();

    Console.WriteLine("PASS: duplicate Cast authentication headers are rejected.");
    Console.WriteLine("PASS: duplicate Content-Length headers are rejected.");
    Console.WriteLine("PASS: unsupported Transfer-Encoding is rejected without blocking later clients.");
    Console.WriteLine("PASS: duplicate Host headers are rejected.");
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
