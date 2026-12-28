using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace BaoMiHuaPlus.Services;

internal static class PosterHttp
{
    internal static SocketsHttpHandler CreateHandler(bool useProxy) => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        UseProxy = useProxy,
        Proxy = useProxy ? HttpClient.DefaultProxy : null,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(3),
        MaxConnectionsPerServer = 8,
        // Only customize the direct TCP connection. Both routes use platform TLS validation.
        ConnectCallback = useProxy ? null : ConnectIpv4PreferredAsync
    };

    private static async ValueTask<Stream> ConnectIpv4PreferredAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
        // Put IPv4 first, IPv6 as fallback
        var ordered = addresses
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        Exception? lastError = null;
        foreach (var ip in ordered)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                using var perIpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perIpCts.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(ip, ctx.DnsEndPoint.Port, perIpCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
                if (ct.IsCancellationRequested) throw;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }
}
