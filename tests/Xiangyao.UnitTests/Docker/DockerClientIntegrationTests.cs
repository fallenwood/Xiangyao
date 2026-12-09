using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Xiangyao.Docker;
using Yarp.ReverseProxy.Configuration;

namespace Xiangyao.UnitTests.Docker;

public class DockerClientIntegrationTests {
  [Fact]
  public async Task ListContainersAsync_UsesMockDockerServer() {
    await using var server = await MockDockerServer.StartAsync([
      new ListContainerDockerResponse {
        Id = "container-1",
        Names = ["/container-1"],
        Labels = new Dictionary<string, string> {
          [XiangyaoConstants.EnableLabelKey] = bool.TrueString,
        },
        NetworkSettings = new DockerNetworkSettings {
          Networks = new Dictionary<string, NetworkEntry> {
            ["bridge"] = new() {
              Name = "bridge",
              IPAddress = "172.18.0.2",
            },
          },
        },
      },
    ]);
    using var httpClient = new HttpClient();
    var client = new Xiangyao.Docker.DockerClient(httpClient, server.BaseUrl);

    var containers = await client.ListContainersAsync();

    containers.Should().ContainSingle();
    containers[0].Id.Should().Be("container-1");
    containers[0].Labels.Should().ContainSingle(label => label.Name == XiangyaoConstants.EnableLabelKey);
    containers[0].NetworkSettings.Should().ContainSingle(network => network.IPAddress == "172.18.0.2");
  }

  [Fact]
  public async Task DockerEvents_ReconnectAndRefreshConfigurationWithoutWaitingForAnotherEvent() {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await using var server = await MockDockerServer.StartAsync();
    using var httpClient = new HttpClient();
    var dockerClient = new Xiangyao.Docker.DockerClient(httpClient, server.BaseUrl);
    var handledEvents = Channel.CreateUnbounded<int>();
    var handledCount = 0;
    var notifier = new ChangeNotifier(async cancellationToken => {
      await dockerClient.ListContainersAsync(cancellationToken);
      _ = handledEvents.Writer.TryWrite(Interlocked.Increment(ref handledCount));
    });
    var provider = new TestProxyConfigProvider(notifier);
    using var service = new DockerMonitorHostedService(
      new TestDockerProvider(dockerClient),
      provider,
      NullLogger<DockerMonitorHostedService>.Instance,
      NullLoggerFactory.Instance) {
        RefreshInterval = TimeSpan.Zero,
        InitialReconnectDelay = TimeSpan.FromMilliseconds(25),
      };

    await service.StartAsync(timeout.Token);
    try {
      var first = await server.WaitForEventMonitorAsync(timeout.Token);
      (await handledEvents.Reader.ReadAsync(timeout.Token)).Should().Be(1);
      first.Complete();

      var second = await server.WaitForEventMonitorAsync(timeout.Token);
      (await handledEvents.Reader.ReadAsync(timeout.Token)).Should().Be(2);
      await second.WriteAsync(new MonitorEvent { Id = "new-container", Action = "start" }, timeout.Token);
      (await handledEvents.Reader.ReadAsync(timeout.Token)).Should().Be(3);
    } finally {
      await service.StopAsync(timeout.Token);
    }
    service.ExecuteTask!.IsCompleted.Should().BeTrue();
  }

  private sealed class TestDockerProvider(IDockerClient dockerClient) : IDockerProvider {
    public IDockerClient DockerClient { get; } = dockerClient;
  }

  private sealed class TestProxyConfigProvider(IChangeNotifier notifier) : IXiangyaoProxyConfigProvider {
    public XiangyaoProxyConfig Config => throw new NotSupportedException();

    public IChangeNotifier Notifier { get; } = notifier;

    public IProxyConfig GetConfig() {
      throw new NotSupportedException();
    }

    public void Update() {
      this.Notifier.Notify();
    }
  }
}
