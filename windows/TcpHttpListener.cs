using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace AboEzzatReceiver.Windows;

internal sealed class TcpHttpListener : IDisposable
{
    private const int MaxConcurrentRequestParsers = 8;
    private const int PendingClientCapacity = 32;
    private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(15);
    private readonly List<string> _prefixes = new();
    private readonly Channel<AcceptedClient> _acceptedClients =
        Channel.CreateBounded<AcceptedClient>(new BoundedChannelOptions(PendingClientCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private readonly Channel<TcpHttpListenerContext> _readyContexts =
        Channel.CreateBounded<TcpHttpListenerContext>(new BoundedChannelOptions(PendingClientCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    private TcpListener? _tcp;
    private readonly X509Certificate2? _serverCertificate;
    private CancellationTokenSource? _lifetime;
    private Task? _acceptTask;
    private Task[] _parserTasks = Array.Empty<Task>();
    private long _acceptedSequence;
    private volatile bool _isListening;
    public PrefixCollection Prefixes { get; }
    public bool IsListening => _isListening;
    public long LastAcceptedSequence => Interlocked.Read(ref _acceptedSequence);
    internal Exception? LastParseError { get; private set; }
    private sealed record AcceptedClient(TcpClient Client, long Sequence);
    public TcpHttpListener(X509Certificate2? serverCertificate = null)
    { _serverCertificate = serverCertificate; Prefixes = new PrefixCollection(_prefixes); }

    public void Start()
    {
        if (_prefixes.Count == 0) throw new InvalidOperationException("No HTTP prefix configured.");
        string normalizedPrefix = _prefixes[0]
            .Replace("://+:", "://0.0.0.0:", StringComparison.OrdinalIgnoreCase)
            .Replace("://*:", "://0.0.0.0:", StringComparison.OrdinalIgnoreCase);
        var prefix = new Uri(normalizedPrefix, UriKind.Absolute);
        if (prefix.Scheme != Uri.UriSchemeHttp && prefix.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Only HTTP and HTTPS listener prefixes are supported.");
        if (prefix.Scheme == Uri.UriSchemeHttps && _serverCertificate is null)
            throw new InvalidOperationException("An HTTPS listener requires a server certificate.");
        _tcp = new TcpListener(IPAddress.Any, prefix.Port);
        _tcp.Start();
        _lifetime = new CancellationTokenSource();
        _isListening = true;
        var token = _lifetime.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(token));
        _parserTasks = Enumerable.Range(0, MaxConcurrentRequestParsers)
            .Select(_ => Task.Run(() => ParseWorkerAsync(token))).ToArray();
        _ = CompleteReadyContextsAsync();
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && IsListening)
            {
                var client = await _tcp!.AcceptTcpClientAsync(token).ConfigureAwait(false);
                client.NoDelay = true;
                long sequence = Interlocked.Increment(ref _acceptedSequence);
                if (!TryEnqueueNewestClient(new AcceptedClient(client, sequence)))
                {
                    client.Dispose();
                    System.Diagnostics.Debug.WriteLine(
                        $"HTTP connection rejected (queue unavailable during shutdown, client {sequence}).");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _isListening = false;
            System.Diagnostics.Debug.WriteLine($"HTTP accept loop stopped: {ex.Message}");
        }
        finally { _acceptedClients.Writer.TryComplete(); }
    }

    // Preserve the newest incoming request when the pending-client queue is saturated.
    // Only queued (not currently parsing) clients are evicted; parser workers keep their
    // active sockets. Every evicted socket is disposed immediately to avoid leaking handles.
    private bool TryEnqueueNewestClient(AcceptedClient newest)
    {
        if (_acceptedClients.Writer.TryWrite(newest))
            return true;

        if (_acceptedClients.Reader.TryRead(out var oldestPending))
        {
            try { oldestPending.Client.Dispose(); } catch { }
            System.Diagnostics.Debug.WriteLine(
                $"HTTP pending request superseded by newer client {newest.Sequence} (dropped {oldestPending.Sequence}).");

            // The accept loop is the sole writer. A parser may have freed another slot
            // concurrently, but no other producer can consume the slot we just opened.
            return _acceptedClients.Writer.TryWrite(newest);
        }

        // A parser may have freed capacity between the initial TryWrite and TryRead.
        return _acceptedClients.Writer.TryWrite(newest);
    }

    private async Task ParseWorkerAsync(CancellationToken token)
    {
        try
        {
            await foreach (var accepted in _acceptedClients.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                TcpHttpListenerContext? context = null;
                try
                {
                    context = await ReadContextAsync(accepted.Client, accepted.Sequence, token, _serverCertificate).ConfigureAwait(false);
                    await _readyContexts.Writer.WriteAsync(context, token).ConfigureAwait(false);
                    context = null;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    try { context?.Response.Close(); } catch { }
                    accepted.Client.Dispose();
                    break;
                }
                catch (Exception ex)
                {
                    LastParseError = ex;
                    try { context?.Response.Close(); } catch { }
                    accepted.Client.Dispose();
                    System.Diagnostics.Debug.WriteLine(
                        $"HTTP request parse failed (client {accepted.Sequence}): {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task CompleteReadyContextsAsync()
    {
        try
        {
            if (_acceptTask is not null) await _acceptTask.ConfigureAwait(false);
            if (_parserTasks.Length > 0) await Task.WhenAll(_parserTasks).ConfigureAwait(false);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"HTTP parser shutdown: {ex.Message}"); }
        finally { _readyContexts.Writer.TryComplete(); }
    }

    public async Task<TcpHttpListenerContext> GetContextAsync()
    {
        if (_lifetime is null) throw new InvalidOperationException("Receiver is not listening.");
        return await _readyContexts.Reader.ReadAsync(_lifetime.Token).ConfigureAwait(false);
    }

    private static bool IsHttpToken(string value)
        => !string.IsNullOrEmpty(value) && value.All(ch =>
            char.IsAsciiLetterOrDigit(ch) || "!#$%&'*+-.^_`|~".Contains(ch));

    private static async Task<TcpHttpListenerContext> ReadContextAsync(
        TcpClient client, long acceptSequence, CancellationToken serverToken, X509Certificate2? serverCertificate)
    {
        try
        {
            client.NoDelay = true;
            Stream stream = client.GetStream();
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            requestTimeout.CancelAfter(RequestReadTimeout);
            var requestToken = requestTimeout.Token;
            if (serverCertificate is not null)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, requestToken).ConfigureAwait(false);
                stream = tls;
            }
            var headerBytes = new List<byte>(1024);
            var one = new byte[1];
            while (headerBytes.Count < 32768)
            {
                int read = await stream.ReadAsync(one.AsMemory(0, 1), requestToken).ConfigureAwait(false);
                if (read == 0) throw new IOException("Client closed before sending HTTP headers.");
                headerBytes.Add(one[0]);
                int n = headerBytes.Count;
                if (n >= 4 && headerBytes[n - 4] == 13 && headerBytes[n - 3] == 10
                    && headerBytes[n - 2] == 13 && headerBytes[n - 1] == 10) break;
            }
            if (headerBytes.Count >= 32768) throw new InvalidDataException("HTTP headers are too large.");
            string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.None);
            var requestLine = lines[0].Split(' ', 3);
            if (requestLine.Length != 3 || !IsHttpToken(requestLine[0])
                || (requestLine[2] != "HTTP/1.1" && requestLine[2] != "HTTP/1.0"))
                throw new InvalidDataException("Invalid HTTP request line.");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                bool securityHeader = name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("X-AboEzzat-", StringComparison.OrdinalIgnoreCase);
                if (securityHeader && headers.ContainsKey(name))
                    throw new InvalidDataException("Duplicate security-sensitive HTTP header.");
                headers[name] = value;
            }
            if (headers.ContainsKey("Transfer-Encoding"))
                throw new InvalidDataException("Transfer-Encoding is not supported.");
            int contentLength = 0;
            if (headers.TryGetValue("Content-Length", out var length)
                && (length.Length == 0 || length.Any(ch => ch is < '0' or > '9')
                    || !int.TryParse(length, out contentLength) || contentLength < 0 || contentLength > 1_048_576))
                throw new InvalidDataException("Invalid HTTP content length.");
            var body = new byte[contentLength];
            int offset = 0;
            while (offset < body.Length)
            {
                int read = await stream.ReadAsync(body.AsMemory(offset, body.Length - offset), requestToken)
                    .ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Incomplete HTTP request body.");
                offset += read;
            }
            string host = headers.TryGetValue("Host", out var h)
                ? h : $"127.0.0.1:{((IPEndPoint)client.Client.LocalEndPoint!).Port}";
            if (requestLine[1].Length == 0 || requestLine[1][0] != '/'
                || requestLine[1].StartsWith("//", StringComparison.Ordinal)
                || requestLine[1].Any(char.IsControl))
                throw new InvalidDataException("Only origin-form HTTP request targets are accepted.");
            string scheme = serverCertificate is null ? Uri.UriSchemeHttp : Uri.UriSchemeHttps;
            var uri = new Uri(new Uri($"{scheme}://{host}"), requestLine[1]);
            var request = new TcpHttpListenerRequest(requestLine[0], requestLine[1], uri, body,
                headers.TryGetValue("Content-Type", out var ct) ? ct : null, headers,
                serverCertificate is not null);
            return new TcpHttpListenerContext(request, new TcpHttpListenerResponse(client, stream), acceptSequence);
        }
        catch { client.Dispose(); throw; }
    }

    public void Stop()
    {
        _isListening = false;
        try { _lifetime?.Cancel(); } catch { }
        try { _tcp?.Stop(); } catch { }
        while (_acceptedClients.Reader.TryRead(out var accepted)) accepted.Client.Dispose();
        while (_readyContexts.Reader.TryRead(out var context))
        { try { context.Response.Close(); } catch { } }
    }
    public void Close() => Stop();
    public void Dispose() => Stop();

    internal sealed class PrefixCollection
    {
        private readonly List<string> _items;
        internal PrefixCollection(List<string> items) => _items = items;
        public void Add(string prefix) => _items.Add(prefix);
    }
}

internal sealed class TcpHttpListenerContext
{
    public TcpHttpListenerRequest Request { get; }
    public TcpHttpListenerResponse Response { get; }
    public long AcceptSequence { get; }
    internal TcpHttpListenerContext(TcpHttpListenerRequest request, TcpHttpListenerResponse response, long acceptSequence)
    { Request = request; Response = response; AcceptSequence = acceptSequence; }
}

internal sealed class TcpHttpListenerRequest
{
    public string HttpMethod { get; }
    public Uri Url { get; }
    // Keep the exact origin-form target for HMAC canonicalization. Never rebuild it from Uri.
    public string RawTarget { get; }
    public Stream InputStream { get; }
    public Encoding ContentEncoding { get; } = Encoding.UTF8;
    public NameValueCollection QueryString { get; } = new();
    public IReadOnlyDictionary<string, string> Headers { get; }
    public ReadOnlyMemory<byte> Body { get; }
    public string? ContentType { get; }
    public bool IsSecure { get; }

    internal TcpHttpListenerRequest(string method, string rawTarget, Uri url, byte[] body,
        string? contentType, IReadOnlyDictionary<string, string> headers, bool isSecure)
    {
        HttpMethod = method;
        RawTarget = rawTarget;
        Url = url;
        Body = body.ToArray();
        InputStream = new MemoryStream(body, writable: false);
        ContentType = contentType;
        Headers = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(
            headers.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
        IsSecure = isSecure;
        foreach (var pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            string key = Decode(parts[0]);
            string value = parts.Length > 1 ? Decode(parts[1]) : "";
            QueryString.Add(key, value);
        }
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace("+", " "));
}

internal sealed class TcpHttpListenerResponse
{
    private readonly TcpClient _client;
    private readonly Stream _transport;
    private bool _closed;
    public int StatusCode { get; set; } = 200;
    public string ContentType { get; set; } = "text/plain; charset=utf-8";
    public long ContentLength64 { get; set; } = -1;
    public Stream OutputStream { get; } = new MemoryStream();
    internal TcpHttpListenerResponse(TcpClient client, Stream transport)
    { _client = client; _transport = transport; }
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            var body = ((MemoryStream)OutputStream).ToArray();
            string reason = StatusCode switch
            {
                200 => "OK", 204 => "No Content", 400 => "Bad Request",
                401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
                413 => "Payload Too Large", 429 => "Too Many Requests",
                500 => "Internal Server Error", 503 => "Service Unavailable",
                _ => "Response"
            };
            string headers = $"HTTP/1.1 {StatusCode} {reason}\r\nContent-Type: {ContentType}\r\nContent-Length: {body.Length}\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type, X-AboEzzat-Time, X-AboEzzat-Nonce, X-AboEzzat-Signature, X-AboEzzat-Client\r\nConnection: close\r\n\r\n";
            byte[] head = Encoding.ASCII.GetBytes(headers);
            _transport.Write(head, 0, head.Length);
            if (body.Length > 0) _transport.Write(body, 0, body.Length);
            _transport.Flush();
        }
        catch { }
        finally { OutputStream.Dispose(); _transport.Dispose(); _client.Dispose(); }
    }
}