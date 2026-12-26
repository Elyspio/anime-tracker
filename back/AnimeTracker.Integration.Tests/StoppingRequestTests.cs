using System.Diagnostics;
using System.Net;
using AnimeTracker.Web.Hosting;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Xunit;

namespace AnimeTracker.Integration.Tests;

public class StoppingRequestTests
{
	[Fact]
	public async Task A_request_that_waits_for_minutes_does_not_hold_the_shutdown()
	{
		var cancellation = TestContext.Current.CancellationToken;
		var waiting = new TaskCompletionSource();
		await using var app = WebApplication.CreateSlimBuilder().Build();
		app.Urls.Add("http://127.0.0.1:0");
		app.UseStoppingRequestTimeout();
		app.MapGet("/slow", async (CancellationToken requestAborted) =>
		{
			waiting.SetResult();
			await Task.Delay(Timeout.Infinite, requestAborted);
		});
		app.MapGet("/short", async (CancellationToken requestAborted) => await Task.Delay(1000, requestAborted));
		await app.StartAsync(cancellation);
		using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

		var slow = client.GetAsync("/slow", cancellation);
		var brief = client.GetAsync("/short", cancellation);
		await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
		await Task.Delay(200, cancellation);

		var elapsed = Stopwatch.StartNew();
		await app.StopAsync(cancellation);

		elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(8));
		(await slow).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
		(await brief).StatusCode.ShouldBe(HttpStatusCode.OK);
	}
}
