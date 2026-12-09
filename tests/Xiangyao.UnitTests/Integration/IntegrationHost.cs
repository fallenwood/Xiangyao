namespace Xiangyao.UnitTests.Integration;

using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class IntegrationHost {
  public static WebApplicationBuilder CreateBuilder(string? contentRoot = null) {
    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions {
      ContentRootPath = contentRoot,
      EnvironmentName = "Production",
    });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    return builder;
  }

  public static async Task<WebApplication> StartBackendAsync(string response, CancellationToken cancellationToken, string? unixSocket = null) {
    var builder = CreateBuilder();
    if (unixSocket is not null) {
      builder.WebHost.ConfigureKestrel(server => server.ListenUnixSocket(unixSocket));
    }
    var app = builder.Build();
    app.Run(async context => {
      using var reader = new StreamReader(context.Request.Body);
      var body = await reader.ReadToEndAsync(context.RequestAborted);
      context.Response.Headers["X-Mock-Method"] = context.Request.Method;
      context.Response.Headers["X-Mock-Path"] = context.Request.Path + context.Request.QueryString;
      context.Response.Headers["X-Mock-Proto"] = context.Request.Headers["X-Forwarded-Proto"];
      context.Response.ContentType = "text/plain";
      await context.Response.WriteAsync(response + body, context.RequestAborted);
    });
    try {
      await app.StartAsync(cancellationToken);
      return app;
    } catch {
      await app.DisposeAsync();
      throw;
    }
  }

  public static Task WriteConfigAsync(string directory, string destination, CancellationToken cancellationToken) {
    var config = new {
      ReverseProxy = new {
        Routes = new { fileRoute = new { ClusterId = "backend", Match = new { Path = "/{**remainder}" } } },
        Clusters = new { backend = new { Destinations = new { server = new { Address = destination } } } },
      },
    };
    return File.WriteAllTextAsync(Path.Combine(directory, "xiangyao.json"), JsonSerializer.Serialize(config), cancellationToken);
  }

  public static HttpClient CreateClient(WebApplication app, X509Certificate2? trustedRoot = null) {
    var handler = new SocketsHttpHandler {
      UseProxy = false,
      AllowAutoRedirect = false,
      AutomaticDecompression = DecompressionMethods.None,
    };
    if (trustedRoot is not null) {
      var policy = new X509ChainPolicy {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck,
      };
      policy.CustomTrustStore.Add(trustedRoot);
      handler.SslOptions.CertificateChainPolicy = policy;
    }
    return new HttpClient(handler) { BaseAddress = new Uri(app.Urls.First()) };
  }

  public static async Task WaitForResponseAsync(HttpClient client, string path, HttpStatusCode status, string body, CancellationToken cancellationToken) {
    string? observed = null;
    try {
      while (!cancellationToken.IsCancellationRequested) {
        try {
          using var response = await client.GetAsync(path, cancellationToken);
          var content = await response.Content.ReadAsStringAsync(cancellationToken);
          if (response.StatusCode == status && content == body) {
            return;
          }
          observed = $"{(int)response.StatusCode}: {content}";
        } catch (HttpRequestException ex) {
          observed = ex.GetBaseException().Message;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
      }
    } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    throw new TimeoutException($"Expected {(int)status} and '{body}' for {path}. Last response: {observed}");
  }

  public sealed class TempDirectory : IDisposable {
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("xiangyao-");
    public string Path => this.directory.FullName;
    public void Dispose() => this.directory.Delete(recursive: true);
  }
}
