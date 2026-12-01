using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using PulseBoard.Domain;

namespace PulseBoard.Infrastructure.Probing;

public sealed class ProbeOptions
{
    /// <summary>Allow probing loopback/private networks. Development only — otherwise this is an SSRF hole.</summary>
    public bool AllowPrivateNetworks { get; set; }
    public string UserAgent { get; set; } = "PulseBoard/1.0 (+uptime monitor)";
}

public interface IProbe
{
    Task<ProbeOutcome> RunAsync(UptimeMonitor monitor, CancellationToken ct);
}

/// <summary>Sends one HTTP request and turns whatever happens into a <see cref="ProbeOutcome"/>.</summary>
public sealed class HttpProbe(HttpClient http, IOptions<ProbeOptions> options) : IProbe
{
    public const string ClientName = "probe";

    public async Task<ProbeOutcome> RunAsync(UptimeMonitor monitor, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(monitor.TimeoutSeconds));

        using var request = new HttpRequestMessage(
            monitor.Method == ProbeMethod.Head ? HttpMethod.Head : HttpMethod.Get, monitor.Url);
        request.Headers.UserAgent.ParseAdd(options.Value.UserAgent);

        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var ms = (int)sw.ElapsedMilliseconds;
            var code = (int)response.StatusCode;
            return monitor.IsHealthyStatus(code)
                ? new Healthy(code, ms)
                : new Unhealthy(code, ms, $"HTTP {code} {response.ReasonPhrase}".Trim());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Unhealthy(null, (int)sw.ElapsedMilliseconds, $"Timed out after {monitor.TimeoutSeconds}s");
        }
        catch (HttpRequestException ex)
        {
            return new Unhealthy(null, (int)sw.ElapsedMilliseconds, Describe(ex));
        }
    }

    private static string Describe(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "DNS lookup failed",
        HttpRequestError.ConnectionError when ex.InnerException is BlockedAddressException b => b.Message,
        HttpRequestError.ConnectionError => "Connection failed",
        HttpRequestError.SecureConnectionError => "TLS handshake failed",
        _ => ex.Message,
    };

    /// <summary>
    /// Socket handler that refuses to connect to private, loopback and link-local addresses.
    /// The check runs after DNS resolution, at connect time, so DNS rebinding can't bypass it.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(ProbeOptions options) => new()
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (ctx, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
            var allowed = options.AllowPrivateNetworks ? addresses : addresses.Where(a => !IsPrivate(a)).ToArray();
            if (allowed.Length == 0)
                throw new BlockedAddressException($"Blocked: {ctx.DnsEndPoint.Host} resolves to a private address");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast;

        var b = ip.GetAddressBytes();
        return b[0] switch
        {
            10 or 127 or 0 => true,
            172 => b[1] is >= 16 and <= 31,
            192 => b[1] == 168,
            169 => b[1] == 254,                 // link-local, incl. cloud metadata 169.254.169.254
            100 => b[1] is >= 64 and <= 127,    // carrier-grade NAT
            >= 224 => true,                     // multicast + reserved
            _ => false,
        };
    }
}

public sealed class BlockedAddressException(string message) : Exception(message);
