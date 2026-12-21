using System.Net;
using Keystone.Core.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Keystone.Tests;

public class ProxyTests
{
    // Runs the real forwarded-headers middleware on a request from `from` carrying X-Forwarded-* headers.
    private static async Task<HttpContext> SendAsync(ProxyOptions p, string from, string forwardedFor = "203.0.113.7", string host = "www.globex.com")
    {
        var o = new ForwardedHeadersOptions();
        ProxyHeaders.Apply(o, p);
        var mw = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(o));
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(from);
        ctx.Request.Scheme = "http";
        ctx.Request.Host = new HostString("cd-node-1:8080");
        ctx.Request.Headers["X-Forwarded-For"] = forwardedFor;
        ctx.Request.Headers["X-Forwarded-Proto"] = "https";
        ctx.Request.Headers["X-Forwarded-Host"] = host;
        await mw.Invoke(ctx);
        return ctx;
    }

    [Fact]
    public async Task Headers_from_unknown_addresses_are_ignored()
    {
        var ctx = await SendAsync(new ProxyOptions(), "198.51.100.9");
        Assert.Equal("198.51.100.9", ctx.Connection.RemoteIpAddress!.ToString());
        Assert.Equal("cd-node-1:8080", ctx.Request.Host.Value);
        Assert.Equal("http", ctx.Request.Scheme);
    }

    [Fact]
    public async Task Known_proxies_and_networks_are_believed()
    {
        var ctx = await SendAsync(new ProxyOptions { KnownProxies = ["10.0.0.4"] }, "10.0.0.4");
        Assert.Equal("203.0.113.7", ctx.Connection.RemoteIpAddress!.ToString());
        Assert.Equal("www.globex.com", ctx.Request.Host.Value);
        Assert.Equal("https", ctx.Request.Scheme);

        ctx = await SendAsync(new ProxyOptions { KnownNetworks = ["10.1.0.0/16"] }, "10.1.2.3");
        Assert.Equal("203.0.113.7", ctx.Connection.RemoteIpAddress!.ToString());
        ctx = await SendAsync(new ProxyOptions { KnownNetworks = ["10.1.0.0/16"] }, "10.2.0.1");
        Assert.Equal("10.2.0.1", ctx.Connection.RemoteIpAddress!.ToString());
        ctx = await SendAsync(new ProxyOptions { TrustAll = true }, "198.51.100.9");
        Assert.Equal("203.0.113.7", ctx.Connection.RemoteIpAddress!.ToString());
    }

    [Fact]
    public async Task Forwarded_hosts_can_be_limited_and_bad_settings_fail_at_startup()
    {
        var p = new ProxyOptions { KnownProxies = ["10.0.0.4"], AllowedHosts = ["*.globex.com", "acme.com"] };
        Assert.Equal("www.globex.com", (await SendAsync(p, "10.0.0.4")).Request.Host.Value);
        Assert.Equal("cd-node-1:8080", (await SendAsync(p, "10.0.0.4", host: "evil.example")).Request.Host.Value);

        Assert.Throws<InvalidOperationException>(() => ProxyHeaders.Apply(new ForwardedHeadersOptions(), new ProxyOptions { KnownProxies = ["not-an-ip"] }));
        Assert.Throws<InvalidOperationException>(() => ProxyHeaders.Apply(new ForwardedHeadersOptions(), new ProxyOptions { KnownNetworks = ["10.0.0.0/99"] }));
    }
}
