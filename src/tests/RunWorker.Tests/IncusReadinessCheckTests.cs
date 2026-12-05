using System.Net;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;
using PiAgent.RunWorker.Incus;
using static PiAgent.RunWorker.Tests.IncusResponses;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The Incus readiness gate (ADR-0010) against a fake Incus endpoint — ready only when the
/// daemon answers over its unix socket AND the version-pinned base VM image (Ubuntu with
/// Docker preinstalled, built manually for now) is present in the image store; every
/// not-ready path names the dependency that failed. Prior art: the existing readiness
/// checks in Platform tests.
/// </summary>
public sealed class IncusReadinessCheckTests
{
    private const string BaseImage = "sha256:base-image-fingerprint";

    private static IncusReadinessCheck Check(FakeIncusHandler handler, string? fingerprint = BaseImage) =>
        new(new HttpClient(handler), Options.Create(new IncusOptions
        {
            SocketPath = "/var/lib/incus/unix.socket",
            BaseImageFingerprint = fingerprint ?? "",
        }));

    [Fact]
    public async Task CheckAsync_is_ready_when_the_daemon_answers_and_the_base_image_is_present()
    {
        var handler = new FakeIncusHandler()
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0"
                ? SyncEnvelope("""{"environment":{"server_version":"6.0.0"}}""")
                : null)
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0/images/base-image-fingerprint"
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
            .Route(r => r.Method == HttpMethod.Get && r.RequestUri!.PathAndQuery == "/1.0"
                ? SyncEnvelope("{}")
                : null)
            .Route(r => r.Method == HttpMethod.Get
                ? Json(HttpStatusCode.NotFound, """{"type":"error","error":"image not found","error_code":404}""")
                : null);
        var check = Check(handler);

        var result = await check.CheckAsync();

        Assert.False(result.Ok);
        Assert.Contains("base VM image", result.Error);
        Assert.Contains(BaseImage, result.Error); // the not-ready reason names the image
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
}
