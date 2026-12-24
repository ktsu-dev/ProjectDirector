// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using System.Diagnostics;

using ktsu.ProjectDirector.UITests.Gallery;
using ktsu.Semantics.Paths;

/// <summary>
/// Drives the compare browser's per-row Give, Take and X buttons, which every row draws alike.
/// </summary>
[TestClass]
public sealed class CompareBrowserTests
{
	private const string Owner = "ktsu-dev";
	private const string Base = "Base";
	private const string Compare = "Compare";

	// Listed in this order, so "second.txt" is a later row than "first.txt": the row an ID clash
	// with the first row swallows.
	private static readonly string[] OnlyInBase = ["first.txt", "second.txt"];

	private static string Root { get; } = Path.Combine(Path.GetTempPath(), $"projectdirector-compare-browser-{Guid.NewGuid():N}");

	[TestCleanup]
	public void DeleteRepositories()
	{
		if (Directory.Exists(Root))
		{
			Directory.Delete(Root, recursive: true);
		}
	}

	[TestMethod]
	public void GivingALaterRow_CopiesThatFile()
	{
		using GalleryApp app = StartComparing();

		app.Harness.Click($"give/{OnlyInBase[1]}");
		app.Harness.Step(2);

		Assert.IsTrue(File.Exists(Path.Combine(PathOf(Compare), OnlyInBase[1])), "Giving the second row did not copy its file.");
		Assert.IsFalse(File.Exists(Path.Combine(PathOf(Compare), OnlyInBase[0])), "Giving the second row copied the first row's file.");
	}

	[TestMethod]
	public void DeletingALaterRow_DeletesThatFile()
	{
		using GalleryApp app = StartComparing();

		app.Harness.Click($"remove/{OnlyInBase[1]}");
		app.Harness.Step(2);

		Assert.IsFalse(File.Exists(Path.Combine(PathOf(Base), OnlyInBase[1])), "Deleting the second row did not delete its file.");
		Assert.IsTrue(File.Exists(Path.Combine(PathOf(Base), OnlyInBase[0])), "Deleting the second row deleted the first row's file.");
	}

	[TestMethod]
	public void GivingARow_TakesItsButtonsAway()
	{
		using GalleryApp app = StartComparing();

		app.Harness.Click($"give/{OnlyInBase[0]}");
		app.Harness.Step(2);

		Assert.IsFalse(IsDrawn(app, $"give/{OnlyInBase[0]}"), "A row that now exists on both sides still offers Give.");
		Assert.IsFalse(IsDrawn(app, $"remove/{OnlyInBase[0]}"), "A row that now exists on both sides still offers X.");
		Assert.IsTrue(IsDrawn(app, $"give/{OnlyInBase[1]}"), "A row nothing was done to lost its Give button.");
	}

	private static bool IsDrawn(GalleryApp app, string name) => app.Harness.Probe.WasSeenInFrame(name, app.Harness.FrameCount - 1);

	private static GalleryApp StartComparing()
	{
		Seed();
		GalleryApp app = GalleryApp.Start(AppGallery.Display, CreateOptions);
		try
		{
			app.Harness.Step(2);
			app.Harness.Click($"repo/{FullName(Base)}");

			GitRepository selected = app.Options.Repos[FullName(Base)];
			Assert.IsTrue(
				SpinWait.SpinUntil(() => !selected.SimilarReposPending, TimeSpan.FromSeconds(60)),
				"Comparing the base repository against its sibling did not finish.");
			app.Harness.Step(2);

			app.Harness.Click($"similar/{FullName(Compare)}");
			app.Harness.Step(2);

			Assert.IsNotNull(app.Harness.Probe.Rect($"give/{OnlyInBase[1]}"), "The compare browser did not offer Give on the second row.");
			return app;
		}
		catch
		{
			app.Dispose();
			throw;
		}
	}

	private static void Seed()
	{
		DeleteRepositoriesAt(Root);
		WriteFile(Base, "shared.txt", "shared\n");
		WriteFile(Compare, "shared.txt", "shared\n");
		foreach (string name in OnlyInBase)
		{
			WriteFile(Base, name, $"{name}\n");
		}

		foreach (string repo in new[] { Base, Compare })
		{
			Git(PathOf(repo), "init", "--quiet", "--initial-branch=main");
			Git(PathOf(repo), "add", "--all");
			Git(PathOf(repo), "-c", "user.name=ktsu-dev", "-c", "user.email=tests@ktsu.dev", "commit", "--quiet", "--no-gpg-sign", "--message", "Initial commit");
		}
	}

	private static void DeleteRepositoriesAt(string root)
	{
		if (Directory.Exists(root))
		{
			Directory.Delete(root, recursive: true);
		}
	}

	private static ProjectDirectorOptions CreateOptions()
	{
		GitHubOwnerName owner = GitHubOwnerName.Create<GitHubOwnerName>(Owner);
		ProjectDirectorOptions options = new()
		{
			DevDirectory = AbsoluteDirectoryPath.Create<AbsoluteDirectoryPath>(Root),
		};

		_ = options.GitHubOwners.Add(owner);
		foreach (string name in new[] { Base, Compare })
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

	private static void WriteFile(string repo, string relativePath, string content)
	{
		string path = Path.Combine(PathOf(repo), relativePath);
		_ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
	}

	private static void Git(string workingDirectory, params string[] arguments)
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
		_ = git.StandardOutput.ReadToEnd();
		git.WaitForExit();
		if (git.ExitCode != 0)
		{
			throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed in {workingDirectory}: {error}");
		}
	}
}
