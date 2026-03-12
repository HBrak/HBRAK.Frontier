using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HBRAK.Frontier.Database.Indexer.Raw;

public sealed class RawIngestHostedService(IRawIndexer indexer, ILogger<RawIngestHostedService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var didWork = await indexer.RunOnceAsync(stoppingToken);
                if (!didWork)
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Error during raw ingest cycle");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
