using Hangfire.Server;

namespace AnimeTracker.Adapters.Hangfire.Adapters;

/// <summary>Remembers which job the current worker runs, so that nothing outside this project needs a Hangfire type to know it.</summary>
internal sealed class CurrentJobFilter : IServerFilter
{
	private static readonly AsyncLocal<string?> Current = new();

	public static string? JobId => Current.Value;

	public void OnPerforming(PerformingContext context)
	{
		Current.Value = context.BackgroundJob.Id;
	}

	public void OnPerformed(PerformedContext context)
	{
		Current.Value = null;
	}
}
