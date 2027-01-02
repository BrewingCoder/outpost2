using System.Net;
using Microsoft.AspNetCore.Http;
using OutPost2.Web;

namespace OutPost2.Tests.Web;

/// <summary>OP2-329: the one answer to "where did this request come from", and the limits built on it.</summary>
public sealed class ClientAddressTests
{
    private static DefaultHttpContext Request(string? cf = null, string? xff = null, string? remote = null)
    {
        var ctx = new DefaultHttpContext();
        if (cf is not null) ctx.Request.Headers["CF-Connecting-IP"] = cf;
        if (xff is not null) ctx.Request.Headers["X-Forwarded-For"] = xff;
        if (remote is not null) ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        return ctx;
    }

    [Fact]
    public void Cloudflare_header_wins_over_everything() =>
        Assert.Equal("198.51.100.7", Request("198.51.100.7", "192.0.2.1", "10.0.0.5").ClientIp());

    [Fact]
    public void Then_the_first_forwarded_for_entry() =>
        Assert.Equal("192.0.2.1", Request(xff: "192.0.2.1, 10.0.0.9").ClientIp());

    [Fact]
    public void Then_the_socket() =>
        Assert.Equal("10.0.0.5", Request(remote: "10.0.0.5").ClientIp());

    [Fact]
    public void A_header_that_is_not_an_address_is_ignored_rather_than_believed() =>
        Assert.Equal("10.0.0.5", Request(cf: "'; DROP TABLE users; --", xff: "nonsense", remote: "10.0.0.5").ClientIp());

    [Fact]
    public void An_ipv4_caller_over_a_dual_stack_socket_is_one_client() =>
        Assert.Equal("10.0.0.5", Request(remote: "::ffff:10.0.0.5").ClientIp());

    [Fact]
    public void Nothing_at_all_is_unknown() =>
        Assert.Equal(ClientAddress.Unknown, Request().ClientIp());

    [Fact]
    public void An_ipv6_caller_is_limited_by_its_64_not_by_each_address()
    {
        var a = RateLimits.PartitionAddress(Request(cf: "2001:db8:1:2:aaaa::1"));
        var b = RateLimits.PartitionAddress(Request(cf: "2001:db8:1:2:bbbb::9"));
        var other = RateLimits.PartitionAddress(Request(cf: "2001:db8:1:3::1"));

        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
        Assert.Equal("198.51.100.7", RateLimits.PartitionAddress(Request(cf: "198.51.100.7")));
    }

    [Fact]
    public void The_default_limits_are_valid_and_leave_room_for_real_clients()
    {
        var d = new RateLimitOptions();
        Assert.True(d.Enabled);
        Assert.Null(d.Problem());

        // A person reconnecting every Claude app they have in one go.
        Assert.True(d.Register.Burst >= 10);
        // The token endpoint's own race tests fire eight requests at once for one client.
        Assert.True(d.Token.Burst >= 12);
        Assert.True(d.TokenPerAddress.Burst >= d.Token.Burst * 3);
        // And an abusive registrant is held to thousands a day, not millions.
        Assert.InRange(d.Register.SustainedPerHour, 1, 500);
    }

    [Fact]
    public void A_bucket_that_could_never_admit_anything_is_refused()
    {
        var o = new RateLimitOptions();
        o.Token.Burst = 0;
        Assert.NotNull(o.Problem());

        o = new RateLimitOptions();
        o.Upload.Period = TimeSpan.Zero;
        Assert.NotNull(o.Problem());
    }
}
