using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MutualFundNav.API.Services;
using MutualFundNav.Application.UseCases.Commands;

namespace MutualFundNav.API.Workers
{
    /// <summary>
    /// Runs idempotent historical NAV backfill in the background after startup sync completes
    /// so historical 1Y / All portfolio analysis charts have full daily NAV coverage
    /// without blocking /health or startup daily NAV sync.
    /// </summary>
    public class HistoricalNavBackfillWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<HistoricalNavBackfillWorker> _logger;
        private readonly NavSyncCoordinator? _navSyncCoordinator;

        public HistoricalNavBackfillWorker(
            IServiceScopeFactory scopeFactory,
            ILogger<HistoricalNavBackfillWorker> logger,
            NavSyncCoordinator? navSyncCoordinator = null)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _navSyncCoordinator = navSyncCoordinator;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                if (_navSyncCoordinator != null)
                {
                    await _navSyncCoordinator.WaitForSyncAsync(TimeSpan.FromSeconds(45), stoppingToken);
                }

                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

                using var scope = _scopeFactory.CreateScope();
                var command = scope.ServiceProvider.GetRequiredService<BackfillHistoricalNavCommand>();
                var result = await command.ExecuteAsync(stoppingToken);

                if (result.IsSuccess && result.Data != null)
                {
                    _logger.LogInformation(
                        "Historical NAV backfill startup pass finished: {Message}",
                        result.Data.Message);
                }
                else
                {
                    _logger.LogWarning(
                        "Historical NAV backfill startup pass returned failure: {Error}",
                        result.ErrorMessage);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutting down cleanly.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled exception during startup historical NAV backfill.");
            }
        }
    }
}
