using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;

namespace PiAgent.RunWorker.Incus;

/// <summary>
/// Incus mode's readiness gate (ADR-0010; ticket #92: the gate answers over the hardened
/// TLS transport): the restricted client can speak to the Incus daemon (its HTTPS endpoint,
/// with the certificate from the host-managed secrets mount) and the version-pinned base
/// VM image (Ubuntu with Docker preinstalled, built manually for now) is present in the
/// image store — read through the project-scoped transport (the project shares the base
/// image from the default project). Each not-ready path names the dependency that failed —
/// without them the app host never becomes ready, so misconfiguration fails fast instead
/// of mid-Run.
/// </summary>
public sealed class IncusReadinessCheck : IReadinessCheck
{
    /// <summary>One check's ceiling (connect is bounded separately by the TLS transport).</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<HttpClient> _clientFactory;
    private readonly IOptions<IncusOptions> _options;

    public IncusReadinessCheck(IOptions<IncusOptions> options)
        : this(options, () => IncusTlsClient.Create(options.Value)) { }

    internal IncusReadinessCheck(IOptions<IncusOptions> options, Func<HttpClient> clientFactory)
    {
        _options = options;
        _clientFactory = clientFactory;
    }

    public string Name => "incus";

    public async Task<ReadinessResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var settings = _options.Value;
        if (string.IsNullOrWhiteSpace(settings.CertificateFile))
            return ReadinessResult.NotReady(
                $"client certificate not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.CertificateFile)})");
        if (string.IsNullOrWhiteSpace(settings.BridgeIp))
            return ReadinessResult.NotReady(
                $"bridge IP not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.BridgeIp)} — compose wires INCUS_BRIDGE_IP; a restricted certificate sees a redacted network config, so it cannot be read from the daemon)");
        if (string.IsNullOrWhiteSpace(settings.BaseImageFingerprint))
            return ReadinessResult.NotReady(
                $"base VM image not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.BaseImageFingerprint)})");
        try
        {
            using var http = _clientFactory(); // built per check: an unreadable certificate file is reported, not thrown
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CheckTimeout);
            using var daemon = await http.GetAsync("/1.0", timeout.Token);
            if (!daemon.IsSuccessStatusCode)
                return ReadinessResult.NotReady($"incus daemon /1.0 responded {(int)daemon.StatusCode}");
            var fingerprint = ImageFingerprintHex(settings.BaseImageFingerprint);
            using var image = await http.GetAsync($"/1.0/images/{Uri.EscapeDataString(fingerprint)}", timeout.Token);
            return image.IsSuccessStatusCode
                ? ReadinessResult.Ready()
                : ReadinessResult.NotReady(
                    $"base VM image '{settings.BaseImageFingerprint}' is missing from the Incus image store (image responded {(int)image.StatusCode})");
        }
        catch (IncusConfigurationException exception)
        {
            return ReadinessResult.NotReady($"incus client certificate unusable: {exception.Message}");
        }
        catch (OperationCanceledException)
        {
            return ReadinessResult.NotReady("check cancelled or timed out");
        }
        catch (Exception exception)
        {
            return ReadinessResult.NotReady($"incus daemon unreachable: {exception.Message}");
        }
    }

    /// <summary>Incus keys images by the fingerprint's hex digest; an optional `sha256:` prefix
    /// is configuration spelling, not part of the key.</summary>
    private static string ImageFingerprintHex(string fingerprint) =>
        fingerprint.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? fingerprint["sha256:".Length..] : fingerprint;
}
