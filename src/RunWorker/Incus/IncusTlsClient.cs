using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace PiAgent.RunWorker.Incus;

/// <summary>A misconfigured hardened transport (ticket #92): a missing or unreadable client
/// certificate file, a malformed PEM bundle. Not a transient provisioning failure — the
/// caller fails closed (the readiness check reports it; the provisioning client refuses to
/// start) instead of retrying.</summary>
public sealed class IncusConfigurationException(string message) : Exception(message);

/// <summary>
/// The hardened Incus transport (ticket #92, amending ADR-0010): the Run Worker is a
/// restricted TLS client — HTTPS to the daemon's listener (`Incus:Endpoint`, default
/// `https://127.0.0.1:8443`) with a client certificate from the host-managed secrets
/// mount (`Incus:CertificateFile`, the same pattern as the GitHub PAT files; never baked
/// into an image, never an environment value). The certificate is trusted by Incus only
/// for the configured project (`Incus:Project`, default `azh`), so every request is
/// scoped to it — the daemon itself refuses everything else (a restricted certificate
/// gets 403 outside its project), and this transport carries the project on every URL.
/// The daemon's self-signed server certificate is accepted as-is (the endpoint is host-
/// loopback and the trust anchor is the client certificate); `Incus:ServerFingerprint`
/// optionally pins it.
/// </summary>
public static class IncusTlsClient
{
    /// <summary>The connect ceiling — a dev-machine daemon on host-loopback connects in
    /// milliseconds; anything longer is an outage, not a wait.</summary>
    private const int ConnectTimeoutSeconds = 5;

    public static HttpClient Create(IncusOptions options, HttpMessageHandler? inner = null)
    {
        if (string.IsNullOrWhiteSpace(options.Project))
            throw new IncusConfigurationException(
                $"project not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.Project)})");
        // the TLS transport is the production path; a caller-provided inner handler (the
        // tests' fake daemon) replaces it and its certificate requirement wholesale
        HttpMessageHandler transport;
        if (inner is null)
        {
            if (string.IsNullOrWhiteSpace(options.CertificateFile))
                throw new IncusConfigurationException(
                    $"client certificate not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.CertificateFile)})");
            var certificate = LoadClientCertificate(options.CertificateFile);
            transport = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = [certificate],
                    RemoteCertificateValidationCallback = (_, serverCertificate, _, _) =>
                        ServerCertAccepted(serverCertificate as X509Certificate2, options.ServerFingerprint),
                },
                ConnectTimeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds),
            };
        }
        else
            transport = inner;
        // the project scoping rides above the TLS transport, so every request — the
        // provisioning client's and the readiness check's alike — is scoped exactly once
        var handler = new IncusProjectQueryHandler(transport, options.Project);
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(options.Endpoint),
            Timeout = Timeout.InfiniteTimeSpan, // callers bound via cancellation/timeout
        };
    }

    /// <summary>The client certificate from one host-managed secret file: a PEM bundle
    /// holding both the certificate and its private key (the shape `openssl req -x509`
    /// concatenation produces). A missing or malformed file fails closed with the path
    /// named — the certificate is a secret the operator provisioned, never generated here.</summary>
    public static X509Certificate2 LoadClientCertificate(string certificateFile)
    {
        string bundle;
        try
        {
            bundle = File.ReadAllText(certificateFile);
        }
        catch (Exception exception)
        {
            throw new IncusConfigurationException(
                $"client certificate file '{certificateFile}' unreadable: {exception.Message}");
        }
        var (certificatePem, keyPem) = SplitPemBundle(bundle, certificateFile);
        var certificate = X509Certificate2.CreateFromPem(certificatePem, keyPem);
        if (!certificate.HasPrivateKey)
            throw new IncusConfigurationException(
                $"client certificate file '{certificateFile}' carries no private key (a PEM bundle needs CERTIFICATE + PRIVATE KEY blocks)");
        return certificate;
    }

    /// <summary>Splits the bundle into its CERTIFICATE and PRIVATE KEY sections — the
    /// loader needs them as separate PEM spans, and the bundle is exactly the shape the
    /// certificate generator concatenates.</summary>
    private static (string CertificatePem, string KeyPem) SplitPemBundle(string bundle, string certificateFile)
    {
        string? certificatePem = null, keyPem = null;
        var rest = bundle.AsSpan();
        while (true)
        {
            if (!PemEncoding.TryFind(rest, out var fields))
                break;
            var block = rest[fields.Location.Start..fields.Location.End].ToString();
            var label = rest[fields.Label];
            if (label.SequenceEqual("CERTIFICATE"))
                certificatePem = certificatePem ?? block;
            else if (label.EndsWith("PRIVATE KEY"))
                keyPem = keyPem ?? block;
            rest = rest[fields.Location.End..];
        }
        if (certificatePem is null || keyPem is null)
            throw new IncusConfigurationException(
                $"client certificate file '{certificateFile}' is not a PEM bundle (needs CERTIFICATE + PRIVATE KEY blocks)");
        return (certificatePem, keyPem);
    }

    /// <summary>The server-certificate pin decision: a configured fingerprint must match
    /// the presented certificate's SHA-256 (hex, either case — the same digest the setup
    /// script prints); an unset fingerprint accepts the daemon's self-signed certificate —
    /// the endpoint is host-loopback and the trust anchor is the client certificate
    /// itself.</summary>
    public static bool ServerCertAccepted(X509Certificate2? serverCertificate, string serverFingerprint)
    {
        if (string.IsNullOrWhiteSpace(serverFingerprint))
            return true;
        if (serverCertificate is null)
            return false;
        var presented = Convert.ToHexString(serverCertificate.GetCertHash(HashAlgorithmName.SHA256));
        return string.Equals(presented, serverFingerprint.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Scopes every request to the transport's project (the `?project=` query param —
/// observed against Incus 6.0.7: the `X-Incus-project` header is not honored on instance
/// create). The daemon-returned operation URLs already carry `?project=`; those pass
/// through unmodified — a second occurrence must never stack.</summary>
public sealed class IncusProjectQueryHandler(HttpMessageHandler inner, string project) : DelegatingHandler(inner)
{
    private static readonly Regex ProjectParam = new(
        "(^|[?&])project=[^&]*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (!ProjectParam.IsMatch(uri.Query))
        {
            var scope = $"project={Uri.EscapeDataString(project)}";
            request.RequestUri = new UriBuilder(uri)
            {
                Query = uri.Query.Length > 1 ? uri.Query[1..] + "&" + scope : scope,
            }.Uri;
        }
        return base.SendAsync(request, cancellationToken);
    }
}
