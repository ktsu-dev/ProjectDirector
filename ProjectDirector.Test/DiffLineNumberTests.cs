// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.Test;

using DiffPlex;
using DiffPlex.Model;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests the line numbers the side-by-side diff shows beside each line.
/// </summary>
/// <remarks>
/// The view printed DiffPlex's 0-based piece index as it was, so the first line of a file was
/// labelled <c>0</c> and every hunk sat one line above where an editor or <c>git diff</c> put it.
/// </remarks>
[TestClass]
public sealed class DiffLineNumberTests
{
	[TestMethod]
	public void TheFirstLineOfAFile_IsNumberedOne()
	{
		Assert.AreEqual("1", ProjectDirector.DiffLineNumber(0));
	}

	[TestMethod]
	public void AFillerRow_HasNoNumber()
	{
		Assert.IsNull(ProjectDirector.DiffLineNumber(-1));
	}

	/// <summary>
	/// A change on line 3 is reported by <c>git diff</c> as <c>@@ -3 +3 @@</c>, so the view must label
	/// it 3 when given the block's start index, as the view's callers pass it.
	/// </summary>
	[TestMethod]
	public void AChangedLine_IsNumberedAsGitDiffNumbersIt()
	{
		DiffResult diff = Differ.Instance.CreateLineDiffs("one\ntwo\nthree\nfour\n", "one\ntwo\nTHREE\nfour\n", ignoreWhitespace: false);
		DiffBlock block = diff.DiffBlocks[0];

		Assert.AreEqual("3", ProjectDirector.DiffLineNumber(block.DeleteStartA));
		Assert.AreEqual("3", ProjectDirector.DiffLineNumber(block.InsertStartB));
	}
}
