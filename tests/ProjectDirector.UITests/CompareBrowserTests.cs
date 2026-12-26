// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using ktsu.ProjectDirector.UITests.Gallery;

/// <summary>
/// Drives the compare browser's per-row Give, Take and X buttons, which every row draws alike.
/// </summary>
[TestClass]
public sealed class CompareBrowserTests
{
	private const string Base = "Base";
	private const string Compare = "Compare";

	// Listed in this order, so "second.txt" is a later row than "first.txt": the row an ID clash
	// with the first row swallows.
	private static readonly string[] OnlyInBase = ["first.txt", "second.txt"];

	private const string OnlyInCompare = "theirs.txt";

	private const string OnlyInBaseDirectory = "docs";

	private static string Root { get; } = Path.Combine(Path.GetTempPath(), $"projectdirector-compare-browser-{Guid.NewGuid():N}");

	[TestCleanup]
	public void Cleanup() => DeleteRepositories();

	private static void DeleteRepositories()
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

	[TestMethod]
	public void TakingARow_CopiesTheFileIntoTheBaseRepository()
	{
		using GalleryApp app = StartComparing();

		app.Harness.Click($"take/{OnlyInCompare}");
		app.Harness.Step(2);

		Assert.IsTrue(File.Exists(Path.Combine(PathOf(Base), OnlyInCompare)), "Taking the row did not copy its file into the base repository.");
		Assert.IsFalse(IsDrawn(app, $"take/{OnlyInCompare}"), "A row that now exists on both sides still offers Take.");
	}

	[TestMethod]
	public void DeletingADirectoryRow_DeletesThatDirectory()
	{
		using GalleryApp app = StartComparing();

		app.Harness.Click($"remove/{OnlyInBaseDirectory}");
		app.Harness.Step(2);

		Assert.IsFalse(Directory.Exists(Path.Combine(PathOf(Base), OnlyInBaseDirectory)), "Deleting the directory row did not delete it.");
		Assert.IsFalse(IsDrawn(app, $"remove/{OnlyInBaseDirectory}"), "A deleted directory is still listed with its X.");
	}

	[TestMethod]
	public void ClickingADirectoryRow_OpensThatDirectory()
	{
		using GalleryApp app = StartComparing();

		app.Harness.Click($"compare-dir/{OnlyInBaseDirectory}");
		app.Harness.Step(2);

		Assert.AreEqual(OnlyInBaseDirectory, app.Options.BrowsePath.WeakString, "Clicking the directory row did not open it.");
		Assert.IsTrue(Directory.Exists(Path.Combine(PathOf(Base), OnlyInBaseDirectory)), "Clicking the directory row deleted it.");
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
		DeleteRepositories();
		WriteFile(Base, "shared.txt", "shared\n");
		WriteFile(Compare, "shared.txt", "shared\n");
		WriteFile(Compare, OnlyInCompare, "compare\n");
		foreach (string name in OnlyInBase)
		{
			WriteFile(Base, name, $"{name}\n");
		}

		foreach (string repo in new[] { Base, Compare })
		{
			GalleryRepositories.Git(PathOf(repo), "init", "--quiet", "--initial-branch=main");
			GalleryRepositories.Git(PathOf(repo), "add", "--all");
			GalleryRepositories.Git(PathOf(repo), "commit", "--quiet", "--no-gpg-sign", "--message", "Initial commit");
		}

		// Empty, because the browser's X deletes a directory only when it holds nothing.
		_ = Directory.CreateDirectory(Path.Combine(PathOf(Base), OnlyInBaseDirectory));
	}

	private static ProjectDirectorOptions CreateOptions() => GalleryRepositories.CreateOptions(Root, [Base, Compare]);

	private static FullyQualifiedGitHubRepoName FullName(string repo) => GalleryRepositories.FullName(repo);

	private static string PathOf(string repo) => Path.Combine(Root, GalleryRepositories.Owner, repo);

	private static void WriteFile(string repo, string relativePath, string content)
	{
		string path = Path.Combine(PathOf(repo), relativePath);
		_ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
	}
}
