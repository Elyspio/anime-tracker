using Elyspio.Utils.Telemetry;
using System.Linq.Expressions;
using AnimeTracker.Abstractions.Interfaces.Adapters;
using Hangfire;
using Hangfire.States;
using Microsoft.Extensions.Logging;

namespace AnimeTracker.Adapters.Hangfire.Adapters;

public class HangfireJobAdapter(ILogger<HangfireJobAdapter> logger) : IHangfireJobAdapter
{
	private static readonly string[] PendingStates =
		[EnqueuedState.StateName, ProcessingState.StateName, ScheduledState.StateName, AwaitingState.StateName];

	public string CurrentJobId => CurrentJobFilter.JobId ?? throw new InvalidOperationException("No job is running here.");

	public Task Schedule(string id, Expression<Func<Task>> methodCall, string cron)
	{
		using var trace = logger.Trace($"{Log.F(id)} {Log.F(cron)}");

		RecurringJob.AddOrUpdate(id, methodCall, cron);

		return Task.CompletedTask;
	}

	public string Enqueue<T>(Expression<Func<T, Task>> methodCall) where T : notnull
	{
		using var trace = logger.Trace($"{Log.F(typeof(T).Name)}");

		return BackgroundJob.Enqueue(methodCall);
	}

	public bool IsPending(string id)
	{
		using var trace = logger.Trace($"{Log.F(id)}");

		using var connection = JobStorage.Current.GetConnection();

		return PendingStates.Contains(connection.GetStateData(id)?.Name);
	}
}
