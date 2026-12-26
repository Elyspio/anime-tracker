using System.Linq.Expressions;

namespace AnimeTracker.Abstractions.Interfaces.Adapters;

public interface IHangfireJobAdapter
{
	/// <summary>The id of the job calling this. The same one when a job is handed to another instance.</summary>
	string CurrentJobId { get; }

	/// <summary>Registers or updates a recurring job.</summary>
	Task Schedule(string id, Expression<Func<Task>> methodCall, string cron);

	/// <summary>
	///     Queues a one-off job and returns its id immediately. The target is resolved from the
	///     container when a worker picks it up, so nothing here holds an instance.
	/// </summary>
	string Enqueue<T>(Expression<Func<T, Task>> methodCall) where T : notnull;

	/// <summary>Whether the job is still to be done or being done, by whichever instance.</summary>
	bool IsPending(string id);
}
