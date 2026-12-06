using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xiangyao.Docker;

namespace Xiangyao.UnitTests.Docker;

internal sealed class MockDockerServer : IAsyncDisposable {
  private readonly WebApplication application;
  private readonly Channel<MonitorEvent> events;
  private readonly TaskCompletionSource eventMonitorConnected;

  private MockDockerServer(
    WebApplication application,
    Channel<MonitorEvent> events,
    TaskCompletionSource eventMonitorConnected) {
    this.application = application;
    this.events = events;
    this.eventMonitorConnected = eventMonitorConnected;
  }

  public string BaseUrl => this.application.Urls.Single();

  public static async Task<MockDockerServer> StartAsync(
    IReadOnlyList<ListContainerDockerResponse>? containers = null) {
    var eventChannel = Channel.CreateUnbounded<MonitorEvent>(new UnboundedChannelOptions {
      SingleReader = true,
      SingleWriter = false,
    });
    var eventMonitorConnected = new TaskCompletionSource(
      TaskCreationOptions.RunContinuationsAsynchronously);
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

    var application = builder.Build();
    var containerPayload = containers?.ToArray() ?? [];

    application.MapGet("/containers/json", async context => {
      if (!string.Equals(context.Request.Query["all"], bool.TrueString, StringComparison.OrdinalIgnoreCase)) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
      }

      context.Response.ContentType = "application/json";
      await JsonSerializer.SerializeAsync(
        context.Response.Body,
        containerPayload,
        DockerJsonContext.Default.ListContainerDockerResponseArray,
        context.RequestAborted);
    });

    application.MapGet("/events", async context => {
      if (!string.Equals(context.Request.Query["type"], "container", StringComparison.Ordinal)) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
      }

      eventMonitorConnected.TrySetResult();
      context.Response.ContentType = "application/json";
      await context.Response.StartAsync(context.RequestAborted);

      await foreach (var @event in eventChannel.Reader.ReadAllAsync(context.RequestAborted)) {
        await JsonSerializer.SerializeAsync(
          context.Response.Body,
          @event,
          DockerJsonContext.Default.MonitorEvent,
          context.RequestAborted);
        await context.Response.WriteAsync("\n", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
      }
    });

    await application.StartAsync();

    return new MockDockerServer(application, eventChannel, eventMonitorConnected);
  }

  public Task WaitForEventMonitorAsync(CancellationToken cancellationToken = default) {
    return this.eventMonitorConnected.Task.WaitAsync(cancellationToken);
  }

  public ValueTask PublishEventAsync(MonitorEvent @event, CancellationToken cancellationToken = default) {
    return this.events.Writer.WriteAsync(@event, cancellationToken);
  }

  public async ValueTask DisposeAsync() {
    this.events.Writer.TryComplete();
    await this.application.StopAsync();
    await this.application.DisposeAsync();
  }
}
