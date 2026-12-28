// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using ktsu.ProjectDirector.UITests.Gallery;
using ktsu.Semantics.Paths;

/// <summary>
/// A clone deleted or moved outside the app, which the background fetch used to run git against
/// about once a minute for good.
/// </summary>
[TestClass]
public sealed class MissingCloneTests
{
	private const string Owner = "ktsu-dev";

	[TestMethod]
	public void TheBackgroundFetch_ForgetsACloneWhoseFolderIsGone()
	{
		string root = Path.Combine(Path.GetTempPath(), $"projectdirector-missing-clone-{Guid.NewGuid():N}");
		string kept = Path.Combine(root, Owner, "Kept");
		_ = Directory.CreateDirectory(kept);

		try
		{
			using GalleryApp app = GalleryApp.Start(AppGallery.Display, () => CreateOptions(root));

			// The tick runs the background fetch every frame, which checks the folders first.
			app.Harness.Step(2);

			Assert.AreEqual(FullName("Kept"), app.Options.ClonedRepos.Values.Single(), "Only the clone whose folder is still there should stay recorded.");
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	private static FullyQualifiedGitHubRepoName FullName(string name) =>
		FullyQualifiedGitHubRepoName.Create<FullyQualifiedGitHubRepoName>($"{Owner}.{name}");

	private static ProjectDirectorOptions CreateOptions(string root)
	{
		GitHubOwnerName owner = GitHubOwnerName.Create<GitHubOwnerName>(Owner);
		ProjectDirectorOptions options = new()
		{
			DevDirectory = AbsoluteDirectoryPath.Create<AbsoluteDirectoryPath>(root),
		};

		_ = options.GitHubOwners.Add(owner);
		foreach (string name in new[] { "Kept", "Deleted" })
		{
			GitHubRepository repo = new()
			{
				OwnerName = owner,
				RepoName = GitHubRepoName.Create<GitHubRepoName>(name),
				LocalPath = FullyQualifiedLocalRepoPath.Create<FullyQualifiedLocalRepoPath>(Path.Combine(root, Owner, name)),
				RemotePath = GitRemotePath.Create<GitRemotePath>($"https://github.com/{Owner}/{name}"),

				// Never due a fetch, so no git process is started against the folder that is there.
				MinFetchIntervalSeconds = 0,
			};

			options.Repos[FullName(name)] = repo;
			options.ClonedRepos[repo.LocalPath] = FullName(name);
		}

		return options;
	}
}
