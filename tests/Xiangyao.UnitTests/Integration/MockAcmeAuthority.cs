namespace Xiangyao.UnitTests.Integration;

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Xiangyao.Acme;

internal sealed class MockAcmeAuthority : HttpMessageHandler {
  private const string Origin = "https://mock-ca.test";
  private const string Domain = "localhost";
  public const string ChallengeToken = "integration-token";
  private readonly AcmeCertificateAuthority authority;
  private readonly TaskCompletionSource<Uri> validationTarget = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly HttpClient validator = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
  private readonly RSA rootKey = RSA.Create(2048);
  private readonly RSA intermediateKey = RSA.Create(2048);
  private readonly X509Certificate2 intermediate;
  private string? keyAuthorization;
  private string? certificatePem;
  private bool authorized;
  private int nonce;
  private int eabRequests;
  private int validations;

  public X509Certificate2 Root { get; }
  public int EabRequests => Volatile.Read(ref this.eabRequests);
  public int Validations => Volatile.Read(ref this.validations);

  public MockAcmeAuthority(AcmeCertificateAuthority authority) {
    this.authority = authority;
    var now = DateTimeOffset.UtcNow;
    var rootRequest = new CertificateRequest("CN=Mock ACME Root", this.rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
    this.Root = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));

    var intermediateRequest = new CertificateRequest("CN=Mock ACME Intermediate", this.intermediateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
    using var intermediateCertificate = intermediateRequest.Create(this.Root, now.AddHours(-12), now.AddMonths(6), [1]);
    this.intermediate = intermediateCertificate.CopyWithPrivateKey(this.intermediateKey);
  }

  public void SetValidationTarget(Uri target) => this.validationTarget.SetResult(target);

  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
    var url = request.RequestUri!.AbsoluteUri;
    if (request.Method == HttpMethod.Get && url == AcmeDirectoryUrls.GetDirectoryUrl(this.authority)) {
      return this.Json(new { newNonce = Origin + "/nonce", newAccount = Origin + "/account", newOrder = Origin + "/new-order" });
    }
    if (request.Method == HttpMethod.Head && url == Origin + "/nonce") {
      return this.Respond(HttpStatusCode.OK);
    }
    if (request.Method == HttpMethod.Post && url == ZeroSslExternalAccountBindingProvider.Endpoint && this.authority == AcmeCertificateAuthority.ZeroSsl) {
      (await request.Content!.ReadAsStringAsync(cancellationToken)).Should().Be("email=integration%40example.test");
      Interlocked.Increment(ref this.eabRequests);
      return this.Json(new { eab_kid = "mock-eab", eab_hmac_key = Base64Url.EncodeToString("mock secret"u8) });
    }
    if (request.Method != HttpMethod.Post || !url.StartsWith(Origin + "/", StringComparison.Ordinal)) {
      throw new InvalidOperationException($"Unexpected mock ACME request: {request.Method} {url}");
    }

    request.Content!.Headers.ContentType!.MediaType.Should().Be("application/jose+json");
    using var envelope = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
    using var header = DecodeJson(envelope.RootElement.GetProperty("protected").GetString()!);
    header.RootElement.GetProperty("url").GetString().Should().Be(url);
    header.RootElement.GetProperty("nonce").GetString().Should().Be($"nonce-{this.nonce}");
    var encodedPayload = envelope.RootElement.GetProperty("payload").GetString()!;
    using var payload = encodedPayload.Length == 0 ? null : DecodeJson(encodedPayload);

    switch (request.RequestUri.AbsolutePath) {
      case "/account": {
        var account = payload!.RootElement;
        account.GetProperty("termsOfServiceAgreed").GetBoolean().Should().BeTrue();
        if (this.authority == AcmeCertificateAuthority.ZeroSsl) {
          var eab = account.GetProperty("externalAccountBinding");
          var protectedEab = eab.GetProperty("protected").GetString()!;
          using var eabHeader = DecodeJson(protectedEab);
          eabHeader.RootElement.GetProperty("kid").GetString().Should().Be("mock-eab");
          var signature = HMACSHA256.HashData("mock secret"u8, Encoding.ASCII.GetBytes(protectedEab + "." + eab.GetProperty("payload").GetString()));
          eab.GetProperty("signature").GetString().Should().Be(Base64Url.EncodeToString(signature));
        }
        var jwk = header.RootElement.GetProperty("jwk").GetRawText();
        this.keyAuthorization = ChallengeToken + "." + Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(jwk)));
        return this.Json(new { status = "valid", contact = new[] { "mailto:integration@example.test" } }, Origin + "/account/1");
      }
      case "/new-order":
        payload!.RootElement.GetProperty("identifiers")[0].GetProperty("value").GetString().Should().Be(Domain);
        return this.Order("pending");
      case "/authorization":
        return this.Json(new { status = this.authorized ? "valid" : "pending", identifier = new { type = "dns", value = Domain }, challenges = new[] { Challenge() } });
      case "/challenge": {
        var target = await this.validationTarget.Task.WaitAsync(cancellationToken);
        using var response = await this.validator.GetAsync(new Uri(target, "/.well-known/acme-challenge/" + ChallengeToken), cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(cancellationToken)).Should().Be(this.keyAuthorization);
        this.authorized = true;
        Interlocked.Increment(ref this.validations);
        return this.Json(Challenge());
      }
      case "/finalize": {
        this.authorized.Should().BeTrue();
        var csr = Base64Url.DecodeFromChars(payload!.RootElement.GetProperty("csr").GetString()!);
        var signingRequest = CertificateRequest.LoadSigningRequest(csr, HashAlgorithmName.SHA256,
          CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions, RSASignaturePadding.Pkcs1);
        signingRequest.SubjectName.Name.Should().Be("CN=" + Domain);
        using var leaf = signingRequest.Create(this.intermediate, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(90), [2]);
        this.certificatePem = leaf.ExportCertificatePem() + "\n" + this.intermediate.ExportCertificatePem() + "\n";
        return this.Order("processing");
      }
      case "/order/1":
        return this.Order("valid", Origin + "/certificate");
      case "/certificate": {
        var response = this.Respond(HttpStatusCode.OK);
        response.Content = new StringContent(this.certificatePem!, Encoding.ASCII, "application/pem-certificate-chain");
        return response;
      }
      default:
        throw new InvalidOperationException($"Unexpected mock ACME endpoint {url}");
    }
  }

  private static object Challenge() => new { type = "http-01", status = "pending", url = Origin + "/challenge", token = ChallengeToken };

  private HttpResponseMessage Order(string status, string? certificate = null) =>
    this.Json(new { status, authorizations = new[] { Origin + "/authorization" }, finalize = Origin + "/finalize", certificate }, Origin + "/order/1");

  private static JsonDocument DecodeJson(string encoded) => JsonDocument.Parse(Base64Url.DecodeFromChars(encoded));

  private HttpResponseMessage Json(object body, string? location = null) {
    var response = this.Respond(location is null ? HttpStatusCode.OK : HttpStatusCode.Created);
    response.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
    if (location is not null) {
      response.Headers.Location = new Uri(location);
    }
    return response;
  }

  private HttpResponseMessage Respond(HttpStatusCode status) {
    var response = new HttpResponseMessage(status);
    response.Headers.Add("Replay-Nonce", $"nonce-{++this.nonce}");
    return response;
  }

  protected override void Dispose(bool disposing) {
    if (disposing) {
      this.validator.Dispose();
      this.intermediate.Dispose();
      this.Root.Dispose();
      this.intermediateKey.Dispose();
      this.rootKey.Dispose();
    }
    base.Dispose(disposing);
  }
}
