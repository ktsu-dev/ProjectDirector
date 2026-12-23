// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System.IO;

using ktsu.Semantics.Paths;

/// <summary>
/// Turns what was typed into the Set Dev Directory popup into a dev directory, or says why it can't.
/// </summary>
/// <remarks>
/// The popup used to hand its text straight to <see cref="AbsoluteDirectoryPath"/>, which throws on
/// a relative path, a <c>~</c> path, a padded path, or one wrapped in quotes as Explorer's "Copy as
/// path" wraps it. The popup's callback runs on the render thread, so any of those took the app down.
/// </remarks>
internal static class DevDirectoryInput
{
	/// <summary>
	/// Reads a dev directory from the popup's text.
	/// </summary>
	/// <param name="input">What was typed or pasted.</param>
	/// <param name="homeDirectory">The directory a leading <c>~</c> stands for.</param>
	/// <param name="directory">The dev directory, when the text names one.</param>
	/// <param name="refusal">Why the text was refused, or null when it was accepted or was empty.</param>
	/// <returns><see langword="true"/> when <paramref name="directory"/> holds the dev directory to use.</returns>
	/// <remarks>
	/// Surrounding whitespace and one surrounding pair of quotes are removed, and a leading <c>~</c>
	/// is expanded. A path that is still not fully qualified is refused rather than resolved against
	/// the process's working directory, which the user cannot see. Empty text is neither accepted nor
	/// refused, so cancelling with an empty box changes nothing, as it always has.
	/// </remarks>
	internal static bool TryRead(string? input, string homeDirectory, out AbsoluteDirectoryPath? directory, out string? refusal)
	{
		directory = null;
		refusal = null;

		string text = Unquote((input ?? string.Empty).Trim()).Trim();
		if (text.Length == 0)
		{
			return false;
		}

		text = ExpandHome(text, homeDirectory);

		if (!Path.IsPathFullyQualified(text))
		{
			refusal = $"\"{text}\" is not a full path, so the dev directory was left unchanged.";
			return false;
		}

		try
		{
			directory = AbsoluteDirectoryPath.Create<AbsoluteDirectoryPath>(text);
			return true;
		}
		catch (ArgumentException failure)
		{
			refusal = $"\"{text}\" can't be used as the dev directory, so it was left unchanged: {failure.Message}";
			return false;
		}
	}

	private static string Unquote(string text) =>
		text.Length >= 2 && (text[0] == '"' || text[0] == '\'') && text[^1] == text[0]
			? text[1..^1]
			: text;

	private static string ExpandHome(string text, string homeDirectory) =>
		text == "~"
			? homeDirectory
			: text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal)
				? Path.Join(homeDirectory, text[2..])
				: text;
}
