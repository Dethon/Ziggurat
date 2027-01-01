using Domain.Contracts;
using Domain.Prompts;
using Domain.Tools.Files;
using Domain.Tools.Mail.Reading;
using Domain.Tools.Mail.Rules;
using Domain.Tools.Mail.Vfs;
using Infrastructure.Clients.Accounts;
using Infrastructure.HtmlProcessing;
using Infrastructure.Utils;
using Mcp.Hosting;
using Mcp.Tables;
using McpServerMail.Settings;
using McpServerMail.Store;
using McpServerMail.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace McpServerMail.Modules;

public static class ConfigModule
{
    public static IServiceCollection ConfigureMail(this IServiceCollection services, MailSettings settings)
    {
        services
            .AddSingleton(TimeProvider.System)
            .AddMailStore(settings)
            .AddSingleton<IMailIndex, SqliteMailIndex>()
            .AddSingleton<MailIndexWriter>()
            .AddLinkedMailboxes(settings.Accounts, settings.Mcp.SharedSecret)
            .AddSingleton(settings.Outlook)
            .AddSingleton<IMailProviders, OpenMailboxes>()
            .AddSingleton(settings.Upkeep)
            .AddSingleton<MailOperations>()
            .AddSingleton<MailUpkeep>()
            .AddSingleton<IMailUpkeep>(sp => sp.GetRequiredService<MailUpkeep>())
            .AddSingleton<MailContactStore>()
            .AddSingleton<MailContactBook>()
            .AddSingleton<IMailContactBook>(sp => sp.GetRequiredService<MailContactBook>())
            .AddSingleton(settings.Filing)
            .AddSingleton<MailFiling>()
            .AddSingleton<IMailFiling>(sp => sp.GetRequiredService<MailFiling>())
            // Before the loop: what an ended server left going on is ended first.
            .AddHostedService(sp => sp.GetRequiredService<MailFiling>())
            .AddHostedService<MailUpkeepLoop>()
            .AddSingleton<MailDraftStore>()
            .AddSingleton<IDraftHtml, DraftHtml>()
            .AddSingleton<IMailDrafts, MailDrafting>()
            .AddSingleton<ITableEngine, DuckDbTableEngine>()
            .AddSingleton<IReadSnapshots>(sp => new ReadSnapshots(sp.GetRequiredService<TimeProvider>()))
            .AddSingleton<IMailHtml, MailHtml>()
            .AddSingleton<MailReader>()
            .AddSingleton<MailRuleBook>()
            .AddSingleton(sp => new MailFileSystem(
                sp.GetRequiredService<IMailIndex>(), sp.GetRequiredService<IMailUpkeep>(), sp.GetRequiredService<MailReader>(),
                sp.GetRequiredService<IMailFiling>(), sp.GetRequiredService<IMailDrafts>(), sp.GetRequiredService<MailRuleBook>(),
                sp.GetRequiredService<IMailContactBook>(),
                // In memory, as the compose file mounts it: what goes with a message is on no disk of this server's.
                new ArrivingFiles(beside: null, sp.GetRequiredService<TimeProvider>()), TimeZoneInfo.Local,
                sp.GetRequiredService<ITableEngine>(), sp.GetRequiredService<IReadSnapshots>()))
            // The calling household's zone, which its people's dates are read in.
            .AddHouseholdConfiguration(settings.Accounts, settings.Mcp.SharedSecret);

        // An address asked of Outlook holds what a person searches for: no request is logged, whatever the level.
        services
            .AddHttpClient(OpenMailboxes.OutlookClient, http => http.Timeout = settings.Outlook.RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15), AllowAutoRedirect = false
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();

        services
            .AddToolServer(settings, ToolResponse.Create)
            .AddFileSystemTools<MailFileSystem>()
            .AddFileSystemResource<MailFileSystem>()
            .AddSkills(MailSkill.Text);

        return services;
    }
}