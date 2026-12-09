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
  private readonly Channel<ChannelWriter<MonitorEvent>> connections;
  private readonly ContainerState containerState;

  private MockDockerServer(WebApplication application, Channel<ChannelWriter<MonitorEvent>> connections, ContainerState containerState) {
    this.application = application;
    this.connections = connections;
    this.containerState = containerState;
  }

  public void SetContainers(params ListContainerDockerResponse[] containers) {
    this.containerState.Payload = containers;
  }

  public string BaseUrl => this.application.Urls.Single();

  public static async Task<MockDockerServer> StartAsync(
    IReadOnlyList<ListContainerDockerResponse>? containers = null, string? unixSocket = null) {
    var connections = Channel.CreateUnbounded<ChannelWriter<MonitorEvent>>();
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseKestrel(options => {
      if (unixSocket is null) {
        options.Listen(IPAddress.Loopback, 0);
      } else {
        options.ListenUnixSocket(unixSocket);
      }
    });

    var application = builder.Build();
    var containerState = new ContainerState { Payload = containers?.ToArray() ?? [] };

    application.MapGet("/containers/json", async context => {
      if (!string.Equals(context.Request.Query["all"], bool.TrueString, StringComparison.OrdinalIgnoreCase)) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
      }

      context.Response.ContentType = "application/json";
      await JsonSerializer.SerializeAsync(
        context.Response.Body,
        containerState.Payload,
        DockerJsonContext.Default.ListContainerDockerResponseArray,
        context.RequestAborted);
    });

    application.MapGet("/events", async context => {
      if (!string.Equals(context.Request.Query["type"], "container", StringComparison.Ordinal)) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
      }

      var events = Channel.CreateUnbounded<MonitorEvent>();
      context.Response.ContentType = "application/json";
      await context.Response.StartAsync(context.RequestAborted);
      await context.Response.Body.FlushAsync(context.RequestAborted);
      connections.Writer.TryWrite(events.Writer);

      await foreach (var @event in events.Reader.ReadAllAsync(context.RequestAborted)) {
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

    return new MockDockerServer(application, connections, containerState);
  }

  public ValueTask<ChannelWriter<MonitorEvent>> WaitForEventMonitorAsync(CancellationToken cancellationToken) {
    return this.connections.Reader.ReadAsync(cancellationToken);
  }

  public async ValueTask DisposeAsync() {
    this.connections.Writer.TryComplete();
    await this.application.StopAsync();
    await this.application.DisposeAsync();
  }

  private sealed class ContainerState {
    public volatile ListContainerDockerResponse[] Payload = [];
  }
}
