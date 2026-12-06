namespace Xiangyao;

using Xiangyao.Docker;

internal class DockerMonitorHostedService(
    IDockerProvider dockerProvider,
    IXiangyaoProxyConfigProvider proxyConfigProvider,
    ILogger<DockerMonitorHostedService> logger,
    ILoggerFactory loggerFactory)
    : BackgroundService {
  private static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(60);

  private IDockerClient dockerClient = default!;
  private Task backgroundTask = default!;

  internal TimeSpan RefreshInterval { get; init; } = DefaultRefreshInterval;

  public override async Task StartAsync(CancellationToken cancellationToken) {
    logger.LogInformation("Starting...");

    this.dockerClient = dockerProvider.DockerClient;

    this.backgroundTask = this.dockerClient.MonitorEventsAsync(
        new ContainerEventsParameters {
        },
        new MessageProgress(proxyConfigProvider, loggerFactory.CreateLogger<MessageProgress>()),
        cancellationToken: cancellationToken);

    proxyConfigProvider.Update();

    await base.StartAsync(cancellationToken);
  }

  public override async Task StopAsync(CancellationToken cancellationToken) {
    logger.LogInformation("Stopping...");
    this.backgroundTask = default!;
    await base.StopAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    while (!stoppingToken.IsCancellationRequested) {
      _ = await proxyConfigProvider.Notifier.Reader.ReadAsync(stoppingToken);

      logger.LogDebug("Refreshing configuration after a Docker event");

      try {
        await proxyConfigProvider.Notifier.HandleAsync();
      } catch (Exception ex) {
        logger.LogError(ex, "Error updating configuration");

        // Queue one retry; events written during the refresh interval are coalesced
        // by the bounded channel.
        proxyConfigProvider.Update();
      }

      await Task.Delay(this.RefreshInterval, stoppingToken);
    }
  }
}
