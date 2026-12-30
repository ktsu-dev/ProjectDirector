// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using System.Diagnostics;

using ktsu.ProjectDirector.UITests.Gallery;
using ktsu.Semantics.Paths;

/// <summary>
/// Drives Pull All over two clones that are each one commit behind their remote, one of them with
/// an uncommitted file, which is the case the per-repository Pull button asks about first.
/// </summary>
[TestClass]
public sealed class PullAllTests
{
	private const string Owner = "ktsu-dev";
	private const string Clean = "Clean";
	private const string Dirty = "Dirty";
	private const string PromptButtons = "Uncommitted Changes###Modal_uncommitted_changes/prompt";

	private static readonly TimeSpan PullTimeout = TimeSpan.FromSeconds(60);

	private static string Root { get; } = Path.Combine(Path.GetTempPath(), $"projectdirector-pull-all-{Guid.NewGuid():N}");

	[TestCleanup]
	public void DeleteRepositories()
	{
		if (Directory.Exists(Root))
		{
			Directory.Delete(Root, recursive: true);
		}
	}

	[TestMethod]
	public void PullAll_PullsTheCleanCloneAndAsksAboutTheDirtyOne()
	{
		using GalleryApp app = StartAndPullAll();

		Assert.IsTrue(WaitForPull(Clean), "Pull All did not pull the clean clone.");
		Assert.IsTrue(IsDrawn(app, $"{PromptButtons}/Skip"), "Pull All did not ask about the clone with uncommitted changes.");
		Assert.AreNotEqual(RemoteHead(Dirty), Head(Dirty), "Pull All pulled the clone with uncommitted changes without asking.");
	}

	[TestMethod]
	public void Skip_LeavesTheDirtyCloneWhereItWas()
	{
		using GalleryApp app = StartAndPullAll();
		string before = Head(Dirty);

		app.Harness.Click($"{PromptButtons}/Skip");
		app.Harness.Step(2);
		Assert.IsTrue(WaitForPull(Clean), "Pull All did not pull the clean clone.");

		Assert.IsFalse(IsDrawn(app, $"{PromptButtons}/Skip"), "The prompt stayed open after Skip.");
		Assert.AreEqual(before, Head(Dirty), "Skip pulled the clone with uncommitted changes.");
	}

	[TestMethod]
	public void PullAnyway_PullsTheDirtyClone()
	{
		using GalleryApp app = StartAndPullAll();

		app.Harness.Click($"{PromptButtons}/Pull Anyway");
		app.Harness.Step(2);

		Assert.IsTrue(WaitForPull(Dirty), "Pull Anyway did not pull the clone with uncommitted changes.");
		Assert.IsTrue(File.Exists(Path.Combine(PathOf(Dirty), "untracked.txt")), "Pulling lost the uncommitted file.");
	}

	private static bool IsDrawn(GalleryApp app, string name) => app.Harness.Probe.WasSeenInFrame(name, app.Harness.FrameCount - 1);

	private static bool WaitForPull(string repo) => SpinWait.SpinUntil(() => Head(repo) == RemoteHead(repo), PullTimeout);

	private static GalleryApp StartAndPullAll()
	{
		Seed();
		GalleryApp app = GalleryApp.Start(AppGallery.Display, CreateOptions);
		try
		{
			app.Harness.Step(2);
			app.Harness.Click("Pull All");
			app.Harness.Step(2);
			return app;
		}
		catch
		{
			app.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Makes each repository a clone of its own bare remote, then moves the remote one commit
	/// ahead, so a pull has something to fast-forward to.
	/// </summary>
	private static void Seed()
	{
		foreach (string repo in new[] { Clean, Dirty })
		{
			string remote = RemoteOf(repo);
			string seed = Path.Combine(Root, "seed", repo);
			_ = Directory.CreateDirectory(remote);
			_ = Directory.CreateDirectory(seed);

			Git(remote, "init", "--quiet", "--bare", "--initial-branch=main");
			Git(seed, "init", "--quiet", "--initial-branch=main");
			File.WriteAllText(Path.Combine(seed, "file.txt"), "one\n");
			Commit(seed, "first");
			Git(seed, "push", "--quiet", remote, "main");

			Git(Root, "clone", "--quiet", remote, PathOf(repo));

			File.WriteAllText(Path.Combine(seed, "file.txt"), "two\n");
			Commit(seed, "second");
			Git(seed, "push", "--quiet", remote, "main");
		}

		File.WriteAllText(Path.Combine(PathOf(Dirty), "untracked.txt"), "work in progress\n");
	}

	private static void Commit(string repo, string message)
	{
		Git(repo, "add", "--all");
		Git(repo, "-c", "user.name=ktsu-dev", "-c", "user.email=tests@ktsu.dev", "commit", "--quiet", "--no-gpg-sign", "--message", message);
	}

	private static ProjectDirectorOptions CreateOptions()
	{
		GitHubOwnerName owner = GitHubOwnerName.Create<GitHubOwnerName>(Owner);
		ProjectDirectorOptions options = new()
		{
			DevDirectory = AbsoluteDirectoryPath.Create<AbsoluteDirectoryPath>(Root),
		};

		_ = options.GitHubOwners.Add(owner);
		foreach (string name in new[] { Clean, Dirty })
		{
			GitHubRepository repo = new()
			{
				OwnerName = owner,
				RepoName = GitHubRepoName.Create<GitHubRepoName>(name),
				LocalPath = FullyQualifiedLocalRepoPath.Create<FullyQualifiedLocalRepoPath>(PathOf(name)),
				RemotePath = GitRemotePath.Create<GitRemotePath>($"https://github.com/{Owner}/{name}"),
				MinFetchIntervalSeconds = 0,
			};

			options.Repos[FullName(name)] = repo;
			options.ClonedRepos[repo.LocalPath] = FullName(name);
		}

		return options;
	}

	private static FullyQualifiedGitHubRepoName FullName(string repo) =>
		FullyQualifiedGitHubRepoName.Create<FullyQualifiedGitHubRepoName>($"{Owner}.{repo}");

	private static string PathOf(string repo) => Path.Combine(Root, Owner, repo);

	private static string RemoteOf(string repo) => Path.Combine(Root, "remotes", $"{repo}.git");

	private static string Head(string repo) => Git(PathOf(repo), "rev-parse", "HEAD");

	private static string RemoteHead(string repo) => Git(RemoteOf(repo), "rev-parse", "main");

	private static string Git(string workingDirectory, params string[] arguments)
	{
		ProcessStartInfo start = new("git")
		{
			WorkingDirectory = workingDirectory,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};

		foreach (string argument in arguments)
		{
			start.ArgumentList.Add(argument);
		}

		using Process git = Process.Start(start) ?? throw new InvalidOperationException("git could not be started.");
		string error = git.StandardError.ReadToEnd();
		string output = git.StandardOutput.ReadToEnd();
		git.WaitForExit();
		if (git.ExitCode != 0)
		{
			throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed in {workingDirectory}: {error}");
		}

		return output.Trim();
	}
}
