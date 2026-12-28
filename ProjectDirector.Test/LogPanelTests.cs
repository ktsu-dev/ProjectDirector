// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.Test;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Covers the log panel's rules: when it follows new lines, which fetches it records, and how much it keeps.
/// </summary>
/// <remarks>
/// The panel used to scroll to the bottom every frame and keep 100 lines while every background fetch
/// added one, so a failed push could neither be scrolled back to nor survive a couple of minutes.
/// </remarks>
[TestClass]
public sealed class LogPanelTests
{
	private static readonly GitResult CleanFetch = new(0, string.Empty, string.Empty);
	private static readonly GitResult UpdatingFetch = new(0, string.Empty, "From github.com:o/r\n   abc..def  main -> origin/main\n");
	private static readonly GitResult FailedFetch = new(128, string.Empty, "fatal: could not read from remote repository\n");

	[TestMethod]
	public void FollowsNewLinesAtTheBottom() => Assert.IsTrue(LogPanel.ShouldFollow(240f, 240f));

	[TestMethod]
	public void StaysPutOnceScrolledUp() => Assert.IsFalse(LogPanel.ShouldFollow(100f, 240f));

	[TestMethod]
	public void FollowsWhenNothingOverflows() => Assert.IsTrue(LogPanel.ShouldFollow(0f, 0f));

	[TestMethod]
	public void LeavesOutATimerFetchThatFetchedNothing() => Assert.IsFalse(LogPanel.ShouldLogFetch(CleanFetch, userStarted: false));

	[TestMethod]
	public void RecordsATimerFetchThatUpdatedRefs() => Assert.IsTrue(LogPanel.ShouldLogFetch(UpdatingFetch, userStarted: false));

	[TestMethod]
	public void RecordsATimerFetchThatFailed() => Assert.IsTrue(LogPanel.ShouldLogFetch(FailedFetch, userStarted: false));

	[TestMethod]
	public void RecordsEveryFetchTheUserStarted() => Assert.IsTrue(LogPanel.ShouldLogFetch(CleanFetch, userStarted: true));

	[TestMethod]
	public void DropsTheOldestLinesOnceFull()
	{
		LogBuffer log = new(3);
		foreach (string line in (string[])["a", "b", "c", "d", "e"])
		{
			log.Add(line);
		}

		Assert.AreEqual("c,d,e", string.Join(',', log));
	}

	/// <summary>
	/// The issue's acceptance scenario: forty idle clones fetched once a minute for five minutes.
	/// </summary>
	[TestMethod]
	public void APushFailureOutlastsFiveMinutesOfIdleAutoFetch()
	{
		LogBuffer log = new(LogPanel.DefaultCapacity);
		const string failure = "[t] Pushing https://github.com/o/r failed";
		log.Add(failure);
		for (int line = 0; line < 5; line++)
		{
			log.Add($"    ! [rejected] main -> main (non-fast-forward) {line}");
		}

		for (int sweep = 0; sweep < 5; sweep++)
		{
			for (int repo = 0; repo < 40; repo++)
			{
				if (LogPanel.ShouldLogFetch(CleanFetch, userStarted: false))
				{
					log.Add($"[t] Fetching https://github.com/o/repo{repo}");
				}
			}
		}

		Assert.AreEqual(failure, log.First());
	}

	/// <summary>
	/// Even with every fetch logging, the buffer is large enough for a five-minute sweep of forty clones.
	/// </summary>
	[TestMethod]
	public void CapacityHoldsFiveMinutesOfFortyLoggedFetches()
	{
		LogBuffer log = new(LogPanel.DefaultCapacity);
		const string failure = "[t] Pushing https://github.com/o/r failed";
		log.Add(failure);
		for (int fetch = 0; fetch < 5 * 40; fetch++)
		{
			log.Add($"[t] Fetching https://github.com/o/repo{fetch}");
		}

		Assert.AreEqual(failure, log.First());
	}

	[TestMethod]
	public void FetchAndLog_LeavesOutATimerFetchThatFetchedNothing()
	{
		(string origin, string clone) = CreateCloneOfOrigin();
		try
		{
			List<string> logged = [];
			GitResult result = LogPanel.FetchAndLog(clone, "Fetching origin", userStarted: false, (description, _) => logged.Add(description));

			Assert.IsTrue(result.Succeeded, result.FailureText);
			Assert.IsEmpty(logged);
		}
		finally
		{
			TryDeleteDirectory(origin);
			TryDeleteDirectory(clone);
		}
	}

	[TestMethod]
	public void FetchAndLog_RecordsATimerFetchThatBroughtNewCommits()
	{
		(string origin, string clone) = CreateCloneOfOrigin();
		try
		{
			Commit(origin, "second.txt", "Second commit");
			List<string> logged = [];
			_ = LogPanel.FetchAndLog(clone, "Fetching origin", userStarted: false, (description, _) => logged.Add(description));

			Assert.AreEqual("Fetching origin", logged.Single());
		}
		finally
		{
			TryDeleteDirectory(origin);
			TryDeleteDirectory(clone);
		}
	}

	[TestMethod]
	public void FetchAndLog_RecordsAFetchTheUserStartedEvenWhenNothingChanged()
	{
		(string origin, string clone) = CreateCloneOfOrigin();
		try
		{
			List<string> logged = [];
			_ = LogPanel.FetchAndLog(clone, "Fetching origin", userStarted: true, (description, _) => logged.Add(description));

			Assert.AreEqual("Fetching origin", logged.Single());
		}
		finally
		{
			TryDeleteDirectory(origin);
			TryDeleteDirectory(clone);
		}
	}

	[TestMethod]
	public void FetchAndLog_RecordsATimerFetchThatFailed()
	{
		(string origin, string clone) = CreateCloneOfOrigin();
		try
		{
			TryDeleteDirectory(origin);
			List<GitResult> logged = [];
			_ = LogPanel.FetchAndLog(clone, "Fetching origin", userStarted: false, (_, result) => logged.Add(result));

			Assert.IsFalse(logged.Single().Succeeded);
		}
		finally
		{
			TryDeleteDirectory(clone);
		}
	}

	private static (string Origin, string Clone) CreateCloneOfOrigin()
	{
		string origin = Path.Combine(Path.GetTempPath(), $"ktsu_pd_log_{Guid.NewGuid():N}");
		string clone = origin + "_clone";
		_ = Directory.CreateDirectory(origin);
		Assert.IsTrue(GitCli.Run("init", origin).Succeeded, "git init failed.");
		Assert.IsTrue(GitCli.RunIn(origin, "config", "user.name", "ProjectDirector").Succeeded);
		Assert.IsTrue(GitCli.RunIn(origin, "config", "user.email", "ProjectDirector@ktsu.dev").Succeeded);
		Commit(origin, "first.txt", "First commit");

		GitResult cloned = GitCli.Run("clone", origin, clone);
		Assert.IsTrue(cloned.Succeeded, $"git clone failed: {cloned.FailureText}");
		return (origin, clone);
	}

	private static void Commit(string root, string fileName, string message)
	{
		File.WriteAllText(Path.Join(root, fileName), message + "\n");
		Assert.IsTrue(GitCli.RunIn(root, "add", "--all").Succeeded, "git add failed.");
		GitResult committed = GitCli.RunIn(root, "commit", "-m", message);
		Assert.IsTrue(committed.Succeeded, $"git commit failed: {committed.FailureText}");
	}

	private static void TryDeleteDirectory(string path)
	{
		if (!Directory.Exists(path))
		{
			return;
		}

		// git marks its object files read-only, which Directory.Delete refuses on Windows.
		foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
		{
			File.SetAttributes(file, FileAttributes.Normal);
		}

		Directory.Delete(path, recursive: true);
	}
}
