using Microsoft.Extensions.Logging.Abstractions;
using System.Threading.Channels;
using Xiangyao.Docker;
using Yarp.ReverseProxy.Configuration;

namespace Xiangyao.UnitTests.Docker;

public class DockerMonitorHostedServiceTests {
  [Fact]
  public async Task ExecuteAsync_CoalescesAndRateLimitsDockerEvents() {
    var handledEvents = Channel.CreateUnbounded<int>();
    var handledCount = 0;
    var notifier = new ChangeNotifier(() => {
      _ = handledEvents.Writer.TryWrite(Interlocked.Increment(ref handledCount));
      return ValueTask.CompletedTask;
    });
    var provider = new TestProxyConfigProvider(notifier);
    var service = new DockerMonitorHostedService(
      new TestDockerProvider(),
      provider,
      NullLogger<DockerMonitorHostedService>.Instance,
      NullLoggerFactory.Instance) {
        RefreshInterval = TimeSpan.FromMilliseconds(200),
      };

    await service.StartAsync(CancellationToken.None);

    try {
      (await handledEvents.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2))).Should().Be(1);

      for (var index = 0; index < 20; index++) {
        provider.Update();
      }

      await Task.Delay(75);
      handledEvents.Reader.TryRead(out _).Should().BeFalse();

      (await handledEvents.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2))).Should().Be(2);

      await Task.Delay(100);
      handledEvents.Reader.TryRead(out _).Should().BeFalse();
      notifier.Reader.TryRead(out _).Should().BeFalse();
    } finally {
      await service.StopAsync(CancellationToken.None);
    }
  }

  private sealed class TestDockerProvider : IDockerProvider {
    public IDockerClient DockerClient { get; } = new TestDockerClient();
  }

  private sealed class TestDockerClient : IDockerClient {
    public ValueTask<ListContainerResponse[]> ListContainersAsync() {
      return ValueTask.FromResult(Array.Empty<ListContainerResponse>());
    }

    public Task MonitorEventsAsync(
      ContainerEventsParameters parameters,
      IProgress<MonitorEvent> progress,
      CancellationToken cancellationToken) {
      return Task.CompletedTask;
    }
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
