using System.Net;
using System.Net.Sockets;

namespace NoMore2PmRush.Middleware;

/// <summary>
/// Restricts access to configured factory LAN / Wi-Fi IP ranges so off-site users
/// cannot grab clubhouse seats from on-site staff.
/// </summary>
public sealed class FactorySubnetMiddleware
{
    private readonly RequestDelegate _next;
    private readonly bool _enabled;
    private readonly bool _allowLocalhost;
    private readonly bool _allowOffsiteSimulation;
    private readonly List<CidrRange> _allowedRanges;

    public FactorySubnetMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next = next;
        _enabled = config.GetValue("FactoryNetwork:EnforceSubnetGuard", true);
        _allowLocalhost = config.GetValue("FactoryNetwork:AllowLocalhost", true);
        _allowOffsiteSimulation = config.GetValue("Demo:AllowOffsiteSimulation", true);

        var cidrs = config.GetSection("FactoryNetwork:AllowedCidrs").Get<string[]>()
                    ?? ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"];

        _allowedRanges = cidrs
            .Select(CidrRange.TryParse)
            .Where(r => r is not null)
            .Cast<CidrRange>()
            .ToList();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_enabled)
        {
            await _next(context);
            return;
        }

        // Allow interview demos to simulate an off-site request with a header toggle
        if (_allowOffsiteSimulation &&
            context.Request.Headers.TryGetValue("X-Demo-Offsite", out var offsiteVal) &&
            string.Equals(offsiteVal.ToString(), "true", StringComparison.OrdinalIgnoreCase))
        {
            await WriteBlockedAsync(context, "Simulated off-site IP (outside factory Wi-Fi)");
            return;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is null || !IsAllowed(remoteIp))
        {
            await WriteBlockedAsync(context, remoteIp?.ToString() ?? "unknown");
            return;
        }

        await _next(context);
    }

    private bool IsAllowed(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (_allowLocalhost && IPAddress.IsLoopback(ip))
        {
            return true;
        }

        return _allowedRanges.Any(range => range.Contains(ip));
    }

    private static async Task WriteBlockedAsync(HttpContext context, string clientIp)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Off-site access blocked. Please connect to Factory Wi-Fi or LAN to book clubhouse facilities.",
            clientIp
        });
    }

    private sealed class CidrRange
    {
        private readonly byte[] _networkBytes;
        private readonly int _prefixLength;

        private CidrRange(byte[] networkBytes, int prefixLength)
        {
            _networkBytes = networkBytes;
            _prefixLength = prefixLength;
        }

        public static CidrRange? TryParse(string cidr)
        {
            var parts = cidr.Split('/');
            if (parts.Length != 2 ||
                !IPAddress.TryParse(parts[0], out var ip) ||
                !int.TryParse(parts[1], out var prefix))
            {
                return null;
            }

            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var bytes = ip.GetAddressBytes();
            if (prefix < 0 || prefix > bytes.Length * 8) return null;

            return new CidrRange(bytes, prefix);
        }

        public bool Contains(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork && _networkBytes.Length == 4)
                return false;

            var target = ip.GetAddressBytes();
            if (target.Length != _networkBytes.Length) return false;

            var fullBytes = _prefixLength / 8;
            var remainingBits = _prefixLength % 8;

            for (var i = 0; i < fullBytes; i++)
            {
                if (target[i] != _networkBytes[i]) return false;
            }

            if (remainingBits > 0)
            {
                var mask = (byte)(0xFF << (8 - remainingBits));
                if ((target[fullBytes] & mask) != (_networkBytes[fullBytes] & mask))
                    return false;
            }

            return true;
        }
    }
}
