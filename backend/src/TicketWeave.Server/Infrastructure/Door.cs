using System.Net;
using System.Net.Sockets;

namespace TicketWeave.Server.Infrastructure;

/// <summary>
/// Passes connections on to the server and understands nothing of what is in them. Docker Desktop publishes ports only for
/// containers that can also reach the internet. This one has the port and no secrets, so that the server needs neither.
/// </summary>
public static class Door
{
    private const int Most = 512;
    /// <summary>Longer than the server itself waits, so this only ends what the server can no longer end.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(3);

    public static async Task RunAsync(int listen, string host, int port, CancellationToken stop, TimeSpan? idle = null, int most = Most)
    {
        using var listener = new TcpListener(IPAddress.Any, listen);
        listener.Start();
        using var places = new SemaphoreSlim(most);
        try
        {
            while (true)
            {
                await places.WaitAsync(stop);
                Socket client;
                try { client = await listener.AcceptSocketAsync(stop); }
                catch (SocketException)
                {
                    // That one hung up already. Or this machine has run out of something, and then a pause helps.
                    places.Release();
                    await Task.Delay(50, stop);
                    continue;
                }
                _ = PassAsync(client, host, port, idle ?? Longest, stop).ContinueWith(_ => { try { places.Release(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task PassAsync(Socket client, string host, int port, TimeSpan idle, CancellationToken stop)
    {
        using var _ = client;
        using var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            client.NoDelay = server.NoDelay = true;
            using (var patience = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                patience.CancelAfter(TimeSpan.FromSeconds(5));
                await server.ConnectAsync(host, port, patience.Token);
            }
            using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
            end.CancelAfter(idle);
            await Task.WhenAll(CopyAsync(client, server, idle, end), CopyAsync(server, client, idle, end));
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>An orderly end lets the other direction finish. An error ends both. Every byte in either direction buys new time.</summary>
    private static async Task CopyAsync(Socket from, Socket to, TimeSpan idle, CancellationTokenSource end)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            for (int count; (count = await from.ReceiveAsync(buffer, end.Token)) > 0;)
                for (var sent = 0; sent < count; end.CancelAfter(idle)) sent += await to.SendAsync(buffer.AsMemory(sent, count - sent), end.Token);
            to.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { await end.CancelAsync(); }
    }

    /// <summary>For the health check. Whether the server itself is well is checked there.</summary>
    public static async Task<bool> IsOpenAsync(int port)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await socket.ConnectAsync(IPAddress.Loopback, port, patience.Token); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
    }
}
