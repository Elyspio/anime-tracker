using AnimeTracker.Adapters.MongoDB.Technical;
using AnimeTracker.Integration.Tests;
using MongoDB.Driver;
using Testcontainers.MongoDb;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

// One MongoDB for the whole assembly; every test takes a database of its own. One test at a time: the
// scheduler keeps its storage in a static, which two running tests would fight over.
[assembly: AssemblyFixture(typeof(MongoFixture))]
[assembly: Parallelization(Mode = ParallelMode.None)]

namespace AnimeTracker.Integration.Tests;

/// <summary>A real MongoDB replica set in a container. Needs Docker.</summary>
public sealed class MongoFixture : IAsyncLifetime
{
	private readonly MongoDbContainer _container = new MongoDbBuilder("mongo:8.0").WithReplicaSet().Build();

	public async ValueTask InitializeAsync()
	{
		MongoMappings.Register();
		await _container.StartAsync();
	}

	public ValueTask DisposeAsync()
	{
		return _container.DisposeAsync();
	}

	/// <summary>The connection string of an empty database.</summary>
	public string NewDatabase()
	{
		return new MongoUrlBuilder(_container.GetConnectionString())
		{
			DatabaseName = $"test-{Guid.NewGuid():N}",
			AuthenticationSource = "admin"
		}.ToString();
	}

	/// <summary>The same database, behind a proxy that can go silent like a machine that lost its power.</summary>
	public static (FlakyTcpProxy Proxy, string ConnectionString) Through(string connectionString)
	{
		var url = new MongoUrlBuilder(connectionString);
		var proxy = new FlakyTcpProxy(url.Server.Host, url.Server.Port);
		url.Server = new MongoServerAddress("127.0.0.1", proxy.Port);
		url.DirectConnection = true;

		return (proxy, url.ToString());
	}
}
