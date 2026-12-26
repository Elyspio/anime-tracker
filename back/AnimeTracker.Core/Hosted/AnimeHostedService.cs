using AnimeTracker.Abstractions.Interfaces.Adapters;
using AnimeTracker.Abstractions.Interfaces.Services;
using AnimeTracker.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AnimeTracker.Core.Hosted;

/// <summary>
///     Registers the daily season refresh with the scheduler, then watches for abandoned runs. Exempt
///     from tracing: no behaviour of its own.
///     <para>
///         Every instance does both. Registering a job already registered changes nothing, and stopping
///         never removes it: the other instances still need it, and so does the next start.
///     </para>
/// </summary>
public class AnimeHostedService(
	IHangfireJobAdapter hangfireJobAdapter,
	IAnimeService animeService,
	AnimeRefreshJob refreshJob,
	ILogger<AnimeHostedService> logger
) : BackgroundService
{
	private const string DailyAtNoon = "0 12 * * *";

	private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(30);

	public override async Task StartAsync(CancellationToken cancellationToken)
	{
		await hangfireJobAdapter.Schedule(AnimeRefreshJob.RecurringJobId, () => refreshJob.RefreshCurrentSeason(), DailyAtNoon);

		await base.StartAsync(cancellationToken);
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		using var timer = new PeriodicTimer(WatchInterval);

		do
		{
			try
			{
				await animeService.CloseAbandonedRuns(stoppingToken);
			}
			catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
			{
				// An exception leaving this method stops the whole application; the next pass will do.
				logger.LogWarning(exception, "Could not look for abandoned runs");
			}
		} while (await timer.WaitForNextTickAsync(stoppingToken));
	}
}
