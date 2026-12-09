using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Xiangyao.UnitTests;

public class ForwardedHeadersTests {
  [Theory]
  [InlineData(null, null, "203.0.113.10", "https", false)]
  [InlineData(null, null, "127.0.0.1", "https", false)]
  [InlineData("203.0.113.10", null, "203.0.113.10", "https", true)]
  [InlineData("203.0.113.10", null, "203.0.113.10", "http", false)]
  [InlineData("203.0.113.10", null, "203.0.113.11", "https", false)]
  [InlineData(null, "203.0.113.0/24", "203.0.113.10", "https", true)]
  [InlineData(null, "203.0.113.0/24", "198.51.100.10", "https", false)]
  [InlineData(null, "2001:db8::/32", "2001:db8::10", "https", true)]
  public async Task HttpsRedirect_OnlyUsesForwardedProtoFromTrustedPeers(
    string? proxy, string? network, string remoteIp, string forwardedProto, bool reachesNext) {
    var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Forwarding:KnownProxies:0"] = proxy,
      ["Forwarding:KnownNetworks:0"] = network,
    }.Where(entry => entry.Value is not null)).Build();
    var nextCalled = false;
    RequestDelegate next = context => {
      nextCalled = true;
      context.Response.StatusCode = StatusCodes.Status204NoContent;
      return Task.CompletedTask;
    };

    var redirectMiddleware = new HttpsRedirectionMiddleware(
      next,
      Microsoft.Extensions.Options.Options.Create(new HttpsRedirectionOptions {
        HttpsPort = 443,
      }),
      new ConfigurationBuilder().Build(),
      NullLoggerFactory.Instance);

    var forwardedHeadersMiddleware = new ForwardedHeadersMiddleware(
      redirectMiddleware.Invoke,
      NullLoggerFactory.Instance,
      Microsoft.Extensions.Options.Options.Create(global::Program.CreateForwardedHeadersOptions(settings)));

    var context = new DefaultHttpContext();
    context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
    context.Request.Scheme = "http";
    context.Request.Host = new HostString("pastebin.example");
    context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;

    await forwardedHeadersMiddleware.Invoke(context);

    nextCalled.Should().Be(reachesNext);
    if (reachesNext) {
      context.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
      context.Response.Headers.Location.Should().BeEmpty();
    } else {
      context.Response.StatusCode.Should().Be(StatusCodes.Status307TemporaryRedirect);
      context.Response.Headers.Location.Should().ContainSingle("https://pastebin.example/");
    }
  }

  [Theory]
  [InlineData("KnownProxies", "not-an-ip")]
  [InlineData("KnownNetworks", "0.0.0.0/0")]
  [InlineData("KnownNetworks", "::/0")]
  public void InvalidTrustedPeer_IsRejected(string setting, string value) {
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      [$"Forwarding:{setting}:0"] = value,
    }).Build();

    var configure = () => global::Program.CreateForwardedHeadersOptions(config);
    configure.Should().Throw<InvalidOperationException>();
  }
}
