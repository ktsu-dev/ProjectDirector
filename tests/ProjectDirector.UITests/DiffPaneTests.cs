// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using ktsu.ImGui.App.Testing;
using ktsu.ProjectDirector.UITests.Gallery;

/// <summary>
/// The side-by-side file diff in the top pane, which has to survive the pane being squeezed.
/// </summary>
[TestClass]
public sealed class DiffPaneTests
{
	/// <summary>Creates the sibling repositories the gallery compares.</summary>
	/// <param name="context">The class's test context, unused.</param>
	[ClassInitialize]
	public static void SeedRepositories(TestContext context) => GalleryRepositories.Seed();

	/// <summary>Removes the seeded repositories.</summary>
	[ClassCleanup]
	public static void DeleteRepositories() => GalleryRepositories.Delete();

	/// <summary>
	/// Dragging the splitter up until the diff has no room left used to abort the process natively:
	/// the diff child's <c>PopStyleVar</c> ran only when <c>BeginChild</c> returned true, and a fully
	/// clipped child returns false, leaving the style stack unbalanced (#475).
	/// </summary>
	[TestMethod]
	public void SqueezingTheTopPaneOverAFileDiffKeepsDrawingAndTheDiffReturns()
	{
		using GalleryApp app = GalleryApp.Start(AppGallery.Display);
		Assert.IsTrue(GalleryFonts.Load(), "ImGuiApp's own font could not be found, so the layout would not match the application's.");
		app.Harness.Mouse.MoveTo(-100f, -100f);
		app.Harness.Step(2);
		app.SelectRepository(GalleryRepositories.Alpha);
		app.Harness.Click($"similar/{GalleryRepositories.FullName(GalleryRepositories.Beta)}");
		app.Harness.Step(3);
		app.Harness.Click($"changed/{GalleryRepositories.WidgetSource}");
		app.Harness.Step(3);

		int splitterY = app.AboveTheLog().MaxY + 2;
		float x = AppGallery.Display.Width / 2f;

		app.Harness.Mouse.Drag(x, splitterY, x, 60, 8, 0);
		app.Harness.Step(5);
		Rectangle squeezed = app.AboveTheLog();
		Assert.IsLessThan(splitterY - 2, squeezed.MaxY, "The splitter did not move, so the diff was never squeezed.");

		app.Harness.Mouse.Drag(x, squeezed.MaxY + 2, x, splitterY, 8, 0);
		app.Harness.Step(5);

		Assert.IsGreaterThan(squeezed.MaxY, app.AboveTheLog().MaxY, "The top pane did not grow back.");
	}
}
