using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Infrastructure.StateManagers;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.StateManagers;

// The resilient connect tolerates a Redis that is slow to come up, which once meant a wrong
// password retried in the background forever and the server came up looking healthy with no
// store. A refusal of the password is not slowness, so it ends startup and says why.
public class RedisConnectionTests : IAsyncLifetime
{
    private const string Password = "the-deployment-password";
    private IContainer _redis = null!;

    public async Task InitializeAsync()
    {
        _redis = TestContainers.Container("redis/redis-stack-server:latest")
            .WithEnvironment("REDIS_ARGS", $"--requirepass {Password}")
            .WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6379))
            .Build();
        await _redis.StartPatientlyAsync();
    }

    public async Task DisposeAsync() => await _redis.DisposeAsync();

    private string Endpoint => $"{_redis.Hostname}:{_redis.GetMappedPublicPort(6379)}";

    // One container for both halves: a Redis that asks for a password, answered right and then wrong.
    [Fact]
    public async Task ConnectResiliently_ConnectsWithThePassword_AndAWrongOneFailsNamingRedisAuthentication()
    {
        using (var connection = RedisConnection.ConnectResiliently($"{Endpoint},password={Password}"))
        {
            (await connection.GetDatabase().PingAsync()).ShouldBeGreaterThan(TimeSpan.Zero);
        }

        // The client's own retries of a refused password each waited out its connect timeout, so a deployment
        // with the wrong one took up to fifteen seconds to say so. The one try that is left can itself wait
        // that timeout out (5.5 s once, beside a second suite, where a bound of three took it for the
        // retries come back), so the bound is the second timeout a retry would add, not the first.
        var once = TimeSpan.FromMilliseconds(ConfigurationOptions.Parse(Endpoint).ConnectTimeout);
        var refusing = System.Diagnostics.Stopwatch.StartNew();
        var thrown = Should.Throw<RedisConnectionException>(() =>
            RedisConnection.ConnectResiliently($"{Endpoint},password=not-it"));

        thrown.Message.ShouldContain("authentication", Case.Insensitive);
        refusing.Elapsed.ShouldBeLessThan(once * 1.6);
    }
}