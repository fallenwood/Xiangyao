using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Xiangyao.UnitTests;

public class ForwardedHeadersTests {
  [Theory]
  [InlineData("https", true)]
  [InlineData("http", false)]
  public async Task HttpsRedirect_UsesForwardedProto(string forwardedProto, bool reachesNext) {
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
      Microsoft.Extensions.Options.Options.Create(global::Program.CreateForwardedHeadersOptions()));

    var context = new DefaultHttpContext();
    context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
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
}
