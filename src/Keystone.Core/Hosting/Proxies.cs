using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Keystone.Core.Hosting;

/// <summary>
/// Keystone:Proxies. Which proxies (CDN, load balancer, ingress) may tell the app the visitor's address, scheme and host
/// through X-Forwarded-For / -Proto / -Host. Only those are believed: anyone else could fake them to dodge rate limits,
/// pose as another site or break personalization. With nothing set, only the local machine counts (development).
/// </summary>
public sealed class ProxyOptions
{
    /// <summary>Proxy IP addresses, such as 10.0.0.4.</summary>
    public List<string> KnownProxies { get; set; } = [];
    /// <summary>Proxy networks in CIDR form, such as 10.0.0.0/8 (a load balancer subnet) or a CDN's published ranges.</summary>
    public List<string> KnownNetworks { get; set; } = [];
    /// <summary>
    /// Believe the headers from any address. Only safe when the app can't be reached except through the proxy
    /// (private network, firewall allowing only the proxy), because otherwise anyone can send them.
    /// </summary>
    public bool TrustAll { get; set; }
    /// <summary>How many proxies in a row to unwrap (CDN → load balancer = 2).</summary>
    public int ForwardLimit { get; set; } = 1;
    /// <summary>Host names X-Forwarded-Host may carry (empty = any). Wildcards like *.example.com are allowed.</summary>
    public List<string> AllowedHosts { get; set; } = [];
}

public static class ProxyHeaders
{
    /// <summary>Reads Keystone:Proxies and configures forwarded headers. Throws at startup on an address it can't read.</summary>
    public static IServiceCollection AddKeystoneProxies(this IServiceCollection services, IConfiguration config)
    {
        var p = config.GetSection("Keystone:Proxies").Get<ProxyOptions>() ?? new ProxyOptions();
        services.AddSingleton(p);
        services.Configure<ForwardedHeadersOptions>(o => Apply(o, p));
        return services;
    }

    /// <summary>Applies the options; public for tests.</summary>
    public static void Apply(ForwardedHeadersOptions o, ProxyOptions p)
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        o.ForwardLimit = p.TrustAll ? null : Math.Max(1, p.ForwardLimit);
        if (p.TrustAll)
        {
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
        }
        foreach (var ip in p.KnownProxies)
            o.KnownProxies.Add(IPAddress.TryParse(ip.Trim(), out var a) ? a
                : throw new InvalidOperationException($"Keystone:Proxies:KnownProxies: \"{ip}\" isn't an IP address."));
        foreach (var n in p.KnownNetworks)
            o.KnownIPNetworks.Add(System.Net.IPNetwork.TryParse(n.Trim(), out var net) ? net
                : throw new InvalidOperationException($"Keystone:Proxies:KnownNetworks: \"{n}\" isn't a network like 10.0.0.0/8."));
        o.AllowedHosts = p.AllowedHosts.Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).ToList();
    }

    /// <summary>First in the pipeline, so everything after sees the visitor's address, scheme and host.</summary>
    public static IApplicationBuilder UseKeystoneProxies(this IApplicationBuilder app) => app.UseForwardedHeaders();
}
