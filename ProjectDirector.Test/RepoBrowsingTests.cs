// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.Test;

using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;

using ktsu.Semantics.Paths;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests the path handling behind the repo and compare browsers below the top level.
/// </summary>
/// <remarks>
/// Entries used to be combined with the browse path a second time, so opening <c>src</c> looked for
/// <c>src/src/Inner</c>: folders showed as files, navigation stopped at the first level, Give on a
/// file threw on the render thread, and Give on a folder created a stray <c>src/src/...</c> in the
/// other repository. Folders were also recognised by a trailing separator that
/// <see cref="RelativePath"/> strips, so the compare browser called <see cref="File.Copy(string, string)"/>
/// and <see cref="File.Delete(string)"/> on folders.
/// </remarks>
[TestClass]
public sealed class RepoBrowsingTests
{
	private string _workspace = string.Empty;
	private string _repoA = string.Empty;
	private string _repoB = string.Empty;

	[TestInitialize]
	public void CreateRepos()
	{
		_workspace = Path.Join(Path.GetTempPath(), $"ktsu_pd_browse_{Guid.NewGuid():N}");
		_repoA = Path.Join(_workspace, "A");
		_repoB = Path.Join(_workspace, "B");

		_ = Directory.CreateDirectory(Path.Join(_repoA, "src", "Inner"));
		File.WriteAllText(Path.Join(_repoA, "src", "a.cs"), "class A { }\n");
		_ = Directory.CreateDirectory(Path.Join(_repoA, "only"));
		_ = Directory.CreateDirectory(Path.Join(_repoB, "src"));
	}

	[TestCleanup]
	public void DeleteRepos()
	{
		try
		{
			Directory.Delete(_workspace, recursive: true);
		}
		catch (IOException)
		{
			// A leaked temp directory is not worth failing an otherwise passing test over.
		}
	}

	private static RelativePath Entry(string path) => RelativePath.Create<RelativePath>(path);

	[TestMethod]
	public void List_ANestedFolder_ReturnsEntriesRelativeToTheRepoRoot()
	{
		Collection<RelativePath> entries = RepoBrowsing.List(_repoA, "src");

		CollectionAssert.AreEquivalent(
			new[] { Entry(Path.Join("src", "Inner")), Entry(Path.Join("src", "a.cs")) },
			entries.ToArray());
	}

	/// <summary>
	/// Both browsers offer Propagate, Give/Take and X on every row they list, so listing <c>.git</c>
	/// put a repository's object store one click away from being copied over or deleted.
	/// </summary>
	[TestMethod]
	public void List_TheRepoRoot_LeavesOutTheGitDirectory()
	{
		_ = Directory.CreateDirectory(Path.Join(_repoA, ".git", "objects"));

		Collection<RelativePath> entries = RepoBrowsing.List(_repoA, string.Empty);

		CollectionAssert.AreEquivalent(new[] { Entry("only"), Entry("src") }, entries.ToArray());
	}

	/// <summary>
	/// A worktree or a submodule has a <c>.git</c> file rather than a folder, and it names the
	/// repository that holds its history, so it is git's own storage just the same.
	/// </summary>
	[TestMethod]
	public void List_ASubmoduleFolder_LeavesOutItsGitFile()
	{
		File.WriteAllText(Path.Join(_repoA, "src", ".git"), "gitdir: ../.git/modules/src\n");

		Collection<RelativePath> entries = RepoBrowsing.List(_repoA, "src");

		CollectionAssert.AreEquivalent(
			new[] { Entry(Path.Join("src", "Inner")), Entry(Path.Join("src", "a.cs")) },
			entries.ToArray());
	}

	[TestMethod]
	public void List_AFolderTheRepoDoesNotHave_ReturnsNothing()
	{
		Assert.IsEmpty(RepoBrowsing.List(_repoB, "only"));
	}

	[TestMethod]
	public void List_ANameThatIsAFileInTheRepo_ReturnsNothing()
	{
		File.WriteAllText(Path.Join(_repoB, "only"), "#!/bin/sh\n");

		Assert.IsEmpty(RepoBrowsing.List(_repoB, "only"));
	}

	/// <summary>
	/// A folder the compared repository won't let this process read lists as empty, rather than
	/// throwing out of the click handler on the render thread. Goes inconclusive rather than passing
	/// vacuously where a read cannot be denied.
	/// </summary>
	[TestMethod]
	public void List_AFolderThatCannotBeRead_ReturnsNothing()
	{
		if (OperatingSystem.IsWindows())
		{
			Assert.Inconclusive("Denying a directory read on Windows needs an ACL edit rather than a mode change.");
			return;
		}

		string denied = Path.Join(_repoA, "only");
		File.WriteAllText(Path.Join(denied, "secret.txt"), "hidden\n");
		try
		{
			File.SetUnixFileMode(denied, UnixFileMode.None);

			try
			{
				_ = Directory.GetFileSystemEntries(denied);
				Assert.Inconclusive("This process reads a mode-000 directory anyway, most likely because it is root.");
			}
			catch (UnauthorizedAccessException)
			{
				// The mode took effect, so List is about to meet a genuinely unreadable folder.
			}

			Assert.IsEmpty(RepoBrowsing.List(_repoA, "only"));
		}
		finally
		{
			File.SetUnixFileMode(denied, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		}
	}

	/// <summary>
	/// The compare browser merged the two listings with <c>Union</c>, which appends the entries only
	/// the compared repository has after all of the base's, so the rows offering Take sat out of order.
	/// </summary>
	[TestMethod]
	public void Merge_EntriesOnlyTheComparedRepoHas_AreInNameOrder()
	{
		Collection<RelativePath> merged = RepoBrowsing.Merge(
			[Entry("a.txt"), Entry("c.txt")],
			[Entry("b.txt"), Entry("c.txt")]);

		CollectionAssert.AreEqual(new[] { Entry("a.txt"), Entry("b.txt"), Entry("c.txt") }, merged.ToArray());
	}

	[TestMethod]
	public void Merge_TheComparedRepoOnTheirOwn_KeepsFoldersAndFilesEachInNameOrderIgnoringCase()
	{
		_ = Directory.CreateDirectory(Path.Join(_repoB, "src", "Alpha"));
		File.WriteAllText(Path.Join(_repoB, "src", "B.cs"), "class B { }\n");

		Collection<RelativePath> merged = RepoBrowsing.Merge(RepoBrowsing.List(_repoA, "src"), RepoBrowsing.List(_repoB, "src"));
		RelativePath[] directories = [.. merged.Where(entry => RepoBrowsing.IsDirectory(entry, _repoA, _repoB))];
		RelativePath[] files = [.. merged.Except(directories)];

		CollectionAssert.AreEqual(new[] { Entry(Path.Join("src", "Alpha")), Entry(Path.Join("src", "Inner")) }, directories);
		CollectionAssert.AreEqual(new[] { Entry(Path.Join("src", "a.cs")), Entry(Path.Join("src", "B.cs")) }, files);
	}

	[TestMethod]
	public void IsDirectory_ANestedFolder_IsAFolder()
	{
		Collection<RelativePath> entries = RepoBrowsing.List(_repoA, "src");

		RelativePath[] directories = [.. entries.Where(entry => RepoBrowsing.IsDirectory(entry, _repoA, _repoB))];

		CollectionAssert.AreEqual(new[] { Entry(Path.Join("src", "Inner")) }, directories);
	}

	[TestMethod]
	public void IsDirectory_AFolderInOnlyOneRepo_IsAFolder()
	{
		Assert.IsTrue(RepoBrowsing.IsDirectory(Entry("only"), _repoB, _repoA));
	}

	[TestMethod]
	public void Navigating_IntoANestedFolder_ListsItsContents()
	{
		File.WriteAllText(Path.Join(_repoA, "src", "Inner", "b.cs"), "class B { }\n");
		RelativePath inner = Entry(Path.Join("src", "Inner"));

		Collection<RelativePath> entries = RepoBrowsing.List(_repoA, inner.WeakString);

		CollectionAssert.AreEqual(new[] { Entry(Path.Join("src", "Inner", "b.cs")) }, entries.ToArray());
	}

	[TestMethod]
	public void Copy_ANestedFile_LandsAtTheSamePathInTheOtherRepo()
	{
		string? failure = RepoBrowsing.Copy(Entry(Path.Join("src", "a.cs")), _repoA, _repoB);

		Assert.IsNull(failure);
		Assert.IsTrue(File.Exists(Path.Join(_repoB, "src", "a.cs")));
		Assert.IsFalse(Directory.Exists(Path.Join(_repoB, "src", "src")));
	}

	[TestMethod]
	public void Copy_ANestedFolder_CreatesItWithoutAStrayParent()
	{
		string? failure = RepoBrowsing.Copy(Entry(Path.Join("src", "Inner")), _repoA, _repoB);

		Assert.IsNull(failure);
		Assert.IsTrue(Directory.Exists(Path.Join(_repoB, "src", "Inner")));
		Assert.IsFalse(Directory.Exists(Path.Join(_repoB, "src", "src")));
	}

	[TestMethod]
	public void Copy_AFolderInOnlyOneRepo_CreatesTheFolderRatherThanThrowing()
	{
		string? failure = RepoBrowsing.Copy(Entry("only"), _repoA, _repoB);

		Assert.IsNull(failure);
		Assert.IsTrue(Directory.Exists(Path.Join(_repoB, "only")));
	}

	[TestMethod]
	public void Copy_AFolderWithContents_CopiesEveryFileAndSubfolder()
	{
		_ = Directory.CreateDirectory(Path.Join(_repoA, "docs", "guides", "empty"));
		File.WriteAllText(Path.Join(_repoA, "docs", "index.md"), "# Index\n");
		File.WriteAllText(Path.Join(_repoA, "docs", "guides", "start.md"), "# Start\n");

		string? failure = RepoBrowsing.Copy(Entry("docs"), _repoA, _repoB);

		Assert.IsNull(failure);
		Assert.AreEqual("# Index\n", File.ReadAllText(Path.Join(_repoB, "docs", "index.md")));
		Assert.AreEqual("# Start\n", File.ReadAllText(Path.Join(_repoB, "docs", "guides", "start.md")));
		Assert.IsTrue(Directory.Exists(Path.Join(_repoB, "docs", "guides", "empty")));
	}

	[TestMethod]
	public void Copy_AFolderHoldingGitStorage_LeavesItBehind()
	{
		_ = Directory.CreateDirectory(Path.Join(_repoA, "vendor", "lib", ".git"));
		File.WriteAllText(Path.Join(_repoA, "vendor", "lib", ".git", "HEAD"), "ref: refs/heads/main\n");
		File.WriteAllText(Path.Join(_repoA, "vendor", "sub.git.md"), "kept\n");
		_ = Directory.CreateDirectory(Path.Join(_repoA, "vendor", "module"));
		File.WriteAllText(Path.Join(_repoA, "vendor", "module", ".git"), "gitdir: ../../.git/modules/module\n");
		File.WriteAllText(Path.Join(_repoA, "vendor", "module", "code.cs"), "class C { }\n");

		string? failure = RepoBrowsing.Copy(Entry("vendor"), _repoA, _repoB);

		Assert.IsNull(failure);
		Assert.IsFalse(Directory.Exists(Path.Join(_repoB, "vendor", "lib", ".git")));
		Assert.IsFalse(File.Exists(Path.Join(_repoB, "vendor", "module", ".git")));
		Assert.IsTrue(File.Exists(Path.Join(_repoB, "vendor", "module", "code.cs")));
		Assert.IsTrue(File.Exists(Path.Join(_repoB, "vendor", "sub.git.md")));
	}

	[TestMethod]
	public void Copy_AFolderWithALinkToItsParent_CopiesTheLinkRatherThanFollowingIt()
	{
		if (OperatingSystem.IsWindows())
		{
			Assert.Inconclusive("Creating a symbolic link needs Developer Mode or elevation on Windows.");
		}

		_ = Directory.CreateDirectory(Path.Join(_repoA, "loop"));
		File.WriteAllText(Path.Join(_repoA, "loop", "a.txt"), "a\n");
		_ = Directory.CreateSymbolicLink(Path.Join(_repoA, "loop", "back"), "..");

		string? failure = RepoBrowsing.Copy(Entry("loop"), _repoA, _repoB);

		Assert.IsNull(failure);
		Assert.IsTrue(File.Exists(Path.Join(_repoB, "loop", "a.txt")));
		Assert.AreEqual("..", new DirectoryInfo(Path.Join(_repoB, "loop", "back")).LinkTarget);
	}

	[TestMethod]
	public void Copy_AFolderOverAFileThatIsAlreadyThere_ReportsTheFailureAndKeepsTheFile()
	{
		_ = Directory.CreateDirectory(Path.Join(_repoA, "docs"));
		File.WriteAllText(Path.Join(_repoA, "docs", "index.md"), "theirs\n");
		_ = Directory.CreateDirectory(Path.Join(_repoB, "docs"));
		File.WriteAllText(Path.Join(_repoB, "docs", "index.md"), "ours\n");

		string? failure = RepoBrowsing.Copy(Entry("docs"), _repoA, _repoB);

		Assert.IsNotNull(failure);
		Assert.AreEqual("ours\n", File.ReadAllText(Path.Join(_repoB, "docs", "index.md")));
	}

	[TestMethod]
	public void Copy_ASourceThatIsGone_ReportsTheFailureRatherThanThrowing()
	{
		string? failure = RepoBrowsing.Copy(Entry(Path.Join("src", "missing.cs")), _repoA, _repoB);

		Assert.IsNotNull(failure);
	}

	[TestMethod]
	public void List_NamesWithAngleBracketsOrAPipe_AreListedWithTheRest()
	{
		// Windows file systems cannot hold these names; Linux and macOS can.
		if (OperatingSystem.IsWindows())
		{
			Assert.Inconclusive("Windows file systems cannot hold a file name containing '<', '>' or '|'.");
			return;
		}

		// The semantic path types used to refuse these names, and the throw escaped List. The
		// constructor lists the saved BaseRepo, so every launch crashed until the settings file
		// was edited by hand (#540).
		File.WriteAllText(Path.Join(_repoA, "notes <draft>.md"), "draft\n");
		File.WriteAllText(Path.Join(_repoA, "a|b.txt"), "pipe\n");

		Collection<RelativePath> entries = RepoBrowsing.List(_repoA, string.Empty);

		Assert.AreEqual("a|b.txt, notes <draft>.md, only, src", string.Join(", ", entries));
	}

	[TestMethod]
	public void Delete_AFolder_RemovesItRatherThanThrowing()
	{
		string? failure = RepoBrowsing.Delete(Entry("only"), _repoA);

		Assert.IsNull(failure);
		Assert.IsFalse(Directory.Exists(Path.Join(_repoA, "only")));
	}

	[TestMethod]
	public void Delete_ANestedFile_RemovesOnlyThatFile()
	{
		string? failure = RepoBrowsing.Delete(Entry(Path.Join("src", "a.cs")), _repoA);

		Assert.IsNull(failure);
		Assert.IsFalse(File.Exists(Path.Join(_repoA, "src", "a.cs")));
		Assert.IsTrue(Directory.Exists(Path.Join(_repoA, "src", "Inner")));
	}

	[TestMethod]
	public void Delete_AFolderWithContents_ReportsTheFailureAndKeepsIt()
	{
		string? failure = RepoBrowsing.Delete(Entry("src"), _repoA);

		Assert.IsNotNull(failure);
		Assert.IsTrue(File.Exists(Path.Join(_repoA, "src", "a.cs")));
	}
}
