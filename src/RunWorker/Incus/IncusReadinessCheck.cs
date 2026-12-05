using System.Net.Http;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;

namespace PiAgent.RunWorker.Incus;

/// <summary>
/// Incus mode's readiness gate (ADR-0010): the Incus daemon is reachable over its unix
/// socket and the version-pinned base VM image (Ubuntu with Docker preinstalled, built
/// manually for now) is present in the image store. Each not-ready path names the
/// dependency that failed — without them the app host never becomes ready, so
/// misconfiguration fails fast instead of mid-Run.
/// </summary>
public sealed class IncusReadinessCheck : IReadinessCheck
{
    /// <summary>One check's ceiling (connect is bounded separately by the socket client).</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _http;
    private readonly IOptions<IncusOptions> _options;

    public IncusReadinessCheck(IOptions<IncusOptions> options)
        : this(SocketHttpClient.Create(options.Value.SocketPath, connectTimeoutSeconds: 2), options) { }

    internal IncusReadinessCheck(HttpClient http, IOptions<IncusOptions> options)
    {
        _http = http;
        _options = options;
    }

    public string Name => "incus";

    public async Task<ReadinessResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var settings = _options.Value;
        if (string.IsNullOrWhiteSpace(settings.BaseImageFingerprint))
            return ReadinessResult.NotReady(
                $"base VM image not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.BaseImageFingerprint)})");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CheckTimeout);
            using var daemon = await _http.GetAsync("http://localhost/1.0", timeout.Token);
            if (!daemon.IsSuccessStatusCode)
                return ReadinessResult.NotReady($"incus daemon /1.0 responded {(int)daemon.StatusCode}");
            var fingerprint = ImageFingerprintHex(settings.BaseImageFingerprint);
            using var image = await _http.GetAsync($"http://localhost/1.0/images/{Uri.EscapeDataString(fingerprint)}", timeout.Token);
            return image.IsSuccessStatusCode
                ? ReadinessResult.Ready()
                : ReadinessResult.NotReady(
                    $"base VM image '{settings.BaseImageFingerprint}' is missing from the Incus image store (image responded {(int)image.StatusCode})");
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
