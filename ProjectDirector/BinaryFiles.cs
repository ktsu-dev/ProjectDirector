// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System;
using System.IO;

/// <summary>
/// Tells a binary file from a text file, the way git does.
/// </summary>
/// <remarks>
/// The similar-repo comparison reads every shared file as text and line-diffs it, and the take arrows
/// rebuild a file from those lines. A binary such as <c>icon.png</c> decoded as UTF-8 loses every
/// invalid byte to U+FFFD and every <c>0x0A</c>/<c>0x0D</c> byte to a line break, so a take wrote
/// back a file that was neither side's binary. Binaries are recognised here so that they are never
/// line-diffed or written as text.
/// </remarks>
internal static class BinaryFiles
{
	/// <summary>
	/// How far into a file git looks for a NUL byte before deciding it is text.
	/// </summary>
	internal const int SniffLength = 8000;

	/// <summary>
	/// Decides whether <paramref name="content"/> is binary: a NUL byte in its first
	/// <see cref="SniffLength"/> bytes, unless it starts with a UTF-16 or UTF-32 byte order mark.
	/// </summary>
	/// <param name="content">The file's bytes.</param>
	/// <returns>Whether the content is binary.</returns>
	/// <remarks>
	/// UTF-16 and UTF-32 text is full of NUL bytes, but it is read and written correctly as text
	/// through its byte order mark, which is what the take path already preserves, so it stays text.
	/// </remarks>
	internal static bool IsBinary(ReadOnlySpan<byte> content)
	{
		if (StartsWithWideByteOrderMark(content))
		{
			return false;
		}

		return content[..Math.Min(content.Length, SniffLength)].Contains((byte)0);
	}

	/// <summary>
	/// Decides whether the file at <paramref name="path"/> is binary, reading at most
	/// <see cref="SniffLength"/> bytes of it.
	/// </summary>
	/// <param name="path">The file to inspect.</param>
	/// <returns>Whether the file exists and is binary.</returns>
	/// <exception cref="IOException">The file exists but could not be read.</exception>
	/// <exception cref="UnauthorizedAccessException">The file could not be opened.</exception>
	internal static bool IsBinaryFile(string path)
	{
		Ensure.NotNull(path);

		if (!File.Exists(path))
		{
			return false;
		}

		using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		byte[] buffer = new byte[SniffLength];
		int read = 0;
		while (read < buffer.Length)
		{
			int count = stream.Read(buffer, read, buffer.Length - read);
			if (count == 0)
			{
				break;
			}

			read += count;
		}

		return IsBinary(buffer.AsSpan(0, read));
	}

	private static bool StartsWithWideByteOrderMark(ReadOnlySpan<byte> content) =>
		content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])
		|| content.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])
		|| content.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]);
}
