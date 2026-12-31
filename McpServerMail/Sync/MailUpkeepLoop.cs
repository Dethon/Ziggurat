using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpServerMail.Sync;

public sealed class MailUpkeepLoop(MailUpkeep upkeep, ILogger<MailUpkeepLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Not waited for: a mailbox of a hundred thousand messages would hold up one linked meanwhile.
            _ = PassAsync(stoppingToken);
            await upkeep.WantedAsync(stoppingToken);
        }
    }

    private async Task PassAsync(CancellationToken ct)
    {
        try
        {
            await upkeep.PassAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "A pass over the linked mailboxes failed");
        }
        catch (OperationCanceledException)
        {
        }
    }
}