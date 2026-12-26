using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Net;
using System.Text;
using AnimeTracker.Abstractions.Interfaces.Adapters;
using AnimeTracker.Abstractions.Interfaces.Repositories;
using AnimeTracker.Abstractions.Interfaces.Services;
using AnimeTracker.Abstractions.Models.Base.Anime;
using AnimeTracker.Abstractions.Models.Base.Dub;
using AnimeTracker.Abstractions.Models.Base.Refresh;
using AnimeTracker.Abstractions.Models.Base.Studios;
using AnimeTracker.Abstractions.Models.Entities;
using AnimeTracker.Adapters.Adn.Injections;
using AnimeTracker.Adapters.Crunchyroll.Injections;
using AnimeTracker.Adapters.Hangfire.Injections;
using AnimeTracker.Adapters.MongoDB.Injections;
using AnimeTracker.Core.Injections;
using AnimeTracker.Core.Services;
using AnimeTracker.Core.Services.Dub;
using Hangfire;
using Hangfire.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AnimeTracker.Integration.Tests;

/// <summary>
///     Two complete compositions of the application against one database. The sources are substituted:
///     nothing here reaches the network.
/// </summary>
public class TwoInstancesTests(MongoFixture mongo)
{
	private static readonly AnimeDate Fall2026 = new(2026, AnimeSeason.Fall);

	private static readonly DateOnly Premiere = new(2026, 10, 3);

	private readonly string _connectionString = mongo.NewDatabase();

	private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

	private static AnimeBase Anime(int sourceId = 1, int? studioId = null)
	{
		return new AnimeBase
		{
			SourceId = sourceId,
			Date = Fall2026,
			Title = $"Anime {sourceId}",
			Description = "",
			Studio = "",
			StudioId = studioId,
			ImageUrl = "",
			Url = "",
			Format = AnimeFormat.Tv,
			IsAdult = false,
			Score = null,
			Popularity = 0,
			VotesCount = null,
			EpisodesCount = 12,
			Genres = [],
			Episodes = [new Episode(1, Premiere)]
		};
	}

	private IConfiguration Configuration(params (string Key, string Value)[] settings)
	{
		return new ConfigurationBuilder().AddInMemoryCollection(settings
			.Append(("ConnectionStrings:MongoDB", _connectionString))
			.Select(setting => KeyValuePair.Create(setting.Item1, (string?)setting.Item2))).Build();
	}

	/// <summary>The services of one instance, its scheduler substituted.</summary>
	private ServiceProvider Services(IAnimeSourceAdapter? source = null, IHangfireJobAdapter? jobs = null, IDubPlatformAdapter? platform = null)
	{
		var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System).AddPersistence(Configuration()).AddCore();
		services.AddSingleton(source ?? Substitute.For<IAnimeSourceAdapter>());
		services.AddSingleton(jobs ?? Substitute.For<IHangfireJobAdapter>());
		if (platform is not null) services.AddSingleton(platform);

		return services.BuildServiceProvider();
	}

	/// <summary>
	///     One whole instance: its hosted services and its Hangfire server run. Stopped but never disposed:
	///     Hangfire logs through a static that keeps the logger factory of one of them.
	/// </summary>
	private async Task<IHost> Start(IDubPlatformAdapter platform, IAnimeSourceAdapter? source = null)
	{
		var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
		builder.Services.AddSingleton(TimeProvider.System).AddPersistence(Configuration()).AddHangfireJobs(Configuration()).AddCore();
		builder.Services.AddSingleton(source ?? Substitute.For<IAnimeSourceAdapter>());
		builder.Services.AddSingleton(platform);

		var host = builder.Build();
		await host.StartAsync(Cancellation);

		return host;
	}

	private static async Task Until(Func<Task<bool>> condition, TimeSpan timeout)
	{
		var elapsed = Stopwatch.StartNew();
		while (!await condition())
		{
			elapsed.Elapsed.ShouldBeLessThan(timeout);
			await Task.Delay(100, Cancellation);
		}
	}

	[Fact]
	public async Task Asking_both_for_the_same_season_queues_one_refresh()
	{
		var jobs = Substitute.For<IHangfireJobAdapter>();
		jobs.Enqueue(Arg.Any<Expression<Func<AnimeRefreshJob, Task>>>()).Returns("job");
		jobs.IsPending("job").Returns(true);
		await using var first = Services(jobs: jobs);
		await using var second = Services(jobs: jobs);

		var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
			(i % 2 == 0 ? first : second).GetRequiredService<IAnimeService>().QueueRefresh(Fall2026, Cancellation)));

		results.Count(result => !result.AlreadyRunning).ShouldBe(1);
		results.Select(result => result.Run.RunId).Distinct().Count().ShouldBe(1);
		jobs.ReceivedWithAnyArgs(1).Enqueue<AnimeRefreshJob>(default!);
	}

	[Fact]
	public async Task Asking_both_for_the_same_dub_sync_queues_one()
	{
		var jobs = Substitute.For<IHangfireJobAdapter>();
		jobs.Enqueue(Arg.Any<Expression<Func<DubSyncJob, Task>>>()).Returns("job");
		jobs.IsPending("job").Returns(true);
		await using var first = Services(jobs: jobs, platform: Substitute.For<IDubPlatformAdapter>());
		await using var second = Services(jobs: jobs, platform: Substitute.For<IDubPlatformAdapter>());

		var runs = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
			(i % 2 == 0 ? first : second).GetRequiredService<IDubService>().QueueSync(Fall2026, Cancellation)));

		runs.Count(run => run is not null).ShouldBe(1);
		jobs.ReceivedWithAnyArgs(1).Enqueue<DubSyncJob>(default!);
	}

	[Fact]
	public async Task First_reads_of_a_studio_on_both_cost_the_source_one_fetch()
	{
		var source = Substitute.For<IAnimeSourceAdapter>();
		source.GetStudio(7, Arg.Any<CancellationToken>()).Returns(async Task<StudioFilmographyBase?> (_) =>
		{
			await Task.Delay(300, Cancellation);
			return new StudioFilmographyBase { StudioId = 7, Name = "Studio", Url = "", Works = [] };
		});
		await using var first = Services(source);
		await using var second = Services(source);
		await first.GetRequiredService<IAnimeRepository>().Refresh(Fall2026, [Anime(studioId: 7)], Cancellation);

		var studios = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
			(i % 2 == 0 ? first : second).GetRequiredService<IStudioService>().Get(7, Cancellation)));

		studios.ShouldAllBe(studio => studio.IsSuccess);
		await source.ReceivedWithAnyArgs(1).GetStudio(default, Cancellation);
	}

	[Theory]
	[InlineData(DubPlatform.Adn)]
	[InlineData(DubPlatform.Crunchyroll)]
	public async Task Both_ask_a_platform_at_the_pace_of_one(DubPlatform platform)
	{
		const int delayMs = 100;
		var requests = new ConcurrentBag<(long Start, long End)>();

		await using var first = PlatformServices();
		await using var second = PlatformServices();
		var adapters = new[] { first, second }.Select(services => services.GetServices<IDubPlatformAdapter>().Single(adapter => adapter.Platform == platform)).ToArray();

		await Task.WhenAll(Enumerable.Range(0, 12).Select(i => adapters[i % 2].Search("title", Cancellation)));

		var ordered = requests.OrderBy(request => request.Start).ToArray();
		ordered.Length.ShouldBeGreaterThanOrEqualTo(12);
		foreach (var (previous, next) in ordered.Zip(ordered.Skip(1)))
			// The delay runs from the end of a request, minus the millisecond the store rounds to.
			Stopwatch.GetElapsedTime(previous.End, next.Start).TotalMilliseconds.ShouldBeGreaterThan(delayMs - 5);

		ServiceProvider PlatformServices()
		{
			var configuration = Configuration(("Dub:Proxy", "http://proxy.test"), ("Crunchyroll:Gateway", "http://crunchyroll.test"),
				("Adn:BaseUrl", "http://adn.test"), ("Adn:RequestDelayMs", $"{delayMs}"), ("Crunchyroll:RequestDelayMs", $"{delayMs}"));
			var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System)
				.AddPersistence(configuration).AddAdnAdapter(configuration).AddCrunchyrollAdapter(configuration);
			foreach (var client in new[] { "Adn", "Crunchyroll" }) services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new Platform(requests));

			return services.BuildServiceProvider();
		}
	}

	[Fact]
	public async Task Stopping_one_leaves_the_daily_refresh_scheduled_for_the_other()
	{
		var first = await Start(Substitute.For<IDubPlatformAdapter>());
		var second = await Start(Substitute.For<IDubPlatformAdapter>());

		await first.StopAsync(Cancellation);

		using var connection = JobStorage.Current.GetConnection();
		connection.GetRecurringJobs().Single().Id.ShouldBe(AnimeRefreshJob.RecurringJobId);
		await second.StopAsync(Cancellation);
	}

	[Fact]
	public async Task Stopping_one_in_the_middle_of_a_dub_sync_hands_it_to_the_other()
	{
		var started = new TaskCompletionSource();
		var stopping = Substitute.For<IDubPlatformAdapter>();
		stopping.Search(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async call =>
		{
			started.TrySetResult();
			await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
			return [];
		});
		var staying = Substitute.For<IDubPlatformAdapter>();
		staying.Search(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);

		var first = await Start(stopping);
		var runs = first.Services.GetRequiredService<IRefreshRunRepository>();
		await first.Services.GetRequiredService<IAnimeRepository>().Refresh(Fall2026, [Anime()], Cancellation);
		var run = await first.Services.GetRequiredService<IDubService>().QueueSync(Fall2026, Cancellation);
		await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
		var second = await Start(staying);

		var elapsed = Stopwatch.StartNew();
		await first.StopAsync(Cancellation);
		elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));

		// Up to 15 s: a job given back is found by the scheduler's next poll, unlike a new one.
		await Until(async () => (await runs.GetRecent(10, Cancellation)).Single().Status == RefreshStatus.Succeeded, TimeSpan.FromSeconds(45));
		(await runs.GetRecent(10, Cancellation)).Single().RunId.ShouldBe(run!.RunId);
		await staying.ReceivedWithAnyArgs().Search(default!, Cancellation);
		await second.StopAsync(Cancellation);
	}

	[Theory]
	[InlineData("", 10_000)]
	[InlineData("&socketTimeoutMS=45000", 45_000)]
	[InlineData("&sockettimeoutms=0", 0)]
	public void Gives_up_on_a_silent_MongoDB_after_ten_seconds_unless_told_otherwise(string option, int expectedMs)
	{
		var connectionString = $"mongodb://mongo.test/anime?appName=test{option}";
		var configuration = new ConfigurationBuilder().AddInMemoryCollection([KeyValuePair.Create("ConnectionStrings:MongoDB", (string?)connectionString)]).Build();
		using var services = new ServiceCollection().AddLogging().AddPersistence(configuration).BuildServiceProvider();

		services.GetRequiredService<IMongoClient>().Settings.SocketTimeout.TotalMilliseconds.ShouldBe(expectedMs);
		HangfireModule.ClientSettings(connectionString).SocketTimeout.TotalMilliseconds.ShouldBe(expectedMs);
	}

	[Fact]
	public async Task A_run_queued_twice_is_done_once()
	{
		// Its first instance died after queuing the job and before recording its id, so another one queued
		// the run again: both jobs exist.
		var source = Substitute.For<IAnimeSourceAdapter>();
		source.GetSeason(Fall2026, Arg.Any<CancellationToken>()).Returns(async _ =>
		{
			await Task.Delay(500, Cancellation);
			return new[] { Anime() };
		});
		var host = await Start(Substitute.For<IDubPlatformAdapter>(), source);
		var runs = host.Services.GetRequiredService<IRefreshRunRepository>();
		var jobs = host.Services.GetRequiredService<IHangfireJobAdapter>();
		var runId = Guid.NewGuid();
		await runs.Queue(runId, Fall2026, RefreshKind.Season, DateTimeOffset.UtcNow, Cancellation);

		string[] ids = [Enqueue(), Enqueue()];
		await Until(() => Task.FromResult(!ids.Any(jobs.IsPending)), TimeSpan.FromSeconds(30));

		await source.ReceivedWithAnyArgs(1).GetSeason(default!, Cancellation);
		var run = (await runs.GetRecent(10, Cancellation)).Single(run => run.RunId == runId);
		run.Status.ShouldBe(RefreshStatus.Succeeded);
		ids.ShouldContain(run.JobId);
		await host.StopAsync(Cancellation);

		string Enqueue()
		{
			return jobs.Enqueue<AnimeRefreshJob>(job => job.RefreshSeason(Fall2026.Year, Fall2026.Season, runId));
		}
	}

	[Fact]
	public async Task A_run_belongs_to_the_first_job_that_begins_it()
	{
		await using var instance = Services();
		var runs = instance.GetRequiredService<IRefreshRunRepository>();
		var now = DateTimeOffset.UtcNow;
		var runId = Guid.NewGuid();
		await runs.Queue(runId, Fall2026, RefreshKind.Season, now, Cancellation);

		(await runs.Begin(runId, "first", now, Cancellation)).ShouldBeTrue();
		await runs.SetJob(runId, "second", Cancellation);
		(await runs.Begin(runId, "second", now, Cancellation)).ShouldBeFalse();
		// Handed to another instance, a job keeps its id.
		(await runs.Begin(runId, "first", now, Cancellation)).ShouldBeTrue();

		var closed = Guid.NewGuid();
		var run = await runs.Queue(closed, Fall2026, RefreshKind.Season, now, Cancellation);
		(await runs.Interrupt(run, now, Cancellation)).ShouldBeTrue();
		(await runs.Begin(closed, "late", now, Cancellation)).ShouldBeFalse();
	}

	[Fact]
	public async Task A_refresh_repairs_a_season_that_holds_an_anime_twice()
	{
		await using var instance = Services();
		var animes = instance.GetRequiredService<IAnimeRepository>();
		var stored = instance.GetRequiredService<IMongoDatabase>().GetCollection<AnimeEntity>("Anime");
		await animes.Refresh(Fall2026, [Anime(), Anime(2), Anime(3)], Cancellation);
		var before = await animes.GetBySeason(Fall2026, Cancellation);
		var identities = before.Select(anime => (anime.SourceId, anime.Id)).ToArray();
		var otherSeason = Anime();
		otherSeason.Date = new AnimeDate(2027, AnimeSeason.Winter);
		await animes.Refresh(otherSeason.Date, [otherSeason], Cancellation);
		foreach (var sourceId in new[] { 1, 3 })
		{
			var copy = before.Single(anime => anime.SourceId == sourceId);
			copy.Id = ObjectId.GenerateNewId();
			await stored.InsertOneAsync(copy, cancellationToken: Cancellation);
		}

		// AniList repeats one, and no longer lists the third.
		await animes.Refresh(Fall2026, [Anime(), Anime(2), Anime(2)], Cancellation);

		var after = await animes.GetBySeason(Fall2026, Cancellation);
		after.Select(anime => (anime.SourceId, anime.Id)).ShouldBe(identities, true);
		(await animes.GetBySeason(otherSeason.Date, Cancellation)).Count.ShouldBe(1);
	}

	[Fact]
	public async Task Closes_only_the_runs_nothing_will_ever_finish()
	{
		var jobs = Substitute.For<IHangfireJobAdapter>();
		jobs.IsPending("held").Returns(true);
		await using var instance = Services(jobs: jobs);
		var runs = instance.GetRequiredService<IRefreshRunRepository>();

		var now = DateTimeOffset.UtcNow;
		var held = await Run("held", now.AddHours(-1));
		var lost = await Run("lost", now.AddHours(-1));
		// Died between recording the run and queuing its job: this one would block its season forever.
		var neverQueued = await Run(null, now.AddHours(-1));
		var beingQueued = await Run(null, now);

		await instance.GetRequiredService<IAnimeService>().CloseAbandonedRuns(Cancellation);

		var statuses = (await runs.GetRecent(10, Cancellation)).ToDictionary(run => run.RunId, run => run.Status);
		statuses[held].ShouldBe(RefreshStatus.Queued);
		statuses[lost].ShouldBe(RefreshStatus.Interrupted);
		statuses[neverQueued].ShouldBe(RefreshStatus.Interrupted);
		statuses[beingQueued].ShouldBe(RefreshStatus.Queued);

		async Task<Guid> Run(string? jobId, DateTimeOffset at)
		{
			var runId = Guid.NewGuid();
			await runs.Queue(runId, Fall2026, RefreshKind.Season, at, Cancellation);
			if (jobId is not null) await runs.SetJob(runId, jobId, Cancellation);

			return runId;
		}
	}

	/// <summary>Answers every request after 20 ms with an empty catalogue, a token or a client id, and records when.</summary>
	private sealed class Platform(ConcurrentBag<(long Start, long End)> requests) : HttpMessageHandler
	{
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var start = Stopwatch.GetTimestamp();
			await Task.Delay(20, cancellationToken);
			requests.Add((start, Stopwatch.GetTimestamp()));

			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent("""{"accountAuthClientId":"id","access_token":"token","expires_in":300}""", Encoding.UTF8, "application/json")
			};
		}
	}
}
