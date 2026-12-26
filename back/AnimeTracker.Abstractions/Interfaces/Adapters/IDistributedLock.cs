namespace AnimeTracker.Abstractions.Interfaces.Adapters;

/// <summary>
///     Named mutual exclusion shared by every instance of the application. A lock expires unless its
///     holder keeps renewing it, so an instance that dies holding one only delays the others by seconds.
///     It is a courtesy to the sources and a guard against duplicates, not a fence: nothing tells a
///     holder cut off from the store that its lock has expired.
/// </summary>
public interface IDistributedLock
{
	/// <summary>
	///     Waits for the lock, however long it takes; disposing the result releases it. With a
	///     <paramref name="cooldown" />, nobody gets it again until that long after the release.
	/// </summary>
	Task<IAsyncDisposable> Acquire(string name, TimeSpan cooldown = default, CancellationToken cancellationToken = default);
}
