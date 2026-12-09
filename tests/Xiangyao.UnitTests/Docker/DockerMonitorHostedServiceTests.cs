using Microsoft.Extensions.Logging.Abstractions;
using System.Threading.Channels;
using Xiangyao.Docker;
using Yarp.ReverseProxy.Configuration;

namespace Xiangyao.UnitTests.Docker;

public class DockerMonitorHostedServiceTests {
  [Fact]
  public async Task ExecuteAsync_CoalescesAndRateLimitsDockerEvents() {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var clock = new ControlledTimeProvider();
    var handledEvents = Channel.CreateUnbounded<int>();
    var handledCount = 0;
    var notifier = new ChangeNotifier(() => {
      _ = handledEvents.Writer.TryWrite(Interlocked.Increment(ref handledCount));
      return ValueTask.CompletedTask;
    });
    var provider = new TestProxyConfigProvider(notifier);
    using var service = new DockerMonitorHostedService(
      new TestDockerProvider(),
      provider,
      NullLogger<DockerMonitorHostedService>.Instance,
      NullLoggerFactory.Instance) {
        RefreshInterval = TimeSpan.FromSeconds(60),
        Clock = clock,
      };

    await service.StartAsync(timeout.Token);
    try {
      (await handledEvents.Reader.ReadAsync(timeout.Token)).Should().Be(1);
      var refreshTimer = await clock.WaitForTimerAsync(timeout.Token);
      refreshTimer.Delay.Should().Be(service.RefreshInterval);

      for (var index = 0; index < 20; index++) {
        provider.Update();
      }

      handledEvents.Reader.TryRead(out _).Should().BeFalse();
      refreshTimer.Fire();
      (await handledEvents.Reader.ReadAsync(timeout.Token)).Should().Be(2);
      await clock.WaitForTimerAsync(timeout.Token);
      handledEvents.Reader.TryRead(out _).Should().BeFalse();
      notifier.Reader.TryRead(out _).Should().BeFalse();
    } finally {
      await service.StopAsync(timeout.Token);
    }
  }

  private sealed class TestDockerProvider : IDockerProvider {
    public IDockerClient DockerClient { get; } = new TestDockerClient();
  }

  private sealed class TestDockerClient : IDockerClient {
    public ValueTask<ListContainerResponse[]> ListContainersAsync(CancellationToken cancellationToken = default) {
      return ValueTask.FromResult(Array.Empty<ListContainerResponse>());
    }

    public Task MonitorEventsAsync(
      ContainerEventsParameters parameters,
      IProgress<MonitorEvent> progress,
      CancellationToken cancellationToken) {
      parameters.OnConnected?.Invoke();
      return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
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
