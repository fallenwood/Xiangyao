namespace Xiangyao;

using Xiangyao.Docker;

internal class DockerMonitorHostedService(
    IDockerProvider dockerProvider,
    IXiangyaoProxyConfigProvider proxyConfigProvider,
    ILogger<DockerMonitorHostedService> logger,
    ILoggerFactory loggerFactory) : BackgroundService {
  private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

  internal TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(60);
  internal TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);
  internal TimeProvider Clock { get; init; } = TimeProvider.System;

  protected override Task ExecuteAsync(CancellationToken stoppingToken) {
    return Task.WhenAll(this.MonitorAsync(stoppingToken), this.RefreshAsync(stoppingToken));
  }

  private async Task MonitorAsync(CancellationToken stoppingToken) {
    var delay = this.InitialReconnectDelay;
    var progress = new MessageProgress(proxyConfigProvider, loggerFactory.CreateLogger<MessageProgress>());
    var parameters = new ContainerEventsParameters {
      OnConnected = () => {
        delay = this.InitialReconnectDelay;
        // Container state may have changed while the event stream was unavailable.
        proxyConfigProvider.Update();
      },
    };

    while (!stoppingToken.IsCancellationRequested) {
      try {
        await dockerProvider.DockerClient.MonitorEventsAsync(parameters, progress, stoppingToken);
        if (!stoppingToken.IsCancellationRequested) {
          logger.LogWarning("Docker event stream ended; reconnecting in {Delay}", delay);
        }
      } catch (Exception ex) when (!stoppingToken.IsCancellationRequested) {
        logger.LogWarning(ex, "Docker event stream failed; reconnecting in {Delay}", delay);
      }

      await Task.Delay(delay, this.Clock, stoppingToken);
      delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
    }
  }

  private async Task RefreshAsync(CancellationToken stoppingToken) {
    while (!stoppingToken.IsCancellationRequested) {
      _ = await proxyConfigProvider.Notifier.Reader.ReadAsync(stoppingToken);
      logger.LogDebug("Refreshing configuration after a Docker notification");

      try {
        await proxyConfigProvider.Notifier.HandleAsync(stoppingToken);
      } catch (Exception ex) when (!stoppingToken.IsCancellationRequested) {
        logger.LogError(ex, "Error updating configuration");
        proxyConfigProvider.Update();
      }

      await Task.Delay(this.RefreshInterval, this.Clock, stoppingToken);
    }
  }
}
