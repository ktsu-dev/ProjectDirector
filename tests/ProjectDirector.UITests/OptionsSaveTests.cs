// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.UITests;

using System.IO.Abstractions.TestingHelpers;
using System.Numerics;

using ktsu.AppDataStorage;
using ktsu.CredentialCache.Storage;
using ktsu.ImGui.App;

using CredentialCache = ktsu.CredentialCache.CredentialCache;

/// <summary>
/// The options save is debounced, so a change made just before the window closes, and the startup
/// token migration, must still reach the settings file (ktsu-dev/ProjectDirector#454).
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class OptionsSaveTests
{
	private static readonly Vector2 ChangedSize = new(1234, 567);

	private MockFileSystem FileSystem { get; set; } = new();

	private CredentialCache? Credentials { get; set; }

	[TestInitialize]
	public void RedirectSettingsAndSecrets()
	{
		FileSystem = new MockFileSystem();
		MockFileSystem fileSystem = FileSystem;
		AppData.ConfigureForTesting(() => fileSystem);
		Credentials = new CredentialCache(new InMemoryCredentialStore());
		TokenStorage.UseCache(Credentials);
	}

	[TestCleanup]
	public void RestoreSettingsAndSecrets()
	{
		TokenStorage.UseCache(null);
		Credentials?.Dispose();
		Credentials = null;
		AppData.ResetFileSystem();
	}

	[TestMethod]
	public void ClosingTheWindowWritesASaveStillInItsDebounce()
	{
		using ProjectDirectorOptions options = new();
		ProjectDirector director = new(options);
		ImGuiAppConfig config = director.BuildConfig();
		Assert.DoesNotContain("1234", SavedSettings(), "The change under test is already in the settings file, so this would prove nothing.");

		options.WindowState = new ImGuiAppWindowState { Size = ChangedSize };
		director.QueueSaveOptions();
		bool closes = config.OnClosing!();

		Assert.IsTrue(closes, "Flushing the save must not cancel the close.");
		Assert.Contains("1234", SavedSettings(), "The change queued just before closing was not written.");
	}

	[TestMethod]
	public void FlushQueuedSaveWritesOnlyWhenASaveIsQueued()
	{
		using ProjectDirectorOptions options = new();
		ProjectDirector director = new(options);

		// Startup may queue a save of its own; once that is written, nothing is pending.
		_ = director.FlushQueuedSave();
		Assert.IsFalse(director.FlushQueuedSave(), "Nothing was queued, so nothing should be written.");

		options.WindowState = new ImGuiAppWindowState { Size = ChangedSize };
		director.QueueSaveOptions();

		Assert.IsTrue(director.FlushQueuedSave(), "The queued save was not written.");
		Assert.Contains("1234", SavedSettings(), "The flushed save did not reach the settings file.");
		Assert.IsFalse(director.FlushQueuedSave(), "A save already written was written again.");
	}

	[TestMethod]
	public void StartupWritesTheSettingsFileAsSoonAsTokensAreMigrated()
	{
		const string plaintext = "ghp_plaintextlegacytoken";
		using ProjectDirectorOptions options = new()
		{
			LegacyGitHubToken = GitHubToken.Create<GitHubToken>(plaintext),
		};

		// No tick runs and the window never closes: the app is killed straight after starting.
		_ = new ProjectDirector(options);

		Assert.DoesNotContain(plaintext, SavedSettings(), "The plaintext token stayed in the settings file after it moved to the secret store.");
	}

	private string SavedSettings()
	{
		string[] files = [.. FileSystem.AllFiles.Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))];
		Assert.IsNotEmpty(files, "No settings file was written.");
		return string.Join("\n", files.Select(FileSystem.File.ReadAllText));
	}
}
