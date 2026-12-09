namespace Xiangyao.UnitTests.Acme;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Security;
using Xiangyao.Acme;

public sealed class AcmeCertificateHostedServiceTests {
  [Fact]
  public async Task DiscoversDomainsImmediatelyAndRetriesWithBackoff() {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var clock = new ControlledTimeProvider();
    var provider = new AcmeDomainProvider();
    var attempts = Channel.CreateUnbounded<string[]>();
    using var service = CreateService(provider, Path.GetTempPath(), (domains, _) => {
      attempts.Writer.TryWrite(domains);
      throw new HttpRequestException("Temporary ACME failure");
    }, clock);

    await service.StartAsync(timeout.Token);
    try {
      var firstCheck = await clock.WaitForTimerAsync(timeout.Token);
      firstCheck.Delay.Should().Be(AcmeCertificateHostedService.RenewalCheckInterval);
      provider.SetDomainNames(["EXAMPLE.test.", "example.test"]);
      (await attempts.Reader.ReadAsync(timeout.Token)).Should().Equal("example.test");

      var firstRetry = await clock.WaitForTimerAsync(timeout.Token);
      firstRetry.Delay.Should().Be(AcmeCertificateHostedService.InitialRetryDelay);
      provider.SetDomainNames(["example.test"]);
      attempts.Reader.TryRead(out _).Should().BeFalse();
      firstRetry.Fire();
      (await attempts.Reader.ReadAsync(timeout.Token)).Should().Equal("example.test");
      var secondRetry = await clock.WaitForTimerAsync(timeout.Token);
      secondRetry.Delay.Should().Be(firstRetry.Delay * 2);

      provider.SetDomainNames(["new.example.test"]);
      (await attempts.Reader.ReadAsync(timeout.Token)).Should().Equal("new.example.test");
      (await clock.WaitForTimerAsync(timeout.Token)).Delay.Should().Be(firstRetry.Delay);
    } finally {
      await service.StopAsync(timeout.Token);
    }
  }

  [Fact]
  public async Task FullChainIsPersistedAndServedAfterRestart() {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var clock = new ControlledTimeProvider();
    var directory = Directory.CreateTempSubdirectory();
    using var rootKey = RSA.Create(2048);
    using var intermediateKey = RSA.Create(2048);
    using var leafKey = RSA.Create(2048);
    var now = DateTimeOffset.UtcNow;
    var rootRequest = new CertificateRequest("CN=Test Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
    using var root = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));

    var intermediateRequest = new CertificateRequest("CN=Test Intermediate", intermediateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
    using var intermediateCert = intermediateRequest.Create(root, now.AddHours(-12), now.AddMonths(6), [1]);
    using var intermediate = intermediateCert.CopyWithPrivateKey(intermediateKey);

    var leafRequest = new CertificateRequest("CN=example.test", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName("example.test");
    leafRequest.CertificateExtensions.Add(san.Build());
    using var leaf = leafRequest.Create(intermediate, now.AddHours(-1), now.AddDays(90), [2]);
    var fullChain = leaf.ExportCertificatePem() + "\n" + intermediate.ExportCertificatePem() + "\n";
    var bundle = AcmeCertificateManagerV2.CreateCertificateBundle(fullChain, DotNetUtilities.GetRsaKeyPair(leafKey), "example.test");
    var provider = new AcmeDomainProvider(["example.test"]);
    provider.SetDomainNames(["ignored.example.test"]);

    try {
      using (var issuer = CreateService(provider, directory.FullName, (domains, _) => {
        domains.Should().Equal("example.test");
        return Task.FromResult(bundle);
      }, clock)) {
        await issuer.StartAsync(timeout.Token);
        try {
          (await clock.WaitForTimerAsync(timeout.Token)).Delay.Should().Be(AcmeCertificateHostedService.RenewalCheckInterval);
          (await File.ReadAllTextAsync(Path.Combine(directory.FullName, "xiangyao.pem"), timeout.Token)).Should().Be(fullChain);
        } finally {
          await issuer.StopAsync(timeout.Token);
        }
      }

      var issuanceAttempts = 0;
      using var restored = CreateService(provider, directory.FullName, (_, _) => {
        Interlocked.Increment(ref issuanceAttempts);
        throw new InvalidOperationException("A matching certificate should be reused");
      }, clock);
      await restored.StartAsync(timeout.Token);
      try {
        (await clock.WaitForTimerAsync(timeout.Token)).Delay.Should().Be(AcmeCertificateHostedService.RenewalCheckInterval);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(restored.ConfigureHttps)));
        await using var app = builder.Build();
        await app.StartAsync(timeout.Token);

        var port = new Uri(app.Urls.Single()).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
        await using var tls = new SslStream(client.GetStream());
        var policy = new X509ChainPolicy {
          TrustMode = X509ChainTrustMode.CustomRootTrust,
          DisableCertificateDownloads = true,
          RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(root);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
          TargetHost = "example.test",
          CertificateChainPolicy = policy,
        }, timeout.Token);
        tls.RemoteCertificate!.GetCertHashString().Should().Be(leaf.Thumbprint);
        Volatile.Read(ref issuanceAttempts).Should().Be(0);
      } finally {
        await restored.StopAsync(timeout.Token);
      }
    } finally {
      directory.Delete(recursive: true);
    }
  }

  private static AcmeCertificateHostedService CreateService(
    AcmeDomainProvider provider, string directory,
    Func<string[], CancellationToken, Task<AcmeCertificateBundle>> issueCertificate, TimeProvider clock) {
    return new AcmeCertificateHostedService(provider, directory, issueCertificate, clock, NullLogger<AcmeCertificateHostedService>.Instance);
  }

}
