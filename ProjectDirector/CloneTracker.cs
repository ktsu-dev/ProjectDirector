// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Tracks the clones running in the background and hands their completion back to the render thread.
/// </summary>
/// <remarks>
/// A clone finishes on a worker thread, and refreshing the page from there mutated
/// <see cref="ProjectDirectorOptions.ClonedRepos"/>, <see cref="ProjectDirectorOptions.Repos"/> and the
/// repo browser while the render thread was enumerating them. So a finished clone only records that a
/// refresh is wanted, and the tick that runs on the render thread takes the request and refreshes.
/// The same record of what is in flight keeps a second click from starting another clone into the
/// folder the first one is still writing. The request carries the folders that finished, because the
/// repository selected when the refresh runs is often not the one that was cloned.
/// </remarks>
internal sealed class CloneTracker
{
	private readonly HashSet<FullyQualifiedLocalRepoPath> inFlight = [];
	private readonly List<FullyQualifiedLocalRepoPath> completed = [];
	private readonly Lock gate = new();

	/// <summary>
	/// Records a clone into <paramref name="localPath"/> as started, unless one already is.
	/// </summary>
	/// <param name="localPath">The folder being cloned into.</param>
	/// <returns><see langword="true"/> if the caller should start the clone.</returns>
	internal bool TryStart(FullyQualifiedLocalRepoPath localPath)
	{
		lock (gate)
		{
			return inFlight.Add(localPath);
		}
	}

	/// <summary>
	/// Gets a value indicating whether a clone into <paramref name="localPath"/> is running.
	/// </summary>
	/// <param name="localPath">The folder to ask about.</param>
	/// <returns><see langword="true"/> while the clone runs.</returns>
	internal bool IsInFlight(FullyQualifiedLocalRepoPath localPath)
	{
		lock (gate)
		{
			return inFlight.Contains(localPath);
		}
	}

	/// <summary>
	/// Records a clone as finished, whether or not it succeeded, and asks for a refresh of its folder.
	/// Safe to call from any thread.
	/// </summary>
	/// <param name="localPath">The folder that was cloned into.</param>
	internal void Complete(FullyQualifiedLocalRepoPath localPath)
	{
		lock (gate)
		{
			_ = inFlight.Remove(localPath);
			if (!completed.Contains(localPath))
			{
				completed.Add(localPath);
			}
		}
	}

	/// <summary>
	/// Runs <paramref name="clone"/> on the thread pool, unless a clone into <paramref name="localPath"/>
	/// is already running.
	/// </summary>
	/// <param name="localPath">The folder being cloned into.</param>
	/// <param name="clone">The clone itself. It must not touch UI state.</param>
	/// <param name="run">The running clone, or a completed task if the clone was refused.</param>
	/// <returns><see langword="true"/> if the clone was started.</returns>
	/// <remarks>
	/// The clone is recorded as complete however it ends, so a clone that throws can be retried.
	/// </remarks>
	internal bool TryRun(FullyQualifiedLocalRepoPath localPath, Action clone, out Task run)
	{
		if (!TryStart(localPath))
		{
			run = Task.CompletedTask;
			return false;
		}

		run = Task.Run(() =>
		{
			try
			{
				clone();
			}
			finally
			{
				Complete(localPath);
			}
		});

		return true;
	}

	/// <summary>
	/// Calls <paramref name="refresh"/> with the folders whose clones completed since the last call,
	/// if there are any. Call from the render thread.
	/// </summary>
	/// <param name="refresh">Refreshes what the completed clones affect.</param>
	internal void RefreshIfRequested(Action<IReadOnlyList<FullyQualifiedLocalRepoPath>> refresh)
	{
		Ensure.NotNull(refresh);

		IReadOnlyList<FullyQualifiedLocalRepoPath> done = TakeCompleted();
		if (done.Count > 0)
		{
			refresh(done);
		}
	}

	/// <summary>
	/// Takes the folders whose clones completed since the last call. Call from the render thread.
	/// </summary>
	/// <returns>Each completed folder once, in the order its clone finished; empty if none did.</returns>
	internal IReadOnlyList<FullyQualifiedLocalRepoPath> TakeCompleted()
	{
		lock (gate)
		{
			FullyQualifiedLocalRepoPath[] done = [.. completed];
			completed.Clear();
			return done;
		}
	}

	/// <summary>
	/// Takes the pending refresh request, if any. Call from the render thread.
	/// </summary>
	/// <returns><see langword="true"/> once for each run of completions since the last call.</returns>
	internal bool TakeRefreshRequest() => TakeCompleted().Count > 0;
}
