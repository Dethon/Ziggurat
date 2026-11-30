using Domain.Contracts;
using Domain.Monitor;
using Domain.Security;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Extensions;

public static class AppCallsExtensions
{
    // A built app's reads and writes over the household agents' viewer registries (ViewerRegistries, registered
    // beside the agent factory), cached per reader and disposed with the host. A check's reads are
    // believed by the CheckCallVerifier the host registers over its own signing keys.
    public static IServiceCollection AddAppCalls(
        this IServiceCollection services, VfsBridgeSettings bridge, AppCallSettings settings)
    {
        services.TryAddSingleton(TimeProvider.System);
        return services
            .AddSingleton(settings)
            .AddSingleton(sp => new ViewerRegistryCache(
                sp.GetRequiredService<ViewerRegistries>(), sp.GetRequiredService<TimeProvider>(), settings))
            .AddSingleton(sp => new AppCallRunner(
                sp.GetRequiredService<AssertionVerifier>(),
                sp.GetRequiredService<CheckCallVerifier>(),
                new HouseholdStanding(
                    sp.GetService<IAgentDefinitionProvider>(), sp.GetService<IAccountStanding>(),
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger<AppCallRunner>()),
                sp.GetRequiredService<ViewerRegistryCache>(),
                bridge,
                sp.GetRequiredService<ILogger<AppCallRunner>>()));
    }
}