// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using System.IO.Abstractions.TestingHelpers;

using ktsu.AppDataStorage;
using ktsu.ImGui.App;
using ktsu.ProjectDirector.UITests.Gallery;

/// <summary>
/// The UI scale picked in ImGui.App's Accessibility menu. ImGui.App resets it to 100% at every
/// start and leaves persisting it to the host, so the application saves it in its options and
/// restores it when it starts.
/// </summary>
[TestClass]
public sealed class UiScaleTests
{
	[TestMethod]
	public void Start_RestoresTheSavedScale()
	{
		using GalleryApp app = GalleryApp.Start(AppGallery.Display, () => WithScale(1.5f));
		app.Harness.Step(2);

		Assert.AreEqual(1.5f, ImGuiApp.GlobalScale);
	}

	[TestMethod]
	public void Start_WithAnOutOfRangeSavedScale_StartsAtTheNearestScaleAllowed()
	{
		// SetGlobalScale throws outside 0.5-3.0, so a hand-edited settings file must not stop the start.
		using GalleryApp app = GalleryApp.Start(AppGallery.Display, () => WithScale(10f));
		app.Harness.Step(2);

		Assert.AreEqual(ProjectDirector.UiScaleMax, ImGuiApp.GlobalScale);
	}

	[TestMethod]
	public void ChangingTheScale_StoresItInTheOptions()
	{
		AppData.ConfigureForTesting(() => new MockFileSystem());
		try
		{
			using ProjectDirectorOptions options = new();
			ImGuiAppConfig config = new ProjectDirector(options).BuildConfig();

			// What ImGuiApp.SetGlobalScale calls when the Accessibility menu picks a scale.
			config.OnGlobalScaleChanged(1.25f);

			Assert.AreEqual(1.25f, options.UiScale);
		}
		finally
		{
			AppData.ResetFileSystem();
		}
	}

	private static ProjectDirectorOptions WithScale(float scale)
	{
		ProjectDirectorOptions options = GalleryRepositories.CreateOptions();
		options.UiScale = scale;
		return options;
	}
}
