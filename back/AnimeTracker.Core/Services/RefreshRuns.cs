using AnimeTracker.Abstractions.Interfaces.Adapters;
using AnimeTracker.Abstractions.Interfaces.Repositories;
using AnimeTracker.Abstractions.Models.Base.Anime;
using AnimeTracker.Abstractions.Models.Base.Refresh;
using AnimeTracker.Abstractions.Models.Entities;

namespace AnimeTracker.Core.Services;

internal static class RefreshRuns
{
	/// <summary>
	///     The season's run that is still to be finished, for whoever holds the lock that queues them. One
	///     whose job is gone is closed on the way. One <b>without a job id</b> was left by an instance that
	///     died while queuing it: the caller queues it again under the same id, and if its first job did
	///     reach the scheduler, only one of the two gets to begin the run.
	/// </summary>
	public static async Task<RefreshRunEntity?> GetLive(this IRefreshRunRepository runs, IHangfireJobAdapter jobs, AnimeDate date, RefreshKind kind,
		DateTimeOffset now, CancellationToken cancellationToken)
	{
		var active = await runs.GetActive(date, kind, cancellationToken);

		if (active?.JobId is not { } jobId || jobs.IsPending(jobId)) return active;

		// Not closed means it moved since it was read: its job had just finished it.
		return await runs.Interrupt(active, now, cancellationToken) ? null : await runs.GetActive(date, kind, cancellationToken);
	}
}
