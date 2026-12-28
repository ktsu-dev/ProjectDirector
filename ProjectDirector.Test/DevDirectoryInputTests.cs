// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.Test;

using System.Collections.Generic;
using System.IO;
using System.Linq;

using ktsu.Semantics.Paths;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests how the Set Dev Directory popup's text becomes a dev directory.
/// </summary>
/// <remarks>
/// The popup passed its text straight to <see cref="AbsoluteDirectoryPath"/>, which throws on a
/// relative, <c>~</c>, padded or quoted path, and that throw escaped the render loop.
/// </remarks>
[TestClass]
public sealed class DevDirectoryInputTests
{
	private static readonly string Home = Path.Join(Path.GetTempPath(), "home");
	private static readonly string Dev = Path.Join(Path.GetTempPath(), "dev");

	private static AbsoluteDirectoryPath Accepted(string input)
	{
		Assert.IsTrue(DevDirectoryInput.TryRead(input, Home, out AbsoluteDirectoryPath? directory, out string? refusal), refusal);
		Assert.IsNull(refusal);
		Assert.IsNotNull(directory);
		return directory;
	}

	private static string Refused(string input)
	{
		Assert.IsFalse(DevDirectoryInput.TryRead(input, Home, out AbsoluteDirectoryPath? directory, out string? refusal));
		Assert.IsNull(directory);
		Assert.IsNotNull(refusal);
		return refusal;
	}

	[TestMethod]
	public void AFullPath_IsAccepted() => Assert.AreEqual(Dev, Accepted(Dev).WeakString);

	/// <summary>Explorer's "Copy as path" wraps the path in double quotes.</summary>
	[TestMethod]
	public void AQuotedPath_IsAcceptedWithoutItsQuotes() => Assert.AreEqual(Dev, Accepted($"\"{Dev}\"").WeakString);

	[TestMethod]
	public void ASingleQuotedPath_IsAcceptedWithoutItsQuotes() => Assert.AreEqual(Dev, Accepted($"'{Dev}'").WeakString);

	[TestMethod]
	public void APaddedPath_IsAcceptedTrimmed() => Assert.AreEqual(Dev, Accepted($"  {Dev} ").WeakString);

	[TestMethod]
	public void APaddedQuotedPath_IsAcceptedTrimmedAndUnquoted() => Assert.AreEqual(Dev, Accepted($" \" {Dev} \" ").WeakString);

	[TestMethod]
	public void AHomeRelativePath_IsExpanded() => Assert.AreEqual(Path.Join(Home, "dev"), Accepted("~/dev").WeakString);

	[TestMethod]
	public void AHomeRelativePathWithABackslash_IsExpanded() => Assert.AreEqual(Path.Join(Home, "dev"), Accepted("~\\dev").WeakString);

	[TestMethod]
	public void TheHomeDirectoryAlone_IsExpanded() => Assert.AreEqual(Home, Accepted("~").WeakString);

	[TestMethod]
	public void ARelativePath_IsRefusedAndSaysWhy() => StringAssert.Contains(Refused("dev"), "not a full path");

	[TestMethod]
	public void ARelativePathInQuotes_IsRefusedAndSaysWhy() => StringAssert.Contains(Refused("\"dev\""), "not a full path");

	[TestMethod]
	public void AnUnmatchedQuote_IsRefusedRatherThanThrowing() => _ = Refused($"\"{Dev}");

	/// <summary>
	/// A path can be fully qualified and still be one the path type refuses. That refusal used to be
	/// the throw that escaped the render loop.
	/// </summary>
	[TestMethod]
	public void AFullPathThePathTypeRefuses_IsRefusedRatherThanThrowing() =>
		StringAssert.Contains(Refused(Dev + "\0x"), "can't be used as the dev directory");

	[TestMethod]
	public void Apply_AUsablePath_SetsItAndLogsNothing()
	{
		List<AbsoluteDirectoryPath> set = [];
		List<string> log = [];

		DevDirectoryInput.Apply($"\"{Dev}\"", Home, set.Add, log.Add);

		Assert.AreEqual(Dev, set.Single().WeakString);
		Assert.IsEmpty(log);
	}

	[TestMethod]
	public void Apply_ARefusedPath_LogsWhyAndSetsNothing()
	{
		List<AbsoluteDirectoryPath> set = [];
		List<string> log = [];

		DevDirectoryInput.Apply("dev", Home, set.Add, log.Add);

		Assert.IsEmpty(set);
		StringAssert.Contains(log.Single(), "not a full path");
	}

	[TestMethod]
	public void Apply_EmptyText_SetsNothingAndLogsNothing()
	{
		List<AbsoluteDirectoryPath> set = [];
		List<string> log = [];

		DevDirectoryInput.Apply("  ", Home, set.Add, log.Add);

		Assert.IsEmpty(set);
		Assert.IsEmpty(log);
	}

	[TestMethod]
	public void EmptyText_ChangesNothingAndSaysNothing()
	{
		foreach (string? input in new[] { null, string.Empty, "   ", "\"\"" })
		{
			Assert.IsFalse(DevDirectoryInput.TryRead(input, Home, out AbsoluteDirectoryPath? directory, out string? refusal));
			Assert.IsNull(directory);
			Assert.IsNull(refusal);
		}
	}
}
