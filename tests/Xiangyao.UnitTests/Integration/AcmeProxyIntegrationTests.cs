namespace Xiangyao.UnitTests.Integration;

using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xiangyao.Acme;

public sealed class AcmeProxyIntegrationTests {
  [Theory]
  [InlineData(AcmeCertificateAuthority.LetsEncrypt, "letsencrypt", 0)]
  [InlineData(AcmeCertificateAuthority.ZeroSsl, "zerossl", 1)]
  public async Task Http01IssuesCertificateAndEnablesTrustedHttps(AcmeCertificateAuthority authority, string cacheDirectory, int eabRequests) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var directory = new IntegrationHost.TempDirectory();
    using var ca = new MockAcmeAuthority(authority);
    await using var backend = await IntegrationHost.StartBackendAsync("ACME HTTPS backend", timeout.Token);
    var builder = IntegrationHost.CreateBuilder(directory.Path);
    builder.WebHost.UseUrls("http://127.0.0.1:0", "https://127.0.0.1:0");
    builder.Services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => ca));
    ProxyIntegrationTests.AddInMemoryRoute(builder.Configuration, backend.Urls.Single());
    var options = new Options(["localhost"], Provider.None, UseAcmeCertificates: true, UseHttps: true, UseHttpsRedirect: true,
      AcmeEmailAddress: "integration@example.test", CertificateAuthority: authority);
    await using var app = global::Program.BuildProxyApp(options, builder);
    await app.StartAsync(timeout.Token);
    try {
      var http = new Uri(app.Urls.Single(url => url.StartsWith("http:", StringComparison.Ordinal)));
      var https = new UriBuilder(app.Urls.Single(url => url.StartsWith("https:", StringComparison.Ordinal))) { Host = "localhost" }.Uri;
      ca.SetValidationTarget(http);

      using var client = IntegrationHost.CreateClient(app, ca.Root);
      await IntegrationHost.WaitForResponseAsync(client, https.AbsoluteUri, HttpStatusCode.OK, "ACME HTTPS backend", timeout.Token);
      ca.Validations.Should().Be(1);
      ca.EabRequests.Should().Be(eabRequests);
      using var cleaned = await client.GetAsync(new Uri(http, "/.well-known/acme-challenge/" + MockAcmeAuthority.ChallengeToken), timeout.Token);
      cleaned.StatusCode.Should().Be(HttpStatusCode.NotFound);
      var cache = Path.Combine(directory.Path, cacheDirectory);
      File.Exists(Path.Combine(cache, "xiangyao.pfx")).Should().BeTrue();
      File.Exists(Path.Combine(cache, "zerossl-eab.json")).Should().Be(eabRequests > 0);
    } finally {
      await app.StopAsync(timeout.Token);
    }
  }
}
