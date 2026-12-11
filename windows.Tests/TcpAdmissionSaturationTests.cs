using System.Net;
using System.Net.Sockets;
using System.Text;
using AboEzzatReceiver.Windows;

internal static class TcpAdmissionSaturationTests
{
    public static async Task RunAsync()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        using var listener = new TcpHttpListener();
        listener.Prefixes.Add($"http://+:{port}/");
        listener.Start();

        var stalledClients = new List<TcpClient>();
        try
        {
            // Occupy all eight parser workers with incomplete headers.
            for (int i = 0; i < 8; i++)
            {
                var client = new TcpClient();
                stalledClients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port);
                await WaitForAcceptedSequenceAsync(listener, i + 1);
                byte[] partial = Encoding.ASCII.GetBytes(
                    $"GET /?url=https%3A%2F%2Fmedia.example%2Fstalled-{i}.mp4 HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{port}\r\n");
                await client.GetStream().WriteAsync(partial);
            }

            // Fill all 32 pending accepted-client slots behind the occupied workers.
            for (int i = 0; i < 32; i++)
            {
                var client = new TcpClient();
                stalledClients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port);
                await WaitForAcceptedSequenceAsync(listener, 9 + i);
            }

            using var newestClient = new TcpClient();
            await newestClient.ConnectAsync(IPAddress.Loopback, port);
            await WaitForAcceptedSequenceAsync(listener, 41);

            // Current documented policy rejects the newest socket when the bounded
            // accepted-client queue is full. This test captures the gap explicitly;
            // the future admission-policy fix must change this assertion.
            bool newestWasRejected = await ObservePeerCloseAsync(newestClient, TimeSpan.FromSeconds(3));
            Assert(newestWasRejected,
                "Expected the current full-queue policy to reject the newest socket; admission policy changed.");

            Console.WriteLine("KNOWN GAP: newest media socket is rejected when all 8 parsers and 32 pending slots are occupied.");
        }
        finally
        {
            foreach (var client in stalledClients)
            {
                try { client.Dispose(); } catch { }
            }
            listener.Stop();
        }
    }

    private static async Task WaitForAcceptedSequenceAsync(TcpHttpListener listener, long expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (listener.LastAcceptedSequence < expected)
            await Task.Delay(10, timeout.Token);
    }

    private static async Task<bool> ObservePeerCloseAsync(TcpClient client, TimeSpan timeout)
    {
        try
        {
            using var cancellation = new CancellationTokenSource(timeout);
            byte[] buffer = new byte[1];
            int read = await client.GetStream().ReadAsync(buffer.AsMemory(), cancellation.Token);
            return read == 0;
        }
        catch (IOException) { return true; }
        catch (SocketException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
