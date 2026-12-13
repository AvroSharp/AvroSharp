using System;
using System.Net.Http;
using System.Threading.Tasks;
using Confluent.SchemaRegistry;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using TUnit.Core.Interfaces;

namespace AvroSharp.Confluent.Tests;

/// <summary>Apicurio Registry's Confluent-compatible API (ccompat), in memory, in Docker (#199).</summary>
public sealed class ApicurioFixture : IAsyncInitializer, IAsyncDisposable
{
    private IContainer? _container;

    public CachedSchemaRegistryClient Registry() =>
        new(new SchemaRegistryConfig { Url = $"http://{_container!.Hostname}:{_container.GetMappedPublicPort(8080)}/apis/ccompat/v7" });

    public Task InitializeAsync()
    {
        _container = new ContainerBuilder("apicurio/apicurio-registry:3.3.4")
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(8080).ForPath("/apis/ccompat/v7/subjects")))
            .Build();
        return _container.StartAsync();
    }

    public ValueTask DisposeAsync() => _container?.DisposeAsync() ?? default;
}

/// <summary>Karapace, Aiven's schema registry, in Docker, with the single-node Kafka it keeps its schemas in (#199).</summary>
public sealed class KarapaceFixture : IAsyncInitializer, IAsyncDisposable
{
    private INetwork? _network;
    private IContainer? _kafka;
    private IContainer? _karapace;

    public CachedSchemaRegistryClient Registry() => new(Config());

    private SchemaRegistryConfig Config() => new() { Url = $"http://{_karapace!.Hostname}:{_karapace.GetMappedPublicPort(8081)}" };

    public async Task InitializeAsync()
    {
        _network = new NetworkBuilder().Build();

        // Only Karapace connects to Kafka, over the network, so Kafka has no listener on the host.
        _kafka = new ContainerBuilder("apache/kafka-native:4.2.2")
            .WithNetwork(_network)
            .WithNetworkAliases("kafka")
            .WithEnvironment("KAFKA_NODE_ID", "1")
            .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
            .WithEnvironment("KAFKA_LISTENERS", "INTERNAL://:29092,CONTROLLER://:29093")
            .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", "INTERNAL://kafka:29092")
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "INTERNAL:PLAINTEXT,CONTROLLER:PLAINTEXT")
            .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "INTERNAL")
            .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
            .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", "1@kafka:29093")
            .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Kafka Server started"))
            .Build();

        await _network.CreateAsync().ConfigureAwait(false);
        await _kafka.StartAsync().ConfigureAwait(false);
        await StartKarapaceAsync().ConfigureAwait(false);
        await UntilPrimaryAsync().ConfigureAwait(false);
    }

    // Now and then on CI, Karapace exits with code 1 while it starts, before any test runs: one target framework's
    // fixture of three, which start at once (#297). Its log says why, and a new container is started, up to three.
    private async Task StartKarapaceAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            _karapace = BuildKarapace();
            try
            {
                await _karapace.StartAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception e)
            {
                await Console.Error.WriteLineAsync($"Karapace didn't start (attempt {attempt} of 3): {e.Message}{Environment.NewLine}{await LogsAsync(_karapace).ConfigureAwait(false)}").ConfigureAwait(false);
                if (attempt == 3)
                {
                    throw;
                }

                await _karapace.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt)).ConfigureAwait(false);
            }
        }
    }

    // The container's output, or why there is none: it may not have been created (an image that didn't pull).
    private static async Task<string> LogsAsync(IContainer container)
    {
        try
        {
            var (stdout, stderr) = await container.GetLogsAsync().ConfigureAwait(false);
            return stdout + stderr;
        }
        catch (InvalidOperationException e)
        {
            return $"(no log: {e.Message})";
        }
    }

    // As Karapace's own compose file (container/compose.yml) starts the registry, without TLS and telemetry.
    private IContainer BuildKarapace() =>
        new ContainerBuilder("ghcr.io/aiven-open/karapace:6.2.4")
            .WithNetwork(_network)
            .WithNetworkAliases("karapace")
            .WithEntrypoint("python3", "-m", "karapace")
            .WithEnvironment("KARAPACE_KARAPACE_REGISTRY", "true")
            .WithEnvironment("KARAPACE_ADVERTISED_HOSTNAME", "karapace")
            .WithEnvironment("KARAPACE_ADVERTISED_PROTOCOL", "http")
            .WithEnvironment("KARAPACE_BOOTSTRAP_URI", "kafka:29092")
            .WithEnvironment("KARAPACE_HOST", "0.0.0.0")
            .WithEnvironment("KARAPACE_PORT", "8081")
            .WithEnvironment("KARAPACE_CLIENT_ID", "karapace-0")
            .WithEnvironment("KARAPACE_GROUP_ID", "karapace")
            .WithEnvironment("KARAPACE_MASTER_ELECTION_STRATEGY", "highest")
            .WithEnvironment("KARAPACE_MASTER_ELIGIBILITY", "true")
            .WithEnvironment("KARAPACE_TOPIC_NAME", "_schemas")
            .WithEnvironment("KARAPACE_COMPATIBILITY", "BACKWARD")
            .WithPortBinding(8081, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(8081).ForPath("/subjects")))
            .Build();

    // Karapace answers reads before it has elected itself primary, and until then a registration fails with 50003
    // ("Error while forwarding the request to the master") or doesn't answer, so the tests start once one succeeds.
    private async Task UntilPrimaryAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            try
            {
                // A new client each time, so no failed result is cached.
                var config = Config();
                config.RequestTimeoutMs = 5000;
                using var registry = new CachedSchemaRegistryClient(config);
                await registry.RegisterSchemaAsync("ready-value", new Schema("\"string\"", SchemaType.Avro)).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is SchemaRegistryException or HttpRequestException && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_karapace is not null)
        {
            await _karapace.DisposeAsync().ConfigureAwait(false);
        }

        if (_kafka is not null)
        {
            await _kafka.DisposeAsync().ConfigureAwait(false);
        }

        if (_network is not null)
        {
            await _network.DisposeAsync().ConfigureAwait(false);
        }
    }
}
