using Elyspio.Utils.Telemetry;
using AnimeTracker.Abstractions.Interfaces.Adapters;
using AnimeTracker.Abstractions.Interfaces.Repositories;
using AnimeTracker.Adapters.MongoDB.Repositories;
using AnimeTracker.Adapters.MongoDB.Technical;
using Elyspio.Utils.Telemetry.MongoDB.Business;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace AnimeTracker.Adapters.MongoDB.Injections;

public static class DbModule
{
	/// <summary>
	///     A machine that loses its power never closes its connections: without a limit, a call sent to a
	///     primary that vanished waits for the operating system to give up, minutes later.
	/// </summary>
	private static readonly TimeSpan SocketTimeout = TimeSpan.FromSeconds(10);

	public static IServiceCollection AddPersistence(this IServiceCollection services, IConfiguration config)
	{
		MongoMappings.Register();

		var connectionString = config.GetConnectionString("MongoDB") ?? "mongodb://localhost:27017";
		var url = MongoUrl.Create(connectionString);
		var databaseName = !string.IsNullOrWhiteSpace(url.DatabaseName)
			? url.DatabaseName
			: config["Mongo:Database"] ?? "anime-tracker";

		services.AddSingleton<IMongoClient>(_ =>
		{
			var settings = MongoClientSettings.FromUrl(url);
			if (!connectionString.Contains("socketTimeout", StringComparison.OrdinalIgnoreCase)) settings.SocketTimeout = SocketTimeout;
			settings.ClusterConfigurator = builder => builder.Subscribe(new MongoDbActivityEventSubscriber());
			return new MongoClient(settings);
		});

		services.AddSingleton(sp => sp.GetRequiredService<IMongoClient>().GetDatabase(databaseName));
		services.AddSingleton<IDistributedLock, MongoDistributedLock>();

		services.AddSingleton<IAnimeRepository, AnimeRepository>();
		services.AddSingleton<IRefreshRunRepository, RefreshRunRepository>();
		services.AddSingleton<IDubMatchRepository, DubMatchRepository>();
		services.AddSingleton<IDubOverrideRepository, DubOverrideRepository>();
		services.AddSingleton<IStudioFilmographyRepository, StudioFilmographyRepository>();

		return services;
	}
}
