using Elyspio.Utils.Telemetry;
using AnimeTracker.Abstractions.Interfaces.Repositories;
using AnimeTracker.Abstractions.Models.Base.Anime;
using AnimeTracker.Abstractions.Models.Base.Refresh;
using AnimeTracker.Abstractions.Models.Entities;
using AnimeTracker.Adapters.MongoDB.Repositories.Base;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace AnimeTracker.Adapters.MongoDB.Repositories;

internal class RefreshRunRepository(IMongoDatabase database, ILogger<RefreshRunRepository> logger)
	: BaseRepository<RefreshRunEntity>(database), IRefreshRunRepository
{
	private static readonly FilterDefinitionBuilder<RefreshRunEntity> Filter = Builders<RefreshRunEntity>.Filter;

	private static readonly UpdateDefinitionBuilder<RefreshRunEntity> Update = Builders<RefreshRunEntity>.Update;

	private static readonly FilterDefinition<RefreshRunEntity> Active = Filter.In(run => run.Status, new[] { RefreshStatus.Queued, RefreshStatus.Running });

	public async Task<RefreshRunEntity> Queue(Guid runId, AnimeDate date, RefreshKind kind, DateTimeOffset now, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(runId)} {Log.F(date)} {Log.F(kind)}");

		var entity = new RefreshRunEntity
		{
			RunId = runId,
			Date = date,
			Kind = kind,
			Status = RefreshStatus.Queued,
			Total = 0,
			StartedAt = now,
			UpdatedAt = now,
			FinishedAt = null,
			Error = null
		};

		await EntityCollection.InsertOneAsync(entity, cancellationToken: cancellationToken);

		return entity;
	}

	public async Task SetJob(Guid runId, string jobId, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(runId)} {Log.F(jobId)}");

		await EntityCollection.UpdateOneAsync(
			Filter.And(Filter.Eq(run => run.RunId, runId), Filter.Eq(run => run.JobId, null)),
			Update.Set(run => run.JobId, jobId),
			cancellationToken: cancellationToken);
	}

	public async Task<bool> Begin(Guid runId, string jobId, DateTimeOffset now, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(runId)} {Log.F(jobId)}");

		var result = await EntityCollection.UpdateOneAsync(
			Filter.And(
				Filter.Eq(run => run.RunId, runId),
				Filter.Or(
					Filter.Eq(run => run.JobId, jobId),
					Filter.And(Filter.Eq(run => run.JobId, null), Active))),
			Update
				.Set(run => run.JobId, jobId)
				.Set(run => run.Status, RefreshStatus.Running)
				.Set(run => run.UpdatedAt, now)
				.Set(run => run.FinishedAt, (DateTimeOffset?)null)
				.Set(run => run.Error, (string?)null),
			cancellationToken: cancellationToken);

		return result.MatchedCount == 1;
	}

	public async Task Progress(Guid runId, int total, DateTimeOffset now, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(runId)} {Log.F(total)}");

		await EntityCollection.UpdateOneAsync(
			Filter.Eq(run => run.RunId, runId),
			Update.Set(run => run.Total, total).Set(run => run.UpdatedAt, now),
			cancellationToken: cancellationToken);
	}

	public async Task Finish(Guid runId, RefreshStatus status, int total, string? error, DateTimeOffset now,
		CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(runId)} {Log.F(status)}");

		await EntityCollection.UpdateOneAsync(
			Filter.Eq(run => run.RunId, runId),
			Update
				.Set(run => run.Status, status)
				.Set(run => run.Total, total)
				.Set(run => run.Error, error)
				.Set(run => run.UpdatedAt, now)
				.Set(run => run.FinishedAt, now),
			cancellationToken: cancellationToken);
	}

	public async Task<RefreshRunEntity?> GetActive(AnimeDate date, RefreshKind kind, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(date)} {Log.F(kind)}");

		var filter = Filter.And(
			Active,
			Filter.Eq(run => run.Date.Year, date.Year),
			Filter.Eq(run => run.Date.Season, date.Season),
			KindIs(kind));

		return await EntityCollection.Find(filter).FirstOrDefaultAsync(cancellationToken);
	}

	public async Task<List<RefreshRunEntity>> GetActive(CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace();

		return await EntityCollection.Find(Active).ToListAsync(cancellationToken);
	}

	public async Task<List<RefreshRunEntity>> GetRecent(int limit, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(limit)}");

		return await EntityCollection
			.Find(Filter.Empty)
			.SortByDescending(run => run.StartedAt)
			.Limit(limit)
			.ToListAsync(cancellationToken);
	}

	public async Task<bool> Interrupt(RefreshRunEntity run, DateTimeOffset now, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(run.RunId)}");

		var result = await EntityCollection.UpdateOneAsync(
			Filter.And(
				Filter.Eq(stored => stored.RunId, run.RunId),
				Filter.Eq(stored => stored.JobId, run.JobId),
				Filter.Eq(stored => stored.Status, run.Status),
				Filter.Eq(stored => stored.UpdatedAt, run.UpdatedAt)),
			Update
				.Set(stored => stored.Status, RefreshStatus.Interrupted)
				.Set(stored => stored.Error, "The process stopped while this run was going.")
				.Set(stored => stored.UpdatedAt, now)
				.Set(stored => stored.FinishedAt, now),
			cancellationToken: cancellationToken);

		return result.ModifiedCount == 1;
	}

	/// <summary>Runs written before the kind existed carry no field, and every one of them was a season refresh.</summary>
	private static FilterDefinition<RefreshRunEntity> KindIs(RefreshKind kind)
	{
		return kind == RefreshKind.Season
			? Filter.Or(Filter.Eq(run => run.Kind, RefreshKind.Season), Filter.Exists(run => run.Kind, false))
			: Filter.Eq(run => run.Kind, kind);
	}
}
