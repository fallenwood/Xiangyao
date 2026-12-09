namespace Xiangyao;

using System.Threading.Channels;

public interface IAcmeDomainProvider {
  string[] DomainNames { get; }
  void SetDomainNames(string[] domainNames);
}

public class AcmeDomainProvider : IAcmeDomainProvider {
  private readonly Lock gate = new();
  private readonly bool hasExplicitDomains;
  private readonly Channel<bool> changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) {
    SingleReader = true,
    FullMode = BoundedChannelFullMode.DropWrite,
  });
  private volatile string[] domainNames;

  public AcmeDomainProvider() : this([]) { }

  internal AcmeDomainProvider(string[] explicitDomains) {
    this.domainNames = Normalize(explicitDomains);
    this.hasExplicitDomains = this.domainNames.Length > 0;
  }

  public string[] DomainNames => this.domainNames;

  public void SetDomainNames(string[] domainNames) {
    if (this.hasExplicitDomains) {
      return;
    }

    var normalized = Normalize(domainNames);
    lock (this.gate) {
      if (!this.domainNames.SequenceEqual(normalized, StringComparer.Ordinal)) {
        this.domainNames = normalized;
        this.changes.Writer.TryWrite(true);
      }
    }
  }

  internal string[] GetLatestDomains() {
    lock (this.gate) {
      this.changes.Reader.TryRead(out _);
      return this.domainNames;
    }
  }

  internal async ValueTask WaitForChangeAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken stoppingToken) {
    using var timer = new CancellationTokenSource(delay, timeProvider);
    using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timer.Token);
    try {
      await this.changes.Reader.WaitToReadAsync(wait.Token);
    } catch (OperationCanceledException) when (timer.IsCancellationRequested && !stoppingToken.IsCancellationRequested) {
      // The scheduled renewal check or retry is due.
    }
  }

  internal static string[] Normalize(IEnumerable<string> domains) {
    return domains.Select(domain => domain.Trim().TrimEnd('.').ToLowerInvariant())
      .Where(domain => domain.Length > 0)
      .Distinct(StringComparer.Ordinal)
      .Order(StringComparer.Ordinal)
      .ToArray();
  }
}
