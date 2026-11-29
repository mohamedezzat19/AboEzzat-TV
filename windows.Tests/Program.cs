using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using AboEzzatReceiver.Windows;

await RunBoundedPlaylistTestsAsync();
await RunHeaderAndRangeProxyTestAsync();
await RunHlsRewriteProxyTestAsync();

Console.WriteLine("All MediaHeaderProxy regression checks passed.");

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
