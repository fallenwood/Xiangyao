namespace Xiangyao;

using Xiangyao.Acme;

internal sealed class AcmeCertificateIssuer(
  IHttp01ChallengeStore challengeStore,
  IHttpClientFactory httpClientFactory,
  string email,
  string certificateDirectory,
  string acmeDirectoryUrl,
  AcmeExternalAccountBindingOptions? externalAccountBinding,
  ILogger logger) {
  private AcmeExternalAccountBindingOptions? resolvedExternalAccountBinding = externalAccountBinding;

  public async Task<AcmeCertificateBundle> IssueAsync(string[] domains, CancellationToken cancellationToken) {
    using var client = new AcmeClient(httpClientFactory.CreateClient(), acmeDirectoryUrl);
    var binding = await this.GetExternalAccountBindingAsync(cancellationToken);
    var manager = new AcmeCertificateManagerV2(client, email, certificateDirectory, new AcmeCertificateManagerOptions {
      PreferredChallengeType = ChallengeType.Http01,
      Http01Store = challengeStore,
      ExternalAccountBinding = binding,
    });
    return await manager.ObtainCertificateBundleAsync(domains, cancellationToken);
  }

  private async Task<AcmeExternalAccountBindingOptions?> GetExternalAccountBindingAsync(CancellationToken cancellationToken) {
    if (this.resolvedExternalAccountBinding is not null ||
      !string.Equals(acmeDirectoryUrl, AcmeDirectoryUrls.ZeroSsl, StringComparison.OrdinalIgnoreCase)) {
      return this.resolvedExternalAccountBinding;
    }

    logger.LogInformation("Obtaining ZeroSSL EAB credentials using account email");
    using var httpClient = httpClientFactory.CreateClient();
    var provider = new ZeroSslExternalAccountBindingProvider(httpClient);
    var cachePath = Path.Combine(certificateDirectory, "zerossl-eab.json");
    this.resolvedExternalAccountBinding = await provider.GetOrCreateAsync(email, cachePath, cancellationToken);
    return this.resolvedExternalAccountBinding;
  }
}
