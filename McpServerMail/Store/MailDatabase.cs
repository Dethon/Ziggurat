using Domain.DTOs.Channel;
using McpServerMail.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace McpServerMail.Store;

// The index opened for one person: their own mailboxes and nothing of anybody else's.
public sealed class MailStore(DbContextOptions<MailDbContext> options)
{
    public MailDbContext For(Account owner) => new(options) { Owner = owner };
}

public static class MailDatabase
{
    public static IServiceCollection AddMailStore(this IServiceCollection services, MailSettings settings) =>
        services
            .AddDbContextFactory<MailDbContext>(options => options.UseSqlite($"Data Source={settings.DatabasePath}"))
            .AddSingleton<MailStore>()
            .AddHostedService<MailDatabaseMigrator>();

    public static async Task MigrateAsync(IDbContextFactory<MailDbContext> contexts, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (Path.GetDirectoryName(Path.GetFullPath(db.Database.GetDbConnection().DataSource)) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }

        // Only when one is pending: the migrator diffs the whole model on every call, and a store already current is every
        // start but the first. A model change no migration carries is MigrationsMatchTheModelTests' to catch.
        if ((await db.Database.GetPendingMigrationsAsync(ct)).Any())
        {
            await db.Database.MigrateAsync(ct);
        }
    }
}

// Before the server takes its first request, and before the upkeep that is registered after it.
public sealed class MailDatabaseMigrator(IDbContextFactory<MailDbContext> contexts) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => MailDatabase.MigrateAsync(contexts, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}