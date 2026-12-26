using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using AnimeTracker.Abstractions.Models.Base.Refresh;
using AnimeTracker.Abstractions.Models.Entities;
using AnimeTracker.Core.Services;
using Hangfire;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies;
using Hangfire.Mongo.Migration.Strategies.Backup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Xunit;

namespace AnimeTracker.Integration.Tests;

/// <summary>
///     The application itself, as two processes, one of which is killed. AniList is a local server that
///     answers when the test says so; no dub platform is configured.
/// </summary>
public sealed class PowerCutTests(MongoFixture mongo) : IAsyncLifetime
{
	private const string Season =
		"""
		{"data":{"Page":{"pageInfo":{"hasNextPage":false},"media":[{"id":1,"siteUrl":"https://anilist.test/1","format":"TV","isAdult":false,
		"title":{"romaji":"Anime"},"studios":{"nodes":[]},"airingSchedule":{"nodes":[]}}]}}}
		""";

	private readonly string _connectionString = mongo.NewDatabase();

	private readonly List<Process> _instances = [];

	/// <summary>The requests AniList received and has not answered.</summary>
	private readonly Channel<TaskCompletionSource> _requests = Channel.CreateUnbounded<TaskCompletionSource>();

	private readonly WebApplication _aniList = WebApplication.CreateSlimBuilder().Build();

	private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

	private IMongoDatabase Database => new MongoClient(_connectionString).GetDatabase(MongoUrl.Create(_connectionString).DatabaseName);

	public async ValueTask InitializeAsync()
	{
		_aniList.Urls.Add("http://127.0.0.1:0");
		_aniList.MapPost("/", async (HttpContext context) =>
		{
			var answer = new TaskCompletionSource();
			await _requests.Writer.WriteAsync(answer, context.RequestAborted);
			await answer.Task.WaitAsync(context.RequestAborted);

			return Results.Content(Season, "application/json");
		});
		await _aniList.StartAsync();
	}

	public async ValueTask DisposeAsync()
	{
		foreach (var instance in _instances)
		{
			instance.Kill(true);
			await instance.WaitForExitAsync();
			instance.Dispose();
		}

		await _aniList.DisposeAsync();
	}

	private async Task<Process> Start()
	{
		var port = FreePort();
		var start = new ProcessStartInfo("dotnet", ["AnimeTracker.Web.dll"])
		{
			WorkingDirectory = AppContext.BaseDirectory,
			Environment =
			{
				["ASPNETCORE_ENVIRONMENT"] = "Production",
				["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}",
				["ConnectionStrings__MongoDB"] = _connectionString,
				["AniList__Endpoint"] = _aniList.Urls.Single(),
				["Auth__Authority"] = "http://keycloak.test/realms/apps",
				["Dub__Proxy"] = "",
				["Crunchyroll__Gateway"] = "",
				["OTEL_EXPORTER_OTLP_ENDPOINT"] = ""
			}
		};
		var instance = Process.Start(start)!;
		_instances.Add(instance);

		using var client = new HttpClient();
		var elapsed = Stopwatch.StartNew();
		while (true)
			try
			{
				(await client.GetAsync($"http://127.0.0.1:{port}/health", Cancellation)).EnsureSuccessStatusCode();
				return instance;
			}
			catch (HttpRequestException) when (elapsed.Elapsed < TimeSpan.FromSeconds(60) && !instance.HasExited)
			{
				await Task.Delay(200, Cancellation);
			}
	}

	private static int FreePort()
	{
		using var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		return ((IPEndPoint)listener.LocalEndpoint).Port;
	}

	private void TriggerDailyRefresh()
	{
		var url = MongoUrl.Create(_connectionString);
		var storage = new MongoStorage(new MongoClient(url), url.DatabaseName, new MongoStorageOptions
		{
			Prefix = "hangfire",
			MigrationOptions = new MongoMigrationOptions { MigrationStrategy = new MigrateMongoMigrationStrategy(), BackupStrategy = new CollectionMongoBackupStrategy() },
			CheckQueuedJobsStrategy = CheckQueuedJobsStrategy.TailNotificationsCollection
		});

		new RecurringJobManager(storage).Trigger(AnimeRefreshJob.RecurringJobId);
	}

	private Task<List<RefreshRunEntity>> Runs()
	{
		return Database.GetCollection<RefreshRunEntity>("RefreshRun").Find(Builders<RefreshRunEntity>.Filter.Empty).ToListAsync(Cancellation);
	}

	[Fact]
	public async Task The_survivor_finishes_the_refresh_of_an_instance_that_vanished()
	{
		var dying = await Start();
		TriggerDailyRefresh();
		await _requests.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(60), Cancellation);

		// The other one arrives while the refresh goes, as during a deployment: the run is not its own to close.
		await Start();
		await Task.Delay(TimeSpan.FromSeconds(5), Cancellation);
		var run = (await Runs()).ShouldHaveSingleItem();
		run.Status.ShouldBe(RefreshStatus.Running);

		dying.Kill(true);
		var elapsed = Stopwatch.StartNew();

		var again = await _requests.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(90), Cancellation);
		TestContext.Current.SendDiagnosticMessage("Taken over after {0:F1} s", elapsed.Elapsed.TotalSeconds);
		elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60));
		again.SetResult();

		while ((await Runs()).Single().Status == RefreshStatus.Running && elapsed.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(200, Cancellation);
		var finished = (await Runs()).ShouldHaveSingleItem();
		finished.RunId.ShouldBe(run.RunId);
		finished.Status.ShouldBe(RefreshStatus.Succeeded);
		(await Database.GetCollection<AnimeEntity>("Anime").CountDocumentsAsync(Builders<AnimeEntity>.Filter.Empty, cancellationToken: Cancellation)).ShouldBe(1);
	}
}
