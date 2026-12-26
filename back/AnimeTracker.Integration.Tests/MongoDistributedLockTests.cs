using System.Diagnostics;
using AnimeTracker.Adapters.MongoDB.Technical;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Shouldly;
using Xunit;

namespace AnimeTracker.Integration.Tests;

/// <summary>Each lock object stands for one instance of the application.</summary>
public class MongoDistributedLockTests(MongoFixture mongo)
{
	private readonly string _connectionString = mongo.NewDatabase();

	private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

	private MongoDistributedLock Instance(TimeSpan? ttl = null, TimeSpan? renew = null, string? connectionString = null)
	{
		var url = MongoUrl.Create(connectionString ?? _connectionString);

		return new MongoDistributedLock(new MongoClient(url).GetDatabase(url.DatabaseName), NullLogger<MongoDistributedLock>.Instance)
		{
			Ttl = ttl ?? TimeSpan.FromSeconds(30),
			RenewInterval = renew ?? TimeSpan.FromSeconds(10)
		};
	}

	[Fact]
	public async Task Excludes_the_other_instance_until_released()
	{
		var held = await Instance().Acquire("a", cancellationToken: Cancellation);

		var waiting = Instance().Acquire("a", cancellationToken: Cancellation);
		await using var unrelated = await Instance().Acquire("b", cancellationToken: Cancellation);
		await Task.Delay(500, Cancellation);
		waiting.IsCompleted.ShouldBeFalse();

		await held.DisposeAsync();
		await using var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
	}

	[Fact]
	public async Task Never_lets_two_instances_in_at_once()
	{
		var instances = Enumerable.Range(0, 4).Select(_ => Instance()).ToArray();
		var inside = 0;
		var overlaps = 0;

		await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
		{
			await using var held = await instances[i % instances.Length].Acquire("a", cancellationToken: Cancellation);
			if (Interlocked.Increment(ref inside) > 1) Interlocked.Increment(ref overlaps);
			await Task.Delay(5, Cancellation);
			Interlocked.Decrement(ref inside);
		}));

		overlaps.ShouldBe(0);
	}

	[Fact]
	public async Task Outlives_its_expiry_while_its_holder_is_alive()
	{
		await using var held = await Instance(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(200)).Acquire("a", cancellationToken: Cancellation);

		var waiting = Instance().Acquire("a", cancellationToken: Cancellation);
		await Task.Delay(TimeSpan.FromSeconds(3), Cancellation);
		waiting.IsCompleted.ShouldBeFalse();

		await held.DisposeAsync();
		await (await waiting).DisposeAsync();
	}

	[Fact]
	public async Task Is_taken_over_once_its_holder_is_dead()
	{
		// Never renewed nor released: what a power cut leaves behind.
		await Instance(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1)).Acquire("a", cancellationToken: Cancellation);

		await using var takenOver = await Instance().Acquire("a", cancellationToken: Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
	}

	[Fact]
	public async Task Is_acquired_even_when_the_answer_never_comes()
	{
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		var instance = Instance(renew: TimeSpan.FromSeconds(1), connectionString: connectionString);
		await (await instance.Acquire("warm-up", cancellationToken: Cancellation)).DisposeAsync();

		// Granted by MongoDB, unknown to the one who asked: asking again must not wait for its own lock.
		proxy.LoseTheNextReplyTo("findAndModify");
		await using var held = await instance.Acquire("a", cancellationToken: Cancellation).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
	}

	[Fact]
	public async Task Is_kept_when_the_answer_to_a_renewal_never_comes()
	{
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		await using var held = await Instance(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), connectionString).Acquire("a", cancellationToken: Cancellation);

		proxy.FreezeOpenConnections();
		var waiting = Instance().Acquire("a", cancellationToken: Cancellation);
		await Task.Delay(TimeSpan.FromSeconds(6), Cancellation);
		waiting.IsCompleted.ShouldBeFalse();

		await held.DisposeAsync();
		await (await waiting).DisposeAsync();
	}

	[Fact]
	public async Task A_cancelled_claim_leaves_nothing_behind()
	{
		var (proxy, connectionString) = MongoFixture.Through(_connectionString);
		await using var _ = proxy;
		var instance = Instance(connectionString: connectionString);
		await (await instance.Acquire("warm-up", cancellationToken: Cancellation)).DisposeAsync();

		proxy.LoseTheNextReplyTo("findAndModify");
		using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
		caller.CancelAfter(TimeSpan.FromSeconds(1));
		await Should.ThrowAsync<OperationCanceledException>(() => instance.Acquire("a", cancellationToken: caller.Token));

		await using var next = await Instance().Acquire("a", cancellationToken: Cancellation).WaitAsync(TimeSpan.FromSeconds(3), Cancellation);
	}

	[Fact]
	public async Task Is_withheld_from_everyone_during_its_cooldown()
	{
		var cooldown = TimeSpan.FromSeconds(1);

		await (await Instance().Acquire("a", cooldown, Cancellation)).DisposeAsync();
		var released = Stopwatch.StartNew();

		await using var next = await Instance().Acquire("a", cooldown, Cancellation);
		released.Elapsed.ShouldBeInRange(TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(3));
	}

	[Fact]
	public async Task Lets_a_waiting_instance_in_even_when_the_other_one_asks_again_at_once()
	{
		// A dub sync holds the platform for minutes, one request after another. An admin's pin served by
		// the other instance has to get its turn.
		var cooldown = TimeSpan.FromMilliseconds(100);
		var busy = Instance();
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);

		var sync = Task.Run(async () =>
		{
			while (!stop.IsCancellationRequested)
			{
				await using (await busy.Acquire("a", cooldown, Cancellation)) await Task.Delay(50, Cancellation);
				await Task.Delay(cooldown, Cancellation);
			}
		}, Cancellation);

		var other = Instance();
		for (var i = 0; i < 5; i++) await (await other.Acquire("a", cooldown, Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation)).DisposeAsync();

		await stop.CancelAsync();
		await sync;
	}
}
