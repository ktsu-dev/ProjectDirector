// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System.ComponentModel;
using System.Diagnostics;

/// <summary>
/// Opens a folder in another program from a button or menu item, without letting a missing program
/// throw out of the render loop.
/// </summary>
/// <remarks>
/// GitHub Desktop is optional, and when its <c>github</c> command is not installed
/// <see cref="Process.Start(ProcessStartInfo)"/> throws <see cref="Win32Exception"/>. The launches
/// ran straight from ImGui callbacks, so that throw took the application down. The path also went
/// in through <see cref="ProcessStartInfo.Arguments"/> unquoted, so a folder with a space in its name
/// arrived as two arguments; <see cref="ProcessStartInfo.ArgumentList"/> keeps it as one.
/// </remarks>
internal static class Launcher
{
	/// <summary>
	/// Builds the start information for opening <paramref name="path"/> in <paramref name="program"/>.
	/// </summary>
	/// <param name="program">The program to run, resolved by the shell, so a <c>.cmd</c> or <c>.bat</c> shim on PATH is found.</param>
	/// <param name="path">The folder to open, passed as a single argument.</param>
	/// <param name="hideWindow">Whether to hide the program's own window, for a command-line shim such as GitHub Desktop's that opens a GUI of its own.</param>
	/// <returns>The start information.</returns>
	internal static ProcessStartInfo StartInfo(string program, string path, bool hideWindow = false)
	{
		ProcessStartInfo startInfo = new()
		{
			FileName = program,
			UseShellExecute = true,
			Verb = "open",
			WindowStyle = hideWindow ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
		};
		startInfo.ArgumentList.Add(path);
		return startInfo;
	}

	/// <summary>
	/// Opens <paramref name="path"/> in <paramref name="program"/>, reporting a failure to the log rather than throwing.
	/// </summary>
	/// <param name="program">The program to run.</param>
	/// <param name="path">The folder to open.</param>
	/// <param name="log">Where a failure is reported.</param>
	/// <param name="hideWindow">Whether to hide the program's own window; see <see cref="StartInfo"/>.</param>
	/// <param name="start">Starts the process; <see cref="Process.Start(ProcessStartInfo)"/> unless a test supplies another.</param>
	/// <returns><see langword="true"/> when the program was started.</returns>
	internal static bool TryOpen(string program, string path, Action<string> log, bool hideWindow = false, Func<ProcessStartInfo, Process?>? start = null)
	{
		Ensure.NotNull(log);

		try
		{
			using Process? process = (start ?? Process.Start)(StartInfo(program, path, hideWindow));
			return true;
		}
		catch (Exception failure) when (failure is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
		{
			// Win32Exception: the program is not installed or not on PATH. InvalidOperationException
			// and PlatformNotSupportedException: this platform cannot start it the way it was asked.
			log($"Could not open {path} in {program}: {failure.Message}");
			return false;
		}
	}
}
