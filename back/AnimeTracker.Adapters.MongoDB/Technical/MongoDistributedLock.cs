using System.Collections.Concurrent;
using AnimeTracker.Abstractions.Interfaces.Adapters;
using Elyspio.Utils.Telemetry;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AnimeTracker.Adapters.MongoDB.Technical;

/// <summary>
///     Leases in the <c>locks</c> collection: one document per lock, with an owner and an expiry the holder
///     pushes back while it works. Expiries are computed and compared on the MongoDB server
///     (<c>$$NOW</c>), so the instances' clocks never need to agree. Callers of the same process queue on
///     a local semaphore first, so only one of them polls MongoDB.
/// </summary>
internal sealed class MongoDistributedLock(IMongoDatabase database, ILogger<MongoDistributedLock> logger) : IDistributedLock
{
	private const int DuplicateKey = 11000;

	/// <summary>A release that cannot reach MongoDB must not hold up a shutdown: the lock expires anyway.</summary>
	private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(3);

	private readonly IMongoCollection<BsonDocument> _locks = database.GetCollection<BsonDocument>("locks");

	private readonly ConcurrentDictionary<string, SemaphoreSlim> _local = new();

	/// <summary>How long the others wait for an instance that died holding a lock.</summary>
	internal TimeSpan Ttl { get; init; } = TimeSpan.FromSeconds(30);

	internal TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(10);

	internal TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

	public async Task<IAsyncDisposable> Acquire(string name, TimeSpan cooldown = default, CancellationToken cancellationToken = default)
	{
		using var trace = logger.Trace($"{Log.F(name)}");

		var local = _local.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
		await local.WaitAsync(cancellationToken);

		var owner = $"{Environment.MachineName}/{Guid.NewGuid():N}";
		// True from the moment a claim is sent until its answer: MongoDB may have granted it meanwhile.
		var unanswered = false;

		try
		{
			while (true)
			{
				// Woken right when the lock expires, as after a cooldown: polling on a fixed step would
				// always lose the race against the instance that has just released it.
				var wait = PollInterval;

				// A primary that vanished with its machine never answers. The next attempt goes to its successor.
				using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				attempt.CancelAfter(RenewInterval);

				try
				{
					unanswered = true;
					var remaining = await Claim(name, owner, attempt.Token);
					unanswered = false;

					if (remaining is null) return new Lease(this, name, owner, cooldown, local, logger);
					if (remaining < wait) wait = remaining.Value;
				}
				catch (Exception exception) when (attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
				{
					logger.LogWarning(exception, "MongoDB did not answer the claim of the lock {Lock}, trying again", name);
				}

				await Task.Delay(wait, cancellationToken);
			}
		}
		catch
		{
			if (unanswered) await Release(name, owner, TimeSpan.Zero);
			local.Release();
			throw;
		}
	}

	/// <summary>
	///     Null once the lock is ours, else how long until it expires. One round trip either way. A claim
	///     granted whose answer was lost is recognised by its owner, and its expiry starts over.
	/// </summary>
	private async Task<TimeSpan?> Claim(string name, string owner, CancellationToken cancellationToken)
	{
		var free = new BsonDocument("$or", new BsonArray
		{
			new BsonDocument("$lte", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$expiresAt", "$$NOW" }), "$$NOW" }),
			new BsonDocument("$eq", new BsonArray { "$owner", new BsonDocument("$literal", owner) })
		});

		var claim = new BsonDocument("$set", new BsonDocument
		{
			{ "owner", If(free, new BsonDocument("$literal", owner), "$owner") },
			{ "expiresAt", If(free, InMilliseconds(Ttl), "$expiresAt") },
			{ "remainingMs", If(free, 0L, new BsonDocument("$subtract", new BsonArray { "$expiresAt", "$$NOW" })) }
		});

		try
		{
			var held = await _locks.FindOneAndUpdateAsync(
				new BsonDocument("_id", name),
				Builders<BsonDocument>.Update.Pipeline(new[] { claim }),
				new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
				cancellationToken);

			return held["owner"] == owner ? null : TimeSpan.FromMilliseconds(Math.Max(1, held["remainingMs"].ToInt64()));
		}
		catch (MongoCommandException exception) when (exception.Code == DuplicateKey)
		{
			// Two instances created the document at the same moment; the other one has it.
			return PollInterval;
		}
	}

	private async Task<bool> Renew(string name, string owner, CancellationToken cancellationToken)
	{
		return (await _locks.UpdateOneAsync(Owned(name, owner), Expire(owner, Ttl), cancellationToken: cancellationToken)).MatchedCount == 1;
	}

	/// <summary>Best effort: what the lock protected is done, and it expires on its own.</summary>
	private async Task Release(string name, string owner, TimeSpan cooldown)
	{
		try
		{
			using var timeout = new CancellationTokenSource(ReleaseTimeout);
			if (cooldown > TimeSpan.Zero) await _locks.UpdateOneAsync(Owned(name, owner), Expire("", cooldown), cancellationToken: timeout.Token);
			else await _locks.DeleteOneAsync(Owned(name, owner), timeout.Token);
		}
		catch (Exception exception)
		{
			logger.LogWarning(exception, "Could not release the lock {Lock}", name);
		}
	}

	private static BsonDocument Owned(string name, string owner)
	{
		return new BsonDocument { { "_id", name }, { "owner", owner } };
	}

	private static UpdateDefinition<BsonDocument> Expire(string owner, TimeSpan after)
	{
		return Builders<BsonDocument>.Update.Pipeline(new[]
		{
			new BsonDocument("$set", new BsonDocument { { "owner", new BsonDocument("$literal", owner) }, { "expiresAt", InMilliseconds(after) } })
		});
	}

	private static BsonDocument InMilliseconds(TimeSpan delay)
	{
		return new BsonDocument("$add", new BsonArray { "$$NOW", (long)delay.TotalMilliseconds });
	}

	private static BsonDocument If(BsonValue condition, BsonValue then, BsonValue otherwise)
	{
		return new BsonDocument("$cond", new BsonArray { condition, then, otherwise });
	}

	private sealed class Lease : IAsyncDisposable
	{
		private readonly TimeSpan _cooldown;

		private readonly CancellationTokenSource _disposed = new();

		private readonly SemaphoreSlim _local;

		private readonly MongoDistributedLock _locks;

		private readonly string _name;

		private readonly string _owner;

		private readonly Task _renewal;

		private readonly ILogger _logger;

		private int _released;

		public Lease(MongoDistributedLock locks, string name, string owner, TimeSpan cooldown, SemaphoreSlim local, ILogger logger)
		{
			_locks = locks;
			_logger = logger;
			_name = name;
			_owner = owner;
			_cooldown = cooldown;
			_local = local;
			_renewal = RenewUntilDisposed();
		}

		public async ValueTask DisposeAsync()
		{
			if (Interlocked.Exchange(ref _released, 1) == 1) return;

			await _disposed.CancelAsync();
			await _renewal;

			await _locks.Release(_name, _owner, _cooldown);
			_disposed.Dispose();
			_local.Release();
		}

		private async Task RenewUntilDisposed()
		{
			var delay = _locks.RenewInterval;

			while (true)
				try
				{
					await Task.Delay(delay, _disposed.Token);

					using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
					attempt.CancelAfter(_locks.RenewInterval);

					if (await _locks.Renew(_name, _owner, attempt.Token))
					{
						delay = _locks.RenewInterval;
						continue;
					}

					_logger.LogWarning("The lock {Lock} expired before it could be renewed", _name);
					return;
				}
				catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
				{
					return;
				}
				catch (Exception exception)
				{
					_logger.LogWarning(exception, "Could not renew the lock {Lock}, trying again", _name);
					// Sooner than usual: a full interval more would let the lock expire.
					delay = _locks.RenewInterval / 4;
				}
		}
	}
}
