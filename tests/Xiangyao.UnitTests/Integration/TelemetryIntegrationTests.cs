namespace Xiangyao.UnitTests.Integration;

using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

public sealed class TelemetryIntegrationTests {
  [Fact]
  public async Task OtlpCollectorReceivesProxyTracesMetricsAndLogs() {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var exports = Channel.CreateUnbounded<(string Path, byte[] Frame)>();
    var collectorBuilder = IntegrationHost.CreateBuilder();
    collectorBuilder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
    await using var collector = collectorBuilder.Build();
    collector.MapPost("/{**rpc}", async context => {
      if (context.Request.Protocol != "HTTP/2" || context.Request.ContentType?.StartsWith("application/grpc", StringComparison.Ordinal) != true) {
        context.Response.StatusCode = 400;
        return;
      }
      using var buffer = new MemoryStream();
      await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
      exports.Writer.TryWrite((context.Request.Path.Value!, buffer.ToArray()));
      context.Response.ContentType = "application/grpc";
      await context.Response.Body.WriteAsync(new byte[5], context.RequestAborted); // Empty protobuf ExportResponse.
      context.Response.AppendTrailer("grpc-status", "0");
    });
    await collector.StartAsync(timeout.Token);

    await using var backend = await IntegrationHost.StartBackendAsync("instrumented backend", timeout.Token);
    var endpoint = collector.Urls.Single();
    var builder = IntegrationHost.CreateBuilder();
    ProxyIntegrationTests.AddInMemoryRoute(builder.Configuration, backend.Urls.Single());
    var options = new Options([], Provider.None, UseOtel: true, OtelLogEndpoint: endpoint, OtelTraceEndpoint: endpoint, OtelMeterEndpoint: endpoint);
    await using (var app = global::Program.BuildProxyApp(options, builder)) {
      await app.StartAsync(timeout.Token);
      try {
        using var client = IntegrationHost.CreateClient(app);
        (await client.GetStringAsync("/mock-otlp-trace", timeout.Token)).Should().Be("instrumented backend");
        app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MockTelemetry").LogWarning("mock-otlp-log");
        app.Services.GetRequiredService<TracerProvider>().ForceFlush(5000).Should().BeTrue();
        app.Services.GetRequiredService<MeterProvider>().ForceFlush(5000).Should().BeTrue();
      } finally {
        await app.StopAsync(timeout.Token);
      }
    } // Disposing the logger provider flushes its batch exporter.

    var expected = new Dictionary<string, string> {
      ["/opentelemetry.proto.collector.trace.v1.TraceService/Export"] = "mock-otlp-trace",
      ["/opentelemetry.proto.collector.metrics.v1.MetricsService/Export"] = "http.server.request.duration",
      ["/opentelemetry.proto.collector.logs.v1.LogsService/Export"] = "mock-otlp-log",
    };
    var received = new HashSet<string>(StringComparer.Ordinal);
    try {
      while (expected.Count > 0) {
        var (path, frame) = await exports.Reader.ReadAsync(timeout.Token);
        received.Add(path);
        if (!expected.TryGetValue(path, out var marker)) {
          continue;
        }
        frame.Length.Should().BeGreaterThan(5);
        frame[0].Should().Be(0, "the mock receives uncompressed gRPC frames");
        BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)).Should().Be(frame.Length - 5);
        var payload = Encoding.UTF8.GetString(frame.AsSpan(5));
        payload.Should().Contain("XiangyaoProxy");
        if (payload.Contains(marker, StringComparison.Ordinal)) {
          expected.Remove(path);
        }
      }
    } catch (OperationCanceledException) when (timeout.IsCancellationRequested) {
      throw new TimeoutException($"Missing exports: {string.Join(", ", expected.Select(entry => $"{entry.Key} ({entry.Value})"))}. Received: {string.Join(", ", received)}.");
    }
  }
}
