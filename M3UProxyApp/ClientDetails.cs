using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp;

internal sealed record ClientDetails(string IpAddress, string UserAgent)
{
    public static ClientDetails FromRequest(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        var clientIp = address?.IsIPv4MappedToIPv6 is true ? address.MapToIPv4().ToString() : address?.ToString() ?? "unknown";
        var userAgent = context.Request.Headers.UserAgent.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(userAgent))
        {
            userAgent = "unknown";
        }

        return new ClientDetails(clientIp, userAgent.Length > 512 ? userAgent[..512] + "..." : userAgent);
    }
}
