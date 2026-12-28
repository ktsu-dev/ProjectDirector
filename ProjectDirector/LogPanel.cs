// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;

/// <summary>
/// The rules behind the log panel, pulled out of the drawing so they can be tested without an ImGui
/// context.
/// </summary>
/// <remarks>
/// The log is the application's only error channel. It used to keep 100 lines while every background
/// fetch added at least one, so a failed push was pushed out within a couple of minutes, and the panel
/// scrolled back to the bottom every frame so the failure could not be scrolled back to either.
/// </remarks>
internal static class LogPanel
{
	/// <summary>
	/// The most lines the panel keeps. A single git failure takes five or more.
	/// </summary>
	internal const int DefaultCapacity = 1000;

	/// <summary>
	/// Decides whether the panel should follow new lines to the bottom this frame.
	/// </summary>
	/// <param name="scrollY">The panel's current scroll position.</param>
	/// <param name="scrollMaxY">The panel's largest scroll position.</param>
	/// <returns>
	/// <see langword="true"/> only when the view is already at the bottom, so a user who scrolled up
	/// stays where they left it until they scroll back down.
	/// </returns>
	internal static bool ShouldFollow(float scrollY, float scrollMaxY) => scrollY >= scrollMaxY;

	/// <summary>
	/// Decides whether a fetch is worth a log entry.
	/// </summary>
	/// <param name="result">What git reported.</param>
	/// <param name="userStarted">
	/// <see langword="true"/> for a fetch the user asked for, <see langword="false"/> for the timer.
	/// </param>
	/// <returns>
	/// <see langword="false"/> only for a timer-driven fetch that succeeded and fetched nothing, which
	/// says nothing the user needs and would otherwise flood the panel once a minute per clone.
	/// </returns>
	internal static bool ShouldLogFetch(GitResult result, bool userStarted) =>
		userStarted || !result.Succeeded || result.AllLines.Count > 0;

	/// <summary>
	/// Fetches <c>origin</c> in <paramref name="repoPath"/> and reports it through
	/// <paramref name="log"/> unless <see cref="ShouldLogFetch"/> leaves it out.
	/// </summary>
	/// <param name="repoPath">The working tree to fetch into.</param>
	/// <param name="description">The log line's description, such as <c>Fetching {remote}</c>.</param>
	/// <param name="userStarted">
	/// <see langword="true"/> for a fetch the user asked for, <see langword="false"/> for the timer.
	/// </param>
	/// <param name="log">Receives the description and git's result.</param>
	/// <returns>What git reported, whether or not it was logged.</returns>
	internal static GitResult FetchAndLog(string repoPath, string description, bool userStarted, Action<string, GitResult> log)
	{
		Ensure.NotNull(log);

		GitResult result = GitCli.RunIn(repoPath, "fetch", "origin");
		if (ShouldLogFetch(result, userStarted))
		{
			log(description, result);
		}

		return result;
	}
}

/// <summary>
/// A bounded, thread-safe log that drops its oldest lines once full.
/// </summary>
/// <param name="capacity">The most lines kept.</param>
internal sealed class LogBuffer(int capacity) : IEnumerable<string>
{
	private readonly ConcurrentQueue<string> lines = new();

	/// <summary>
	/// Gets the number of lines held.
	/// </summary>
	internal int Count => lines.Count;

	/// <summary>
	/// Enumerates the lines held, oldest first.
	/// </summary>
	/// <returns>A snapshot enumerator, safe while other threads add lines.</returns>
	public IEnumerator<string> GetEnumerator() => lines.GetEnumerator();

	/// <inheritdoc/>
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

	/// <summary>
	/// Appends <paramref name="line"/>, dropping the oldest lines beyond the capacity.
	/// </summary>
	/// <param name="line">The line to add.</param>
	internal void Add(string line)
	{
		lines.Enqueue(line);
		while (lines.Count > capacity)
		{
			_ = lines.TryDequeue(out _);
		}
	}
}
