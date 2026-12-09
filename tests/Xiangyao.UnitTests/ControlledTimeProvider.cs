namespace Xiangyao.UnitTests;

using System.Threading.Channels;

internal sealed class ControlledTimeProvider : TimeProvider {
  private readonly Channel<ControlledTimer> timers = Channel.CreateUnbounded<ControlledTimer>();

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
    var timer = new ControlledTimer(callback, state, dueTime);
    this.timers.Writer.TryWrite(timer);
    return timer;
  }

  public ValueTask<ControlledTimer> WaitForTimerAsync(CancellationToken cancellationToken) {
    return this.timers.Reader.ReadAsync(cancellationToken);
  }

  internal sealed class ControlledTimer(TimerCallback callback, object? state, TimeSpan delay) : ITimer {
    private int completed;
    public TimeSpan Delay { get; } = delay;

    public void Fire() {
      if (Interlocked.Exchange(ref this.completed, 1) == 0) {
        callback(state);
      }
    }

    public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
    public void Dispose() => Interlocked.Exchange(ref this.completed, 1);
    public ValueTask DisposeAsync() {
      this.Dispose();
      return ValueTask.CompletedTask;
    }
  }
}
