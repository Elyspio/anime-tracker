using AnimeTracker.Abstractions.Interfaces.Adapters;
using AnimeTracker.Adapters.Hangfire.Adapters;
using Hangfire;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies;
using Hangfire.Mongo.Migration.Strategies.Backup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace AnimeTracker.Adapters.Hangfire.Injections;

public static class HangfireModule
{
	/// <summary>
	///     Same limit as the application's own client: the scheduler has to notice a primary that vanished
	///     with its machine, or no surviving instance ever takes the jobs over.
	/// </summary>
	private static readonly TimeSpan SocketTimeout = TimeSpan.FromSeconds(10);

	/// <summary>
	///     How long a stopping instance waits for its jobs. A refresh takes about a second; one still going
	///     after this is waiting for AniList, and another instance takes it over.
	/// </summary>
	private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

	public static IServiceCollection AddHangfireJobs(this IServiceCollection services, IConfiguration config)
	{
		var connectionString = config.GetConnectionString("MongoDB") ?? "mongodb://localhost:27017";
		var url = new MongoUrlBuilder(connectionString);
		var client = new MongoClient(ClientSettings(connectionString));

		services.AddHangfire(configuration => configuration
			.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
			.UseSimpleAssemblyNameTypeSerializer()
			.UseRecommendedSerializerSettings()
			.UseMongoStorage(client, url.DatabaseName, new MongoStorageOptions
			{
				MigrationOptions = new MongoMigrationOptions
				{
					MigrationStrategy = new MigrateMongoMigrationStrategy(),
					BackupStrategy = new CollectionMongoBackupStrategy()
				},
				Prefix = "hangfire",
				CheckConnection = true,
				// How long after an instance vanished its running job is handed to another one. The holder
				// renews it five times in that delay; the default of five minutes would leave a refresh
				// hanging that long after a power cut.
				SlidingInvisibilityTimeout = TimeSpan.FromSeconds(30),
				// Hangfire.Mongo watches a change stream by default, which only exists on a replica
				// set. Tailing the capped notifications collection is just as immediate and works
				// on a standalone server too, so where this is deployed stays an operational choice
				// rather than something the scheduler dictates.
				CheckQueuedJobsStrategy = CheckQueuedJobsStrategy.TailNotificationsCollection
			}));

		// A season refresh is idempotent and cheap to trigger again by hand. Hangfire's default of ten
		// automatic attempts would replay a failing job ten times over without anyone asking.
		GlobalJobFilters.Filters.Add(new AutomaticRetryAttribute { Attempts = 0 });
		GlobalJobFilters.Filters.Add(new CurrentJobFilter());

		// Two workers per instance so a second season does not have to wait out the first. Each refresh
		// is a single API call and the dub platforms are paced across instances, so this decides nothing
		// about how hard a source is hit. The name is only a prefix: Hangfire makes each server unique.
		services.AddHangfireServer(options =>
		{
			options.ServerName = "anime-tracker";
			options.WorkerCount = 2;
			options.ShutdownTimeout = ShutdownTimeout;
		});

		services.AddSingleton<IHangfireJobAdapter, HangfireJobAdapter>();

		return services;
	}

	internal static MongoClientSettings ClientSettings(string connectionString)
	{
		var settings = MongoClientSettings.FromConnectionString(connectionString);
		if (!connectionString.Contains("socketTimeout", StringComparison.OrdinalIgnoreCase)) settings.SocketTimeout = SocketTimeout;

		return settings;
	}
}
