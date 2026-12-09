namespace Xiangyao;

using System.Threading.Channels;

public interface IChangeNotifier {
  public ChannelReader<bool> Reader { get; }
  public void Notify();
  public ValueTask HandleAsync(CancellationToken cancellationToken = default);
}

public class NoopChangeNotifier : IChangeNotifier {
  private readonly Channel<bool> channel = ChangeNotifier.CreateChannel();

  public ChannelReader<bool> Reader => this.channel.Reader;

  public ValueTask HandleAsync(CancellationToken cancellationToken = default) {
    return ValueTask.CompletedTask;
  }

  public void Notify() { }
}

public class ChangeNotifier(Func<CancellationToken, ValueTask> action) : IChangeNotifier {
  private readonly Channel<bool> channel = CreateChannel();

  public ChangeNotifier(Func<ValueTask> action) : this(_ => action()) { }

  public ChannelReader<bool> Reader => this.channel.Reader;

  public void Notify() {
    _ = this.channel.Writer.TryWrite(true);
  }

  public ValueTask HandleAsync(CancellationToken cancellationToken = default) {
    return action(cancellationToken);
  }

  internal static Channel<bool> CreateChannel() {
    return Channel.CreateBounded<bool>(new BoundedChannelOptions(1) {
      FullMode = BoundedChannelFullMode.DropWrite,
      SingleReader = true,
      SingleWriter = false,
    });
  }
}
