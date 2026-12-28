// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;

using DiffPlex.Model;

/// <summary>
/// Builds and writes the file that taking one diff block produces.
/// </summary>
/// <remarks>
/// DiffPlex hands back lines with their terminators stripped, and the file was read as text, which
/// drops any byte order mark. Rebuilding the file from those pieces with
/// <see cref="Environment.NewLine"/> and a plain <see cref="File.WriteAllText(string, string?)"/>
/// therefore rewrote every line ending and lost the BOM, turning a one-line take into a whole-file
/// change. The destination's own line ending and encoding are read back from disk here instead, so
/// only the taken lines differ.
/// </remarks>
internal static class DiffTake
{
	/// <summary>
	/// Builds the lines of the right-hand file after the left-hand side of <paramref name="block"/> is taken into it.
	/// </summary>
	/// <param name="diff">The diff of the left-hand file (old) against the right-hand file (new).</param>
	/// <param name="block">The block to take.</param>
	/// <returns>The right-hand file's lines with the block replaced by the left-hand lines.</returns>
	internal static Collection<string> TakeOldIntoNew(DiffResult diff, DiffBlock block)
	{
		Ensure.NotNull(diff);
		Ensure.NotNull(block);

		return
		[
			.. diff.PiecesNew.Take(block.InsertStartB),
			.. diff.PiecesOld.Skip(block.DeleteStartA).Take(block.DeleteCountA),
			.. diff.PiecesNew.Skip(block.InsertStartB + block.InsertCountB),
		];
	}

	/// <summary>
	/// Builds the lines of the left-hand file after the right-hand side of <paramref name="block"/> is taken into it.
	/// </summary>
	/// <param name="diff">The diff of the left-hand file (old) against the right-hand file (new).</param>
	/// <param name="block">The block to take.</param>
	/// <returns>The left-hand file's lines with the block replaced by the right-hand lines.</returns>
	internal static Collection<string> TakeNewIntoOld(DiffResult diff, DiffBlock block)
	{
		Ensure.NotNull(diff);
		Ensure.NotNull(block);

		return
		[
			.. diff.PiecesOld.Take(block.DeleteStartA),
			.. diff.PiecesNew.Skip(block.InsertStartB).Take(block.InsertCountB),
			.. diff.PiecesOld.Skip(block.DeleteStartA + block.DeleteCountA),
		];
	}

	/// <summary>
	/// Takes a block into <paramref name="path"/> the way a take arrow does, and describes a failure for the log panel.
	/// </summary>
	/// <param name="path">The file to overwrite.</param>
	/// <param name="lines">The file's new lines, without terminators.</param>
	/// <param name="at">When the take was made, which stamps the log line.</param>
	/// <returns>The log line for a failed take, or an empty string when the file was written.</returns>
	internal static string Take(string path, IEnumerable<string> lines, DateTimeOffset at)
	{
		string? failure = WriteLinesPreservingFormat(path, lines);
		return failure is null ? string.Empty : $"[{at}] Taking a block into {path} failed: {failure}";
	}

	/// <summary>
	/// Writes <paramref name="lines"/> over <paramref name="path"/>, keeping the line ending and
	/// encoding (including any byte order mark) the file already has.
	/// </summary>
	/// <param name="path">The file to overwrite.</param>
	/// <param name="lines">The file's new lines, without terminators.</param>
	/// <returns>Why the file was not written, or null when it was.</returns>
	/// <remarks>
	/// A file that does not exist yet is created, along with any folder missing above it. One that does
	/// not exist yet, or has no line break to copy, gets
	/// <see cref="Environment.NewLine"/> and UTF-8 without a BOM, which is what was written before.
	/// A path that is a symbolic link is refused rather than written through, because writing through
	/// it changes the link's target: <c>AGENTS.md -&gt; CLAUDE.md</c> would overwrite <c>CLAUDE.md</c>.
	/// A file that <see cref="BinaryFiles.IsBinary"/> says is binary is refused too: its bytes do not
	/// survive being decoded into lines and written back as text.
	/// A failure is returned rather than thrown, because the take arrows call this on the render thread.
	/// </remarks>
	internal static string? WriteLinesPreservingFormat(string path, IEnumerable<string> lines)
	{
		Ensure.NotNull(path);
		Ensure.NotNull(lines);

		string? link = SymbolicLinks.RefuseToWriteThrough(path);
		if (link is not null)
		{
			return link;
		}

		Encoding encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
		string newLine = Environment.NewLine;

		try
		{
			if (BinaryFiles.IsBinaryFile(path))
			{
				return "the destination is a binary file, so it was left unchanged rather than rewritten as text";
			}

			if (File.Exists(path))
			{
				using StreamReader reader = new(path, encoding, detectEncodingFromByteOrderMarks: true);
				string existing = reader.ReadToEnd();
				encoding = reader.CurrentEncoding;
				newLine = DetectNewLine(existing) ?? newLine;
			}
			else
			{
				// The comparison reads a tracked file whose folder was deleted locally as empty, so
				// taking a block into it is an ordinary take, not a failure.
				_ = Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
			}

			File.WriteAllText(path, string.Join(newLine, lines), encoding);
			return null;
		}
		catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
		{
			return failure.Message;
		}
	}

	/// <summary>
	/// Finds the line ending a text uses, judged by its first line break.
	/// </summary>
	/// <param name="text">The text to inspect.</param>
	/// <returns>The first line break's characters, or <see langword="null"/> when there is none.</returns>
	internal static string? DetectNewLine(string text)
	{
		Ensure.NotNull(text);

		int index = text.IndexOfAny(['\r', '\n']);
		if (index < 0)
		{
			return null;
		}

		return text[index] == '\r'
			? index + 1 < text.Length && text[index + 1] == '\n' ? "\r\n" : "\r"
			: "\n";
	}
}
