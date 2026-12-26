using Elyspio.Utils.Telemetry;
using AnimeTracker.Abstractions.Interfaces.Repositories;
using AnimeTracker.Abstractions.Models.Base.Anime;
using AnimeTracker.Abstractions.Models.Base.Studios;
using AnimeTracker.Abstractions.Models.Entities;
using AnimeTracker.Adapters.MongoDB.Repositories.Base;
using Mapster;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace AnimeTracker.Adapters.MongoDB.Repositories;

internal class AnimeRepository(IMongoDatabase database, ILogger<AnimeRepository> logger)
	: CrudRepository<AnimeEntity, AnimeBase>(database, logger), IAnimeRepository
{
	/// <summary>
	///     Set once the indexes exist. Every read is by season or by studio, and without them each one
	///     scans every anime of every season stored. Built on the write path, so a store nobody has
	///     refreshed into is never asked to index anything. Not a Lazy: a failed attempt is retried.
	/// </summary>
	private volatile bool _indexed;

	public async Task<List<AnimeEntity>> GetBySeason(AnimeDate date, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(date)}");

		return await EntityCollection.Find(SeasonFilter(date)).ToListAsync(cancellationToken);
	}

	public async Task<AnimeEntity?> GetBySourceId(int sourceId, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(sourceId)}");

		return await EntityCollection.Find(Filter.Eq(anime => anime.SourceId, sourceId)).FirstOrDefaultAsync(cancellationToken);
	}

	public async Task SetStudio(int sourceId, StudioReference studio, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(sourceId)} {Log.F(studio.Id)}");

		await EntityCollection.UpdateManyAsync(
			Filter.Eq(anime => anime.SourceId, sourceId),
			Update.Set(anime => anime.StudioId, studio.Id).Set(anime => anime.Studio, studio.Name),
			cancellationToken: cancellationToken);
	}

	public async Task<bool> HasStudio(int studioId, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(studioId)}");

		return await EntityCollection.Find(Filter.Eq(anime => anime.StudioId, studioId)).AnyAsync(cancellationToken);
	}

	public async Task Refresh(AnimeDate date, IReadOnlyCollection<AnimeBase> animes, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(date)} {Log.F(animes.Count)}");

		if (animes.Count == 0) return;

		await EnsureIndexes(cancellationToken);

		// Two refreshes of a season can overlap, when an instance lost its job without knowing it yet, and
		// both insert what neither found. Only this collection holds an anime's document id, everything
		// else refers to its SourceId: the extra copies carry nothing of their own.
		var copies = (await EntityCollection.Find(SeasonFilter(date)).SortBy(anime => anime.Id).ToListAsync(cancellationToken))
			.GroupBy(anime => anime.SourceId)
			.ToArray();
		var existing = copies.ToDictionary(group => group.Key, group => group.First());
		var extras = copies.SelectMany(group => group.Skip(1)).ToArray();

		// Replace wholesale: one fetch carries every field an anime has, episodes included, so there
		// is nothing stored worth merging in. Only the document id has to survive.
		// AniList can repeat an anime when its order moves between two pages.
		var operations = animes.DistinctBy(anime => anime.SourceId).Select(WriteModel<AnimeEntity> (anime) =>
		{
			var entity = anime.Adapt<AnimeEntity>();

			if (!existing.TryGetValue(anime.SourceId, out var stored)) return new InsertOneModel<AnimeEntity>(entity);

			entity.Id = stored.Id;

			return new ReplaceOneModel<AnimeEntity>(Filter.Eq(e => e.Id, stored.Id), entity);
		}).ToList();

		if (extras.Length > 0)
		{
			logger.LogWarning("Season {Date} holds extra copies of the animes {SourceIds}, deleting them", date, extras.Select(anime => anime.SourceId).Distinct());
			operations.Add(new DeleteManyModel<AnimeEntity>(Filter.In(e => e.Id, extras.Select(anime => anime.Id))));
		}

		await EntityCollection.BulkWriteAsync(operations, new BulkWriteOptions { IsOrdered = false }, cancellationToken);
	}

	private async Task EnsureIndexes(CancellationToken cancellationToken)
	{
		if (_indexed) return;

		await CreateIndexIfMissing([$"{nameof(AnimeBase.Date)}.{nameof(AnimeDate.Year)}", $"{nameof(AnimeBase.Date)}.{nameof(AnimeDate.Season)}"], false, cancellationToken);
		await CreateIndexIfMissing([nameof(AnimeBase.StudioId)], false, cancellationToken);
		_indexed = true;
	}

	private static FilterDefinition<AnimeEntity> SeasonFilter(AnimeDate date)
	{
		return Builders<AnimeEntity>.Filter.Where(anime => anime.Date.Year == date.Year && anime.Date.Season == date.Season);
	}
}
