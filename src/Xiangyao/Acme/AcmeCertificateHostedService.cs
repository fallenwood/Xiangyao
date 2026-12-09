namespace Xiangyao;

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Xiangyao.Acme;

internal sealed class AcmeCertificateHostedService(
  AcmeDomainProvider domainProvider,
  string certificateDirectory,
  Func<string[], CancellationToken, Task<AcmeCertificateBundle>> issueCertificate,
  TimeProvider timeProvider,
  ILogger<AcmeCertificateHostedService> logger) : BackgroundService {

  internal static readonly TimeSpan RenewalCheckInterval = TimeSpan.FromHours(12);
  internal static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(30);
  private static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(30);
  private volatile SslStreamCertificateContext? certificateContext;
  private string[] certificateDomains = [];

  internal void ConfigureHttps(HttpsConnectionAdapterOptions https) {
    // A selector allows Kestrel to start before HTTP-01 has provided a certificate.
    https.ServerCertificateSelector = (_, _) => this.certificateContext?.TargetCertificate;
    https.OnAuthenticate = (_, authentication) => {
      if (this.certificateContext is { } context) {
        authentication.ServerCertificateSelectionCallback = null;
        authentication.ServerCertificate = null;
        authentication.ServerCertificateContext = context;
      }
    };
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    this.TryLoadExistingCertificate();
    var retryDelay = InitialRetryDelay;
    string[] previousDomains = [];

    while (!stoppingToken.IsCancellationRequested) {
      var domains = domainProvider.GetLatestDomains();
      if (!domains.SequenceEqual(previousDomains, StringComparer.Ordinal)) {
        retryDelay = InitialRetryDelay;
        previousDomains = domains;
      }

      var nextCheck = RenewalCheckInterval;
      if (domains.Length > 0 && this.NeedsRenewal(domains)) {
        try {
          logger.LogInformation("Obtaining certificate for domains: {Domains}", string.Join(", ", domains));
          var bundle = await issueCertificate(domains, stoppingToken);
          var context = CreateCertificateContext(bundle.Pkcs12);
          bundle.Save(certificateDirectory, "xiangyao");
          this.certificateContext = context;
          this.certificateDomains = domains;
          retryDelay = InitialRetryDelay;
          logger.LogInformation("Certificate obtained successfully");
        } catch (Exception ex) when (!stoppingToken.IsCancellationRequested) {
          nextCheck = retryDelay;
          retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
          logger.LogError(ex, "Failed to obtain certificate; retrying in {Delay}", nextCheck);
        }
      }

      await domainProvider.WaitForChangeAsync(nextCheck, timeProvider, stoppingToken);
    }
  }

  private void TryLoadExistingCertificate() {
    var pfxPath = Path.Combine(certificateDirectory, "xiangyao.pfx");
    if (!File.Exists(pfxPath)) {
      return;
    }

    try {
      var context = CreateCertificateContext(File.ReadAllBytes(pfxPath));
      var certificate = context.TargetCertificate;
      var now = timeProvider.GetUtcNow().UtcDateTime;
      if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now) {
        logger.LogInformation("Existing certificate is outside its validity period");
        return;
      }

      this.certificateContext = context;
      // Older Xiangyao versions persisted a leaf-only PFX. Keep serving it while reissuing the full chain.
      if (context.IntermediateCertificates.Count > 0) {
        var san = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault();
        this.certificateDomains = AcmeDomainProvider.Normalize(san?.EnumerateDnsNames() ?? []);
      }
      logger.LogInformation("Loaded existing certificate, expires {Expiry}", certificate.NotAfter);
    } catch (Exception ex) {
      logger.LogWarning(ex, "Failed to load existing certificate from {Path}", pfxPath);
    }
  }

  private bool NeedsRenewal(string[] domains) {
    return this.certificateContext is not { } current ||
      current.TargetCertificate.NotAfter.ToUniversalTime() - timeProvider.GetUtcNow().UtcDateTime <= RenewalWindow ||
      !domains.SequenceEqual(this.certificateDomains, StringComparer.Ordinal);
  }

  private static SslStreamCertificateContext CreateCertificateContext(byte[] pfx) {
    // Schannel requires a persisted key association; elsewhere keep the private key in memory.
    var keyStorage = OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
    var certificates = X509CertificateLoader.LoadPkcs12Collection(pfx, "", keyStorage);
    try {
      var leaf = certificates.Single(certificate => certificate.HasPrivateKey);
      var chain = new X509Certificate2Collection(certificates);
      chain.Remove(leaf);
      return SslStreamCertificateContext.Create(leaf, chain, offline: true);
    } catch {
      foreach (var certificate in certificates) {
        certificate.Dispose();
      }
      throw;
    }
  }

}
