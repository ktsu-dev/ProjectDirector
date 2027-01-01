// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.Test;

using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests the launches behind "Open in GHD", "Open in Explorer" and "Explore Dev Directory".
/// </summary>
/// <remarks>
/// They called <see cref="Process.Start(ProcessStartInfo)"/> straight from ImGui callbacks, so a
/// missing GitHub Desktop CLI threw <see cref="Win32Exception"/> out of the render loop, and the
/// path went in unquoted through <see cref="ProcessStartInfo.Arguments"/>.
/// </remarks>
[TestClass]
public sealed class LauncherTests
{
	[TestMethod]
	public void AProgramThatIsNotInstalled_IsReportedToTheLogInsteadOfThrown()
	{
		List<string> log = [];

		bool opened = Launcher.TryOpen("github", "/dev/repo", log.Add, start: _ => throw new Win32Exception(2, "The system cannot find the file specified."));

		Assert.IsFalse(opened);
		Assert.HasCount(1, log);
		Assert.Contains("github", log[0]);
		Assert.Contains("/dev/repo", log[0]);
	}

	[TestMethod]
	public void AProgramThatStarts_IsReportedAsOpenedWithNothingLogged()
	{
		List<string> log = [];

		bool opened = Launcher.TryOpen("explorer", "/dev/repo", log.Add, start: _ => null);

		Assert.IsTrue(opened);
		Assert.IsEmpty(log);
	}

	[TestMethod]
	public void APathWithSpaces_IsPassedAsOneArgument()
	{
		ProcessStartInfo startInfo = Launcher.StartInfo("explorer", @"C:\Users\John Smith\dev");

		Assert.AreEqual(string.Empty, startInfo.Arguments);
		Assert.HasCount(1, startInfo.ArgumentList);
		Assert.AreEqual(@"C:\Users\John Smith\dev", startInfo.ArgumentList[0]);
	}

	/// <summary>
	/// Against the real <see cref="Process.Start(ProcessStartInfo)"/>: a program that exists nowhere
	/// is refused with the exception the button used to let escape, and that now reaches the log.
	/// </summary>
	[TestMethod]
	public void ARealLaunchOfAMissingProgram_DoesNotThrow()
	{
		List<string> log = [];

		bool opened = Launcher.TryOpen("ktsu-no-such-program-4d1f", "/dev/repo", log.Add, start: info =>
		{
			info.UseShellExecute = false;
			return Process.Start(info);
		});

		Assert.IsFalse(opened);
		Assert.HasCount(1, log);
	}
}
