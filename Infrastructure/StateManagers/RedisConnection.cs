using StackExchange.Redis;

namespace Infrastructure.StateManagers;

public static class RedisConnection
{
    // A filesystem server resolves its backend when the tool list is built, and for the two
    // Redis-backed servers that reaches the store. Retry in the background rather than failing
    // server construction outright when Redis happens to be slow to come up — but a refused
    // password is not slowness, and retrying it forever would leave the server up with no store,
    // so that one ends startup.
    public static IConnectionMultiplexer ConnectResiliently(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        var retries = options.ConnectRetry;
        try
        {
            // Tried once: anything but a refused password is retried below anyway, and the client's own retries of
            // a refused one each waited out its connect timeout, so a wrong password took up to fifteen seconds to end
            // startup.
            options.AbortOnConnectFail = true;
            options.ConnectRetry = 1;
            return ConnectionMultiplexer.Connect(options);
        }
        catch (RedisConnectionException ex) when (ex.FailureType != ConnectionFailureType.AuthenticationFailure)
        {
            options.AbortOnConnectFail = false;
            options.ConnectRetry = retries;
            return ConnectionMultiplexer.Connect(options);
        }
    }
}