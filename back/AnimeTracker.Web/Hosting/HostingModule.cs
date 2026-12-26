using Elyspio.Utils.Telemetry;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AnimeTracker.Web.Hosting;

/// <summary>
///     Service discovery, HTTP resilience and health endpoints. Telemetry is owned by
///     Elyspio.Utils.Telemetry, wired in Program.cs.
/// </summary>
public static class HostingModule
{
	/// <summary>What the requests still going get once the application is told to stop.</summary>
	private static readonly TimeSpan StoppingRequestTimeout = TimeSpan.FromSeconds(5);

	private const string HealthEndpointPath = "/health";
	private const string AlivenessEndpointPath = "/alive";

	public static WebApplicationBuilder AddHostingDefaults(this WebApplicationBuilder builder)
	{
		builder.Services.AddHealthChecks()
			.AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

		builder.Services.AddServiceDiscovery();

		// Service discovery is a safe default; the standard resilience pipeline is not. Its 30s
		// attempt timeout and automatic retries are wrong for the one outbound client this app
		// has: a Cloudflare challenge takes longer than that to solve, and a retried scrape is
		// extra load on a site that tolerates us. Clients that want resilience opt in.
		builder.Services.ConfigureHttpClientDefaults(http => http.AddServiceDiscovery());

		return builder;
	}

	/// <summary>
	///     Cancels the requests that outlast a stop. A studio waiting out AniList's rate limit can take
	///     minutes, and the server would hold the whole shutdown for it, up to the 30 seconds after which
	///     the pod is killed.
	/// </summary>
	public static WebApplication UseStoppingRequestTimeout(this WebApplication app)
	{
		var expired = new CancellationTokenSource();
		app.Lifetime.ApplicationStopping.Register(() => expired.CancelAfter(StoppingRequestTimeout));

		app.Use(async (context, next) =>
		{
			var clientGone = context.RequestAborted;
			using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(clientGone, expired.Token);
			context.RequestAborted = cancelled.Token;

			try
			{
				await next(context);
			}
			catch (OperationCanceledException) when (expired.IsCancellationRequested && !clientGone.IsCancellationRequested && !context.Response.HasStarted)
			{
				context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
			}
			finally
			{
				context.RequestAborted = clientGone;
			}
		});

		return app;
	}

	public static WebApplication MapDefaultEndpoints(this WebApplication app)
	{
		// Anonymous in every environment: Kubernetes probes them and they reveal nothing beyond
		// whether the process is up.
		app.MapHealthChecks(HealthEndpointPath).AllowAnonymous();

		app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
		{
			Predicate = r => r.Tags.Contains("live")
		}).AllowAnonymous();

		return app;
	}
}
