using System.Collections.Concurrent;
using AnimeTracker.Abstractions.Interfaces.Adapters;
using NSubstitute;

namespace AnimeTracker.Core.Tests;

/// <summary>A lock substitute that does exclude, within the process. What it is across instances is tested against MongoDB.</summary>
internal static class LocalLock
{
	public static IDistributedLock Create()
	{
		var gates = new ConcurrentDictionary<string, SemaphoreSlim>();
		var distributedLock = Substitute.For<IDistributedLock>();

		distributedLock.Acquire(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(async call =>
		{
			var gate = gates.GetOrAdd(call.Arg<string>(), _ => new SemaphoreSlim(1, 1));
			await gate.WaitAsync(call.Arg<CancellationToken>());

			var held = Substitute.For<IAsyncDisposable>();
			held.DisposeAsync().Returns(_ =>
			{
				gate.Release();
				return ValueTask.CompletedTask;
			});

			return held;
		});

		return distributedLock;
	}
}
