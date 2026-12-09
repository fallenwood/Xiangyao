namespace Xiangyao.UnitTests.Integration;

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xiangyao.Docker;
using Xiangyao.UnitTests.Docker;

public sealed class DockerProxyIntegrationTests {
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DockerConfigRoutesThroughTcpAndUnixAndRecoversFromMissedEvents(bool dockerUsesUnixSocket) {
    var hasUnixSocket = Socket.OSSupportsUnixDomainSockets && !OperatingSystem.IsWindows();
    if (dockerUsesUnixSocket && !hasUnixSocket) {
      return;
    }
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var directory = new IntegrationHost.TempDirectory();
    await using var tcp = await IntegrationHost.StartBackendAsync("TCP backend", timeout.Token);
    var tcpPort = new Uri(tcp.Urls.Single()).Port;
    var socketPath = Path.Combine(directory.Path, "upstream.sock");
    await using var unix = hasUnixSocket ? await IntegrationHost.StartBackendAsync("Unix backend", timeout.Token, socketPath) : null;
    var tcpContainer = CreateContainer("tcp", "/tcp/{**rest}", "http", tcpPort.ToString());
    var unixContainer = CreateContainer("unix", "/unix/{**rest}", "unix", socketPath);
    var dockerSocketPath = dockerUsesUnixSocket ? Path.Combine(directory.Path, "docker.sock") : null;
    await using var docker = await MockDockerServer.StartAsync(hasUnixSocket ? [tcpContainer, unixContainer] : [tcpContainer], dockerSocketPath);

    var builder = IntegrationHost.CreateBuilder(directory.Path);
    DockerSocket dockerSocket = dockerSocketPath is null
      ? new DockerSocket.DockerHttpSocket(docker.BaseUrl)
      : new DockerSocket.DockerUnixDomainSocket(dockerSocketPath);
    builder.Services.AddSingleton(dockerSocket);
    builder.Services.AddSingleton(sp => new DockerMonitorHostedService(
      sp.GetRequiredService<IDockerProvider>(), sp.GetRequiredService<IXiangyaoProxyConfigProvider>(),
      sp.GetRequiredService<ILogger<DockerMonitorHostedService>>(), sp.GetRequiredService<ILoggerFactory>()) {
        RefreshInterval = TimeSpan.Zero,
        InitialReconnectDelay = TimeSpan.FromMilliseconds(25),
      });
    await using var app = global::Program.BuildProxyApp(new Options([], Provider.Docker), builder);
    await app.StartAsync(timeout.Token);
    try {
      using var client = IntegrationHost.CreateClient(app);
      var firstConnection = await docker.WaitForEventMonitorAsync(timeout.Token);
      await IntegrationHost.WaitForResponseAsync(client, "/tcp/initial", HttpStatusCode.OK, "TCP backend", timeout.Token);
      if (hasUnixSocket) {
        await IntegrationHost.WaitForResponseAsync(client, "/unix/initial", HttpStatusCode.OK, "Unix backend", timeout.Token);
      }

      docker.SetContainers(CreateContainer("replacement", "/new/{**rest}", "http", tcpPort.ToString()));
      await firstConnection.WriteAsync(new MonitorEvent { Id = "replacement", Action = "start" }, timeout.Token);
      await IntegrationHost.WaitForResponseAsync(client, "/new/live-update", HttpStatusCode.OK, "TCP backend", timeout.Token);
      await IntegrationHost.WaitForResponseAsync(client, "/tcp/removed", HttpStatusCode.NotFound, "", timeout.Token);

      docker.SetContainers(tcpContainer);
      firstConnection.Complete();
      await docker.WaitForEventMonitorAsync(timeout.Token);
      // No event is published on the new connection; reconciliation must discover the restored route.
      await IntegrationHost.WaitForResponseAsync(client, "/tcp/after-reconnect", HttpStatusCode.OK, "TCP backend", timeout.Token);
      await IntegrationHost.WaitForResponseAsync(client, "/new/removed", HttpStatusCode.NotFound, "", timeout.Token);
    } finally {
      await app.StopAsync(timeout.Token);
    }
  }

  private static ListContainerDockerResponse CreateContainer(string name, string path, string scheme, string destination) {
    var destinationLabel = scheme == "unix" ? "xiangyao.cluster.socketpath" : "xiangyao.cluster.port";
    return new ListContainerDockerResponse {
      Id = name,
      Names = ["/" + name],
      Labels = new Dictionary<string, string> {
        ["xiangyao.enable"] = "true",
        ["xiangyao.cluster.schema"] = scheme,
        ["xiangyao.cluster.host"] = "127.0.0.1",
        [destinationLabel] = destination,
        [$"xiangyao.routes.{name}.match.path"] = path,
      },
    };
  }
}
