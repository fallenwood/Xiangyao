namespace Xingyao.Benchmarks;

using BenchmarkDotNet.Running;

public static class Program {
  public static void Main(string[] args) {
    if (args.Length == 0) {
      BenchmarkRunner.Run(typeof(Program).Assembly);
    } else {
      BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
  }
}

