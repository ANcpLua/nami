using System.Net;
using System.Net.Sockets;

namespace Nami.Tests;

/// <summary>
///     Loopback ports for listeners that another process, or a host in this one, opens a moment later, where port 0
///     does not do: the listener has to be told its port.
/// </summary>
internal static class LoopbackPort
{
    // Below the ports the system hands out by itself, for port 0 and for every outgoing connection: from 32768 on
    // Linux, from 49152 on macOS. A port of that range that was free when a test asked could be taken before the
    // listener bound it: "address already in use" for 35427 and 38231 in two runs on CI on 2026-12-15.
    private const int First = 20_000;
    private const int Count = 12_000;

    // Test processes side by side start at different places; within one, no port is given out twice until all were.
    private static int s_last = Environment.ProcessId * 97;

    /// <summary>A port on which nothing listens, and which no other caller in this process gets.</summary>
    internal static int Next()
    {
        for (var attempt = 0; attempt < Count; attempt++)
        {
            var port = First + (int)((uint)Interlocked.Increment(ref s_last) % Count);
            if (IsFree(port)) return port;
        }

        throw new InvalidOperationException($"Every loopback port from {First} to {First + Count - 1} is in use.");
    }

    private static bool IsFree(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return false;
        }
    }
}
