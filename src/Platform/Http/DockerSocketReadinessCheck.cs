using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Config;

namespace PiAgent.Platform.Http;

/// <summary>
/// The Docker Settings group (ADR-0011, ticket #132): the Docker Engine surface the worker
/// and the readiness gate speak, read from the settings file — no defaults: a missing or
/// invalid key is an explicit error naming the key. The socket PATH is the same on every
/// machine compose targets (the compose bind is the contract); the connect ceiling bounds
/// every socket/TCP connect the shared HTTP-over-docker clients make.
/// </summary>
public sealed class DockerOptions
{
    public const string SectionName = "Docker";

    /// <summary>Host Docker Engine unix socket (the Run Worker's container-provisioning daemon).</summary>
    public string SocketPath { get; set; } = "";   // required key; the initializer only satisfies nullability

    /// <summary>The connect ceiling of the shared socket/TCP Docker HTTP clients (seconds).</summary>
    public int SocketConnectTimeoutSeconds { get; set; }

    /// <summary>The readiness check's connect budget (seconds).</summary>
    public int ReadinessConnectTimeoutSeconds { get; set; }

    /// <summary>The readiness check's request budget (seconds).</summary>
    public int ReadinessRequestTimeoutSeconds { get; set; }

    public static void Validate(DockerOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SocketPath))
            throw new ConfigException("configuration error: Docker:SocketPath must be a non-empty socket path");
        if (options.SocketConnectTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Docker:SocketConnectTimeoutSeconds must be a positive integer");
        if (options.ReadinessConnectTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Docker:ReadinessConnectTimeoutSeconds must be a positive integer");
        if (options.ReadinessRequestTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Docker:ReadinessRequestTimeoutSeconds must be a positive integer");
    }
}

/// <summary>Health check: Docker Engine reachable over its unix socket (GET /_ping).</summary>
public sealed class DockerSocketReadinessCheck(IOptions<DockerOptions> options) : IReadinessCheck
{
    public string Name => "docker";

    public async Task<ReadinessResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = options.Value;
            var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.IP);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(settings.SocketPath), token);
                    return new NetworkStream(socket, ownsSocket: true);
                },
                ConnectTimeout = TimeSpan.FromSeconds(settings.ReadinessConnectTimeoutSeconds),
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(settings.ReadinessRequestTimeoutSeconds) };
            using var response = await client.GetAsync("http://localhost/_ping", cancellationToken);
            return response.IsSuccessStatusCode
                ? ReadinessResult.Ready()
                : ReadinessResult.NotReady($"docker /_ping responded {(int)response.StatusCode}");
        }
        catch (OperationCanceledException)
        {
            return ReadinessResult.NotReady("check cancelled or timed out");
        }
        catch (Exception exception)
        {
            return ReadinessResult.NotReady(exception.Message);
        }
    }
}

public static class DockerRegistrationExtensions
{
    public static IServiceCollection AddDockerSocket(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        // the Docker Settings group (ADR-0011): reload-aware, a missing or invalid key
        // fails host startup naming Docker:<Key> (the readiness gate reads it at startup)
        services.AddSettingsGroup<DockerOptions>(configuration, DockerOptions.SectionName, DockerOptions.Validate);
        services.AddSingleton<IReadinessCheck, DockerSocketReadinessCheck>();
        return services;
    }
}

/// <summary>HTTP over the docker unix socket, shared by every socket-mounted component (readiness
/// check, provisioning clients) — one connect-callback shape, no duplication.</summary>
public static class SocketHttpClient
{
    public static HttpClient Create(IOptions<DockerOptions> options) =>
        Create(options.Value.SocketPath, options.Value.SocketConnectTimeoutSeconds);

    public static HttpClient Create(string socketPath, int connectTimeoutSeconds) =>
        FromHandler(new SocketsHttpHandler
        {
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.IP);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token);
                return new NetworkStream(socket, ownsSocket: true);
            },
            ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutSeconds),
        });

    /// <summary>HTTP over plain TCP to one IPv4 endpoint — the Incus-mode Docker provisioning
    /// clients (ADR-0010: the per-Workflow VM's daemon behind its NAT proxy device). The client
    /// still addresses `http://localhost/...` (the Docker client's URL shape); the connect
    /// callback reroutes every connection to the given endpoint, so one client class serves
    /// both postures.</summary>
    public static HttpClient CreateTcp(string host, int port, int connectTimeoutSeconds) =>
        FromHandler(new SocketsHttpHandler
        {
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.IP);
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(host), port), token);
                return new NetworkStream(socket, ownsSocket: true);
            },
            ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutSeconds),
        });

    private static HttpClient FromHandler(SocketsHttpHandler handler) =>
        new(handler) { Timeout = Timeout.InfiniteTimeSpan }; // callers bound via cancellation/timeout
}
