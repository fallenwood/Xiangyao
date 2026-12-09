namespace Xiangyao.UnitTests.Integration;

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using ZstdSharp;

public sealed class ProxyIntegrationTests {
  [Fact]
  public async Task FileProvider_ForwardsAndReloads_RoutesAlsoAppearInPortal() {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var directory = new IntegrationHost.TempDirectory();
    await using var original = await IntegrationHost.StartBackendAsync("original:", timeout.Token);
    await using var replacement = await IntegrationHost.StartBackendAsync("replacement", timeout.Token);
    await IntegrationHost.WriteConfigAsync(directory.Path, original.Urls.Single(), timeout.Token);
    await using var app = global::Program.BuildProxyApp(new Options([], Provider.File), IntegrationHost.CreateBuilder(directory.Path));
    await app.StartAsync(timeout.Token);
    using var client = IntegrationHost.CreateClient(app);

    using var request = new HttpRequestMessage(HttpMethod.Post, "/orders/42?mode=test") { Content = new StringContent("request body") };
    using var response = await client.SendAsync(request, timeout.Token);
    response.StatusCode.Should().Be(HttpStatusCode.OK);
    response.Headers.GetValues("X-Mock-Method").Should().ContainSingle("POST");
    response.Headers.GetValues("X-Mock-Path").Should().ContainSingle("/orders/42?mode=test");
    (await response.Content.ReadAsStringAsync(timeout.Token)).Should().Be("original:request body");

    var portal = global::Program.BuildPortal(app.Services, 0);
    await using var portalApp = portal.App;
    await portalApp.StartAsync(timeout.Token);
    using var portalClient = IntegrationHost.CreateClient(portalApp);
    portalClient.BaseAddress = new UriBuilder(portalApp.Urls.Single()) { Host = "127.0.0.1" }.Uri;
    (await portalClient.GetStringAsync("/healthz", timeout.Token)).Should().Be("Healthy");
    (await portalClient.GetStringAsync("/", timeout.Token)).Should().Contain("Xiangyao");

    await IntegrationHost.WriteConfigAsync(directory.Path, replacement.Urls.Single(), timeout.Token);
    await IntegrationHost.WaitForResponseAsync(client, "/", HttpStatusCode.OK, "replacement", timeout.Token);
    using var config = JsonDocument.Parse(await portalClient.GetStringAsync("/api/configuration", timeout.Token));
    var proxyConfig = config.RootElement.GetProperty("proxyConfig");
    proxyConfig.GetProperty("routes")[0].GetProperty("routeId").GetString().Should().Be("fileRoute");
    proxyConfig.GetProperty("clusters")[0].GetProperty("destinations").GetProperty("server")
      .GetProperty("address").GetString().Should().Be(replacement.Urls.Single());
  }

  [Theory]
  [InlineData("zstd", "zstd")]
  [InlineData("br", "br")]
  [InlineData("deflate", "deflate")]
  [InlineData("gzip", "gzip")]
  [InlineData("identity", "identity")]
  [InlineData("gzip, br, zstd", "zstd")]
  [InlineData("zstd;q=0.1, gzip;q=0.9", "gzip")]
  public async Task ProxyNegotiatesResponseCompression(string acceptedEncodings, string encoding) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var body = string.Concat(Enumerable.Repeat("Mock upstream response\n", 256));
    await using var upstream = await IntegrationHost.StartBackendAsync(body, timeout.Token);
    var builder = IntegrationHost.CreateBuilder();
    AddInMemoryRoute(builder.Configuration, upstream.Urls.Single());
    await using var app = global::Program.BuildProxyApp(new Options([], Provider.None), builder);
    await app.StartAsync(timeout.Token);

    using var client = IntegrationHost.CreateClient(app);
    using var request = new HttpRequestMessage(HttpMethod.Get, "/");
    request.Headers.AcceptEncoding.ParseAdd(acceptedEncodings);
    using var response = await client.SendAsync(request, timeout.Token);
    response.StatusCode.Should().Be(HttpStatusCode.OK);
    if (encoding == "identity") {
      response.Content.Headers.ContentEncoding.Should().BeEmpty();
      (await response.Content.ReadAsStringAsync(timeout.Token)).Should().Be(body);
      return;
    }

    response.Content.Headers.ContentEncoding.Should().ContainSingle(encoding);
    response.Headers.Vary.Should().Contain("Accept-Encoding");
    await using var encoded = await response.Content.ReadAsStreamAsync(timeout.Token);
    await using Stream decoded = encoding switch {
      "zstd" => new DecompressionStream(encoded),
      "br" => new BrotliStream(encoded, CompressionMode.Decompress),
      "deflate" => new DeflateStream(encoded, CompressionMode.Decompress),
      "gzip" => new GZipStream(encoded, CompressionMode.Decompress),
      _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };
    using var reader = new StreamReader(decoded);
    (await reader.ReadToEndAsync(timeout.Token)).Should().Be(body);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ManualTls_RedirectsHttpUnlessTrustedProxyAlreadyTerminatedTls(bool trustProxy) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var directory = new IntegrationHost.TempDirectory();
    using var key = RSA.Create(2048);
    var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName("localhost");
    certificateRequest.CertificateExtensions.Add(san.Build());
    using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
    var certificatePath = Path.Combine(directory.Path, "cert.pem");
    var keyPath = Path.Combine(directory.Path, "key.pem");
    await File.WriteAllTextAsync(certificatePath, certificate.ExportCertificatePem(), timeout.Token);
    await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem(), timeout.Token);

    await using var upstream = await IntegrationHost.StartBackendAsync("tls backend", timeout.Token);
    var builder = IntegrationHost.CreateBuilder(directory.Path);
    builder.WebHost.UseUrls("http://127.0.0.1:0", "https://127.0.0.1:0");
    if (trustProxy) {
      builder.Configuration["Forwarding:KnownProxies:0"] = "127.0.0.1";
    }
    AddInMemoryRoute(builder.Configuration, upstream.Urls.Single());
    await using var app = global::Program.BuildProxyApp(new Options([], Provider.None, UseHttps: true, UseHttpsRedirect: true,
      Certificate: certificatePath, CertificateKey: keyPath), builder);
    await app.StartAsync(timeout.Token);

    var http = app.Urls.Single(url => url.StartsWith("http:", StringComparison.Ordinal));
    var https = app.Urls.Single(url => url.StartsWith("https:", StringComparison.Ordinal));
    using var client = IntegrationHost.CreateClient(app, certificate);
    using var redirect = await client.GetAsync(http + "/resource?key=value", timeout.Token);
    redirect.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
    redirect.Headers.Location!.ToString().Should().Be(https + "/resource?key=value");

    using var forwarded = new HttpRequestMessage(HttpMethod.Get, http);
    forwarded.Headers.Add("X-Forwarded-Proto", "https");
    using var proxied = await client.SendAsync(forwarded, timeout.Token);
    if (trustProxy) {
      proxied.StatusCode.Should().Be(HttpStatusCode.OK);
      proxied.Headers.GetValues("X-Mock-Proto").Should().ContainSingle("https");
    } else {
      proxied.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
      proxied.Headers.Location!.ToString().Should().Be(https + "/");
    }

    var tlsUrl = new UriBuilder(https) { Host = "localhost" }.Uri;
    (await client.GetStringAsync(tlsUrl, timeout.Token)).Should().Be("tls backend");
  }

  internal static void AddInMemoryRoute(ConfigurationManager configuration, string address) {
    configuration["ReverseProxy:Routes:in-memory:ClusterId"] = "backend";
    configuration["ReverseProxy:Routes:in-memory:Match:Path"] = "/{**remainder}";
    configuration["ReverseProxy:Clusters:backend:Destinations:server:Address"] = address;
  }
}
