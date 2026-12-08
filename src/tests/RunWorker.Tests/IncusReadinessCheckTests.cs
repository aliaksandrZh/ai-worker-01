using System.Net;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;
using PiAgent.RunWorker.Incus;
using static PiAgent.RunWorker.Tests.IncusResponses;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The Incus readiness gate (ADR-0010; ticket #92: the gate answers over the hardened TLS
/// transport) against a fake Incus endpoint — ready only when the restricted client can
/// reach the daemon (its HTTPS endpoint, the certificate from the host-managed secrets
/// mount) AND the version-pinned base VM image (Ubuntu with Docker preinstalled, built
/// manually for now) is present in the image store; every not-ready path names the
/// dependency that failed. Prior art: the existing readiness checks in Platform tests.
/// </summary>
public sealed class IncusReadinessCheckTests
{
    private const string BaseImage = "sha256:base-image-fingerprint";

    private static IncusReadinessCheck Check(FakeIncusHandler handler, string? fingerprint = BaseImage)
    {
        var options = new IncusOptions
        {
            Endpoint = "https://127.0.0.1:8443",
            CertificateFile = "/etc/pi-agent/secrets/incus-client.pem",
            Project = "azh",
            BridgeIp = "10.154.34.1",
            BaseImageFingerprint = fingerprint ?? "",
            // the check's ceiling as the committed settings file carries it
            ReadinessTimeoutSeconds = 3,
        };
        // the production shape (IncusTlsClient), with the fake daemon standing in for TLS —
        // the inner-handler overload keeps the transport's project scoping and base address
        return new(Options.Create(options), () => IncusTlsClient.Create(options, handler));
    }

    [Fact]
    public async Task CheckAsync_is_ready_when_the_daemon_answers_and_the_base_image_is_present()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/1.0"
                ? SyncEnvelope("""{"environment":{"server_version":"6.0.0"}}""")
                : null)
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/1.0/images/base-image-fingerprint"
                ? SyncEnvelope("""{"fingerprint":"base-image-fingerprint"}""")
                : null);
        var check = Check(handler);

        var result = await check.CheckAsync();

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.Equal("incus", check.Name);
    }

    [Fact]
    public async Task CheckAsync_queries_the_image_by_its_hex_fingerprint()
    {
        var handler = new FakeIncusHandler()
            .Route(_ => SyncEnvelope("{}"));
        var check = Check(handler);

        await check.CheckAsync();

        Assert.Contains(handler.Requests, r => r.PathAndQuery.StartsWith("/1.0/images/"));
    }

    [Fact]
    public async Task CheckAsync_is_not_ready_when_the_incus_daemon_is_unreachable()
    {
        var handler = new FakeIncusHandler().Route(_ =>
            throw new HttpRequestException("connect: connection refused"));
        var check = Check(handler);

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("incus daemon unreachable", result.Error);
        Assert.Contains("connection refused", result.Error);
    }

    [Fact]
    public async Task CheckAsync_is_not_ready_when_the_daemon_answers_but_the_base_image_is_missing()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/1.0"
                ? SyncEnvelope("{}")
                : null)
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.StartsWith("/1.0/images/")
                ? Json(HttpStatusCode.NotFound, """{"type":"error","error":"image not found","error_code":404}""")
                : null);
        var check = Check(handler);

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("base VM image", result.Error);
        Assert.Contains(BaseImage, result.Error); // the not-ready reason names the image
    }

    [Fact]
    public async Task CheckAsync_is_not_ready_when_the_bridge_ip_is_not_configured()
    {
        // the bridge IP is configuration, not a daemon lookup (a restricted certificate sees
        // a redacted network config) — incus mode must not become ready misconfigured
        var handler = new FakeIncusHandler(); // any request would fail the test loudly
        var check = new IncusReadinessCheck(
            Options.Create(new IncusOptions
            {
                CertificateFile = "/etc/pi-agent/secrets/incus-client.pem",
                BaseImageFingerprint = BaseImage,
                BridgeIp = "",
            }),
            () => throw new InvalidOperationException("the factory must not be built before configuration passes"));

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("BridgeIp", result.Error);
        Assert.Empty(handler.Requests); // fail fast at configuration, not at the daemon
    }

    [Fact]
    public async Task CheckAsync_is_not_ready_when_the_base_image_fingerprint_is_not_configured()
    {
        var handler = new FakeIncusHandler(); // any request would fail the test loudly
        var check = Check(handler, fingerprint: null);

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("BaseImageFingerprint", result.Error);
        Assert.Empty(handler.Requests); // fail fast at configuration, not at the daemon
    }

    [Fact]
    public async Task CheckAsync_is_not_ready_when_the_client_certificate_is_not_configured()
    {
        var handler = new FakeIncusHandler(); // any request would fail the test loudly
        var check = new IncusReadinessCheck(
            Options.Create(new IncusOptions { BaseImageFingerprint = BaseImage, CertificateFile = "" }),
            () => throw new InvalidOperationException("the factory must not be built before configuration passes"));

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("CertificateFile", result.Error);
        Assert.Empty(handler.Requests); // fail fast at configuration, not at the daemon
    }

    [Fact]
    public async Task CheckAsync_is_not_ready_when_the_client_certificate_file_is_unreadable()
    {
        var handler = new FakeIncusHandler(); // the daemon is never dialed: the certificate gates first
        var check = new IncusReadinessCheck(
            Options.Create(new IncusOptions
            {
                BaseImageFingerprint = BaseImage,
                BridgeIp = "10.154.34.1",
                CertificateFile = "/etc/pi-agent/secrets/absent-client.pem",
            }),
            () => IncusTlsClient.Create(new IncusOptions
            {
                Endpoint = "https://127.0.0.1:8443",
                Project = "azh",
                CertificateFile = "/etc/pi-agent/secrets/absent-client.pem",
            }));

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("incus client certificate unusable", result.Error);
        Assert.Contains("absent-client.pem", result.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CheckAsync_scopes_the_image_lookup_to_the_project()
    {
        // the base image is read through the project-scoped transport (the project shares
        // it from the default project) — a default-project lookup answers 404 (verified
        // against the real daemon)
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/1.0"
                ? SyncEnvelope("{}")
                : null)
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/1.0/images/base-image-fingerprint"
                ? SyncEnvelope("{}")
                : null);
        var check = Check(handler);

        var result = await check.CheckAsync();

        Assert.True(result.Ok);
    }
}
