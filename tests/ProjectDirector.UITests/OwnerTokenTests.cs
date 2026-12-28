// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using Hexa.NET.ImGui;

using ktsu.ImGui.App.Testing;

using ktsu.ProjectDirector.UITests.Gallery;
using ktsu.Semantics.Paths;

/// <summary>
/// The "Set Token for {owner}" prompt, which takes a GitHub personal access token.
/// </summary>
/// <remarks>
/// The prompt was a plain text input, so it showed the token while it was typed (#511). The
/// length test guards the 4096-byte limit the masked field brings: the text input of the
/// ktsu.ImGui.Popups version the issue was filed against kept only a token's first 99 bytes.
/// </remarks>
[TestClass]
public sealed class OwnerTokenTests
{
	private const string OwnerName = "ktsu-dev";

	private static GitHubOwnerName Owner => GitHubOwnerName.Create<GitHubOwnerName>(OwnerName);

	/// <summary>
	/// Two different tokens of the same length draw the same pixels: what is shown is a mask, not
	/// the token. The old prompt drew <c>WWWW</c> and <c>iiii</c> as themselves.
	/// </summary>
	[TestMethod]
	public void TheTokenIsMaskedWhileItIsTyped()
	{
		using GalleryApp app = GalleryApp.Start(AppGallery.Display, CreateOptions);

		CapturedFrame wide = CaptureTyped(app, new string('W', 24));
		CapturedFrame narrow = CaptureTyped(app, new string('i', 24));

		Rectangle area = app.AboveTheLog();
		int differing = 0;
		for (int y = area.MinY; y < area.MaxY; y++)
		{
			for (int x = area.MinX; x < area.MaxX; x++)
			{
				if (wide.GetPixel(x, y) != narrow.GetPixel(x, y))
				{
					differing++;
				}
			}
		}

		Assert.AreEqual(0, differing, "The prompt drew the typed characters rather than a mask.");
	}

	[TestMethod]
	public void ATokenLongerThanAHundredBytesIsStoredWhole()
	{
		using GalleryApp app = GalleryApp.Start(AppGallery.Display, CreateOptions);
		string token = "github_pat_" + new string('x', 189);

		EnterToken(app, token);

		Assert.AreEqual(token, TokenStorage.ReadOwnerToken(Owner).ToString(), "The stored token was cut short.");
	}

	[TestMethod]
	public void ConfirmingTheReopenedEmptyPromptRemovesTheStoredToken()
	{
		using GalleryApp app = GalleryApp.Start(AppGallery.Display, CreateOptions);
		EnterToken(app, "ghp_first");
		Assert.AreEqual("ghp_first", TokenStorage.ReadOwnerToken(Owner).ToString());

		// The reopened field starts empty rather than pre-filled with the last token, and an empty
		// field can still be confirmed, because that is how a stored token is removed.
		EnterToken(app, string.Empty);

		Assert.IsTrue(TokenStorage.ReadOwnerToken(Owner).IsEmpty(), "Confirming an empty prompt left the token stored.");
	}

	private static CapturedFrame CaptureTyped(GalleryApp app, string token)
	{
		app.Harness.Step(2);
		app.Director.RequestOwnerToken(Owner);
		app.Harness.Step(3);
		app.Harness.Keyboard.Type(token);
		app.Harness.Step(1);
		CapturedFrame frame = app.Harness.Capture();

		// Dismiss without confirming, so the next showing starts over.
		app.Harness.Keyboard.Press(ImGuiKey.Escape, false, false, false);
		app.Harness.Step(3);
		return frame;
	}

	private static void EnterToken(GalleryApp app, string token)
	{
		app.Harness.Step(2);
		app.Director.RequestOwnerToken(Owner);
		app.Harness.Step(3);

		if (token.Length > 0)
		{
			app.Harness.Keyboard.Type(token);
		}

		app.Harness.Keyboard.Press(ImGuiKey.Enter, false, false, false);
		app.Harness.Step(3);
	}

	private static ProjectDirectorOptions CreateOptions()
	{
		ProjectDirectorOptions options = new()
		{
			DevDirectory = AbsoluteDirectoryPath.Create<AbsoluteDirectoryPath>(Path.Combine(Path.GetTempPath(), "projectdirector-owner-token")),
		};

		_ = options.GitHubOwners.Add(Owner);
		return options;
	}
}
