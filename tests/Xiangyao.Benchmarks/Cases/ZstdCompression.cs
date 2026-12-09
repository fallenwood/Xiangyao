namespace Xiangyao.Benchmarks;

using System.Text;
using BenchmarkDotNet.Attributes;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;
using Xiangyao.Utils;
using ZstdSharp;

[MemoryDiagnoser]
public class ZstdCompressionBenchmarks {
  private const int ChunkSize = 64 * 1024;
  private const int CompressionLevel = 3;
  private readonly ICompressionProvider builtin = new ZstandardCompressionProvider(Options.Create(new ZstandardCompressionProviderOptions {
    CompressionOptions = new() { Quality = CompressionLevel },
  }));
  private readonly ICompressionProvider port = new ZstdCompressionProvider(new ZstdCompressionProviderOptions { Level = CompressionLevel });
  private byte[] payload = null!;
  private MemoryStream output = null!;

  public enum Body {
    Json1KiB,
    Json64KiB,
    Json1MiB,
    Random64KiB,
  }

  [Params(Body.Json1KiB, Body.Json64KiB, Body.Json1MiB, Body.Random64KiB)]
  public Body Payload { get; set; }

  [GlobalSetup]
  public async Task Setup() {
    this.payload = this.Payload switch {
      Body.Json1KiB => CreateJson(1024),
      Body.Json64KiB => CreateJson(64 * 1024),
      Body.Json1MiB => CreateJson(1024 * 1024),
      Body.Random64KiB => CreateRandom(64 * 1024),
      _ => throw new ArgumentOutOfRangeException(nameof(this.Payload)),
    };
    // Reuse the destination across requests so its allocation and growth aren't measured.
    this.output = new MemoryStream(this.payload.Length + 16 * 1024);

    var builtinBytes = await this.CompressAndVerify(this.builtin);
    var portBytes = await this.CompressAndVerify(this.port);
    Console.WriteLine($"{this.Payload} compressed size: built-in {builtinBytes} B, port {portBytes} B");
  }

  [GlobalCleanup]
  public void Cleanup() => this.output.Dispose();

  [Benchmark(Baseline = true)]
  public ValueTask<int> Port() => this.Compress(this.port);

  [Benchmark]
  public ValueTask<int> BuiltIn() => this.Compress(this.builtin);

  private async ValueTask<int> Compress(ICompressionProvider provider) {
    this.output.SetLength(0);
    await using (var stream = provider.CreateStream(this.output)) {
      for (var offset = 0; offset < this.payload.Length; offset += ChunkSize) {
        var count = Math.Min(ChunkSize, this.payload.Length - offset);
        await stream.WriteAsync(this.payload.AsMemory(offset, count));
      }
    }
    return (int)this.output.Length;
  }

  private async Task<int> CompressAndVerify(ICompressionProvider provider) {
    var size = await this.Compress(provider);
    this.output.Position = 0;
    using var decoded = new MemoryStream(this.payload.Length);
    using var decoder = new DecompressionStream(this.output, leaveOpen: true);
    decoder.CopyTo(decoded);
    if (!this.payload.AsSpan().SequenceEqual(decoded.GetBuffer().AsSpan(0, (int)decoded.Length))) {
      throw new InvalidOperationException($"{provider.GetType().Name} did not round-trip {this.Payload}.");
    }
    return size;
  }

  private static byte[] CreateJson(int size) {
    var random = new Random(42);
    var json = new StringBuilder(size).Append('[');
    for (var id = 0; ; id++) {
      var row = $$"""{"id":{{id}},"method":"GET","path":"/api/items/{{random.Next(1000)}}","status":200,"durationUs":{{random.Next(50, 20000)}},"traceId":"{{random.NextInt64():x16}}"}""";
      var separatorLength = id == 0 ? 0 : 1;
      if (json.Length + separatorLength + row.Length >= size) {
        break;
      }
      if (separatorLength != 0) {
        json.Append(',');
      }
      json.Append(row);
    }
    json.Append(' ', size - json.Length - 1).Append(']');
    return Encoding.UTF8.GetBytes(json.ToString());
  }

  private static byte[] CreateRandom(int size) {
    var bytes = new byte[size];
    new Random(42).NextBytes(bytes);
    return bytes;
  }
}
