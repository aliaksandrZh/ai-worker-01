using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PiAgent.RunWorker.Incus;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The hardened Incus transport (ticket #92): one HTTPS client factory serving the
/// provisioning client and the readiness check — the TLS client certificate from the
/// host-managed secret file, the daemon's endpoint as the base address, and the project
/// `azh` scoping on every request (the restricted trust-store certificate is refused
/// outside its project, so scoping is the transport's contract, not a per-call concern).
/// The fake inner handler stands in for TLS, so these tests observe URL rewriting and
/// configuration; the certificate loader and the server-cert pin decision are tested as
/// pure functions.
/// </summary>
public sealed class IncusTlsClientTests
{
    private static IncusOptions Options(string? project = "azh") => new()
    {
        Endpoint = "https://127.0.0.1:8443",
        CertificateFile = "unused-for-transport-shape.pem", // the fake inner handler needs no real cert
        Project = project ?? "",
    };

    private static HttpClient Client(FakeIncusHandler inner, IncusOptions? options = null) =>
        IncusTlsClient.Create(options ?? Options(), inner);

    [Fact]
    public async Task Create_scopes_every_request_to_the_project()
    {
        var inner = new FakeIncusHandler().Route(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = Client(inner);

        await client.GetAsync("/1.0/instances");

        Assert.Equal("/1.0/instances?project=azh", inner.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task Create_preserves_existing_query_parameters_and_appends_the_project()
    {
        var inner = new FakeIncusHandler().Route(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = Client(inner);

        await client.GetAsync("/1.0/instances?type=virtual-machine");

        Assert.Equal("/1.0/instances?type=virtual-machine&project=azh", inner.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task Create_does_not_duplicate_a_project_param_the_daemon_already_included()
    {
        // Incus echoes operation URLs with `?project=`; the wait GET must not stack a second one
        var inner = new FakeIncusHandler().Route(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = Client(inner);

        await client.GetAsync("/1.0/operations/op-1?project=azh");

        Assert.Equal("/1.0/operations/op-1?project=azh", inner.Requests[0].PathAndQuery);
    }

    [Fact]
    public async Task Create_addresses_the_configured_endpoint()
    {
        var inner = new FakeIncusHandler().Route(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = IncusTlsClient.Create(Options(), inner);

        await client.GetAsync("/1.0");

        var uri = inner.Requests[0].RequestUri!;
        Assert.Equal("127.0.0.1", uri.Host);
        Assert.Equal(8443, uri.Port);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
    }

    [Fact]
    public void Create_throws_when_the_client_certificate_is_not_configured()
    {
        // the production path (no inner handler): the certificate is required before any
        // request can be made
        Assert.Throws<IncusConfigurationException>(() =>
            IncusTlsClient.Create(new IncusOptions { Endpoint = "https://127.0.0.1:8443", Project = "azh", CertificateFile = "" }));
    }

    // ---- the client certificate loader (the secret file's contract) ----

    private static (string BundlePath, string Fingerprint) WritePemBundle()
    {
        var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=azh-worker-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        // the openssl `cat` shape the operator's setup script produces: every PEM section
        // newline-terminated (ExportCertificatePem omits the trailing newline)
        var bundlePath = Path.Combine(Path.GetTempPath(), $"incus-client-{Guid.NewGuid():N}.pem");
        File.WriteAllText(bundlePath, cert.ExportCertificatePem().TrimEnd() + "\n" + rsa.ExportPkcs8PrivateKeyPem().TrimEnd() + "\n");
        return (bundlePath, Convert.ToHexString(cert.GetCertHash()) );
    }

    [Fact]
    public void LoadClientCertificate_reads_a_pem_bundle_with_the_private_key()
    {
        var (bundlePath, fingerprint) = WritePemBundle();
        try
        {
            using var certificate = IncusTlsClient.LoadClientCertificate(bundlePath);

            Assert.True(certificate.HasPrivateKey);
            Assert.Equal(fingerprint, Convert.ToHexString(certificate.GetCertHash()));
        }
        finally
        {
            File.Delete(bundlePath);
        }
    }

    [Fact]
    public void LoadClientCertificate_names_the_file_when_it_is_missing()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.pem");

        var exception = Assert.Throws<IncusConfigurationException>(() => IncusTlsClient.LoadClientCertificate(missing));

        Assert.Contains(missing, exception.Message);
    }

    // ---- the server-certificate pin decision (optional fingerprint pin; the endpoint is
    // host-loopback and the trust anchor is the client certificate itself) ----

    [Fact]
    public void ServerCert_accepts_a_self_signed_daemon_when_no_fingerprint_is_pinned()
    {
        using var cert = SelfSigned();
        Assert.True(IncusTlsClient.ServerCertAccepted(cert, serverFingerprint: ""));
    }

    [Fact]
    public void ServerCert_accepts_the_daemon_cert_whose_sha256_matches_the_pin()
    {
        using var cert = SelfSigned();
        // the operator's pin source of truth: the setup script's `openssl x509 -noout
        // -fingerprint -sha256` — the same SHA-256 over the DER certificate
        var pin = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant();

        Assert.True(IncusTlsClient.ServerCertAccepted(cert, pin));
    }

    [Fact]
    public void ServerCert_refuses_a_daemon_cert_that_does_not_match_the_pin()
    {
        using var cert = SelfSigned();

        Assert.False(IncusTlsClient.ServerCertAccepted(cert, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
    }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=incus-server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
    }
}
