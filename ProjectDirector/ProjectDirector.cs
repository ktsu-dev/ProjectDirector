// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using DiffPlex;
using DiffPlex.Model;
using Hexa.NET.ImGui;
using ktsu.Extensions;
using ktsu.ImGui.App;
using ktsu.ImGui.Popups;
using ktsu.ImGui.Probes;
using ktsu.ImGui.Widgets;
using ktsu.ImGui.Styler;
using Octokit;
using Semantics.Paths;

#pragma warning disable CA1506

internal sealed class ProjectDirector
{
	/// <summary>
	/// Drawn wherever a comparison is outstanding, in place of the answer for whichever repository
	/// was selected before.
	/// </summary>
	private const string PendingComparisonMessage = "Comparing repositories...";

	internal ProjectDirectorOptions Options { get; }
	private static float FieldWidth => ImGui.GetIO().DisplaySize.X * 0.15f;
	private DateTime LastSaveOptionsTime { get; set; } = DateTime.MinValue;
	private DateTime SaveOptionsQueuedTime { get; set; } = DateTime.MinValue;
	private TimeSpan SaveOptionsDebounceTime { get; } = TimeSpan.FromSeconds(3);
	private ImGuiWidgets.DividerContainer DividerContainerCols { get; }
	private ImGuiWidgets.DividerContainer DividerContainerRows { get; }
	private ImGuiWidgets.DividerContainer DividerDiff { get; }
	private GitHubClient GitHubClient { get; init; }
	private LogBuffer LogQueue { get; } = new(LogPanel.DefaultCapacity);
	private ImGuiPopups.InputString PopupSetDevDirectory { get; } = new();
	private ImGuiPopups.InputString PopupAddNewGitHubOwner { get; } = new();
	private OwnerTokenPopup PopupSetGitHubOwnerToken { get; } = new();
	private ImGuiPopups.Prompt PopupConfirmPull { get; } = new();
	private ImGuiPopups.InputString PopupCommitMessage { get; } = new();
	private Collection<RelativePath> BrowserContentsBase { get; set; } = [];
	private Collection<RelativePath> BrowserContentsCompare { get; set; } = [];
	private PopupPropagateFile PopupPropagateFile { get; } = new();

	/// <summary>
	/// The owner whose token popup should open on the next tick. Opening a popup from inside
	/// <c>BeginMenu</c> does not work, so the menu records the owner and the tick opens it.
	/// </summary>
	private GitHubOwnerName? OwnerPendingTokenPopup { get; set; }

	/// <summary>
	/// Opens the token popup for <paramref name="owner"/> on the next tick, as its entry in the
	/// "Set GitHub Owner Token" menu does.
	/// </summary>
	/// <param name="owner">The owner whose token to ask for.</param>
	internal void RequestOwnerToken(GitHubOwnerName owner) => OwnerPendingTokenPopup = owner;

	/// <summary>
	/// The clones running in the background, whose completion the tick hands to <see cref="RefreshPage"/>.
	/// </summary>
	private CloneTracker Clones { get; } = new();

	/// <summary>
	/// The background fetches, bounded and one per repository, so stale repositories cannot all fetch at once.
	/// </summary>
	private FetchScheduler Fetches { get; } = new(FetchScheduler.DefaultMaxConcurrent);

	private static void Main()
	{
		ProjectDirector app = new();
		ImGuiApp.Start(app.BuildConfig());

		// File > Exit stops the app with ImGuiApp.Stop(), which need not pass through OnClosing, so a
		// save still waiting out its debounce is written here too (ktsu-dev/ProjectDirector#454).
		_ = app.FlushQueuedSave();
	}

	/// <summary>
	/// Builds the configuration <see cref="Main"/> starts the application with.
	/// </summary>
	/// <returns>The configuration, wired to this instance.</returns>
	/// <remarks>
	/// Separate from <see cref="Main"/> so a headless test can start exactly the configuration the
	/// application runs, rather than a copy of it.
	/// </remarks>
	internal ImGuiAppConfig BuildConfig() => new()
	{
		Title = "Project Director",

		// The options are loaded by the constructor, so this is the state the last run saved.
		InitialWindowState = Options.WindowState,
		OnAppMenu = ShowMenu,
		OnMoveOrResize = WindowResized,
		OnRender = Tick,
		OnClosing = () =>
		{
			_ = FlushQueuedSave();
			return true;
		},
		OnStart = () => ImGuiApp.SetGlobalScale(RestorableScale(Options.UiScale)),
		OnGlobalScaleChanged = UiScaleChanged,
	};

	/// <summary>The smallest scale <see cref="ImGuiApp.SetGlobalScale"/> accepts.</summary>
	internal const float UiScaleMin = 0.5f;

	/// <summary>The largest scale <see cref="ImGuiApp.SetGlobalScale"/> accepts.</summary>
	internal const float UiScaleMax = 3f;

	/// <summary>
	/// Brings a saved UI scale into the range <see cref="ImGuiApp.SetGlobalScale"/> accepts.
	/// </summary>
	/// <param name="saved">The scale read from the options file.</param>
	/// <returns>The scale to start with.</returns>
	/// <remarks>
	/// <see cref="ImGuiApp.SetGlobalScale"/> throws outside its range, and it runs at startup, so a
	/// hand-edited settings file must not be able to stop the application from starting.
	/// </remarks>
	internal static float RestorableScale(float saved) =>
		float.IsFinite(saved) ? Math.Clamp(saved, UiScaleMin, UiScaleMax) : 1f;

	private void UiScaleChanged(float scale)
	{
		Options.UiScale = scale;
		QueueSaveOptions();
	}

	public ProjectDirector()
		: this(ProjectDirectorOptions.LoadOrCreate())
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ProjectDirector"/> class over options the caller
	/// supplies, instead of the ones saved on this machine.
	/// </summary>
	/// <param name="options">The options to start from.</param>
	internal ProjectDirector(ProjectDirectorOptions options)
	{
		Options = options;

		_ = MakeLoadedOptionsSafe(Options, QueueLog);

		Options.Save();
		DividerDiff = new("DiffDivider", DividerResized, ImGuiWidgets.DividerLayout.Columns);
		DividerContainerCols = new("VerticalDivider", DividerResized, ImGuiWidgets.DividerLayout.Columns);
		DividerContainerRows = new("HorizontalDivider", DividerResized, ImGuiWidgets.DividerLayout.Rows);
		DividerContainerCols.Add("Left", 0.25f, ShowLeftPanel);
		DividerContainerCols.Add("Right", 0.75f, ShowRightPanel);
		DividerContainerRows.Add("Top", 0.80f, ShowTopPanel);
		DividerContainerRows.Add("Bottom", 0.20f, ShowBottomPanel);
		DividerDiff.Add("Left", 0.50f, (dt) =>
		{
			GitRepository repoA = Options.Repos[Options.BaseRepo];
			GitRepository repoB = Options.Repos[Options.CompareRepo];
			ShowDiffLeft(repoA, repoB, FindDiff(repoA, Options.CompareRepo, Options.CompareFile));
		});
		DividerDiff.Add("Right", 0.50f, (dt) =>
		{
			GitRepository repoA = Options.Repos[Options.BaseRepo];
			GitRepository repoB = Options.Repos[Options.CompareRepo];
			ShowDiffRight(repoA, repoB, FindDiff(repoA, Options.CompareRepo, Options.CompareFile));
		});

		RestoreDividerStates();

		GitHubClient = new(new ProductHeaderValue("ktsu.ProjectDirector"));

		TokenStartup startup = PrepareTokens(Options);
		if (startup.Migrated > 0)
		{
			// Saved at once rather than queued: until this save the plaintext tokens are still in the
			// settings file, and a queued save is lost if the app closes within the debounce
			// (ktsu-dev/ProjectDirector#454).
			SaveOptionsInternal();
			LastSaveOptionsTime = DateTime.UtcNow;
		}

		if (startup.Credentials is not null)
		{
			GitHubClient.Credentials = startup.Credentials;
		}

		QueueLogIfAny(startup.Log);
		DrainSecretStoreReport();

		RefreshPage();
	}

	/// <summary>
	/// Drops any saved repository this application cannot act on, along with any selection left
	/// pointing at one.
	/// </summary>
	/// <param name="repos">The freshly loaded repositories, modified in place.</param>
	/// <param name="clonedRepos">The freshly loaded clone records, modified in place.</param>
	/// <returns>The names of the repositories that were dropped, in the order they were found.</returns>
	/// <remarks>
	/// <see cref="GitRepository"/> registers <see cref="AzureDevOpsRepository"/> as a
	/// <see cref="System.Text.Json.Serialization.JsonDerivedTypeAttribute"/>, so a saved options
	/// file carrying one deserializes without complaint. Nothing acts on it: every site that
	/// pattern-matches a repository handles <see cref="GitHubRepository"/> and throws otherwise,
	/// and <see cref="GitRepository.Create"/> cannot produce anything else in the first place.
	/// <c>UpdateClonedStatus</c> then runs from the constructor's <c>RefreshPage</c>, so the throw
	/// landed on the very next launch -- before the user could open the UI and delete the entry
	/// that was causing it, which made it unrecoverable without hand-editing the file.
	/// Rejecting the entry at the one boundary it can arrive through is what makes that
	/// unreachable, rather than guarding six call sites separately. The registration is left in
	/// place so an existing file still parses; it is the live object that is refused.
	/// The collections are taken rather than the whole <see cref="ProjectDirectorOptions"/> so this
	/// rule can be driven without constructing one.
	/// </remarks>
	internal static IReadOnlyList<FullyQualifiedGitHubRepoName> RejectUnsupportedRepos(
		IDictionary<FullyQualifiedGitHubRepoName, GitRepository> repos,
		IDictionary<FullyQualifiedLocalRepoPath, FullyQualifiedGitHubRepoName> clonedRepos)
	{
		Ensure.NotNull(repos);
		Ensure.NotNull(clonedRepos);

		List<FullyQualifiedGitHubRepoName> rejected = [.. repos
			.Where(kvp => kvp.Value is not GitHubRepository)
			.Select(kvp => kvp.Key)];

		foreach (FullyQualifiedGitHubRepoName name in rejected)
		{
			_ = repos.Remove(name);
		}

		// A clone recorded against a rejected repository would otherwise keep naming it.
		foreach (FullyQualifiedLocalRepoPath path in clonedRepos
			.Where(kvp => rejected.Contains(kvp.Value))
			.Select(kvp => kvp.Key)
			.ToList())
		{
			_ = clonedRepos.Remove(path);
		}

		return rejected;
	}

	/// <summary>
	/// Clears a selected repository name that names one of the <paramref name="rejected"/>
	/// repositories.
	/// </summary>
	/// <param name="selection">The saved selection.</param>
	/// <param name="rejected">The repositories that were dropped.</param>
	/// <returns>The selection, or an empty name where it named a dropped repository.</returns>
	/// <remarks>
	/// Once something is selected the panels reach for it through
	/// <c>Options.Repos[Options.BaseRepo]</c>, so a selection outliving its repository turns one
	/// crash into another. An empty name is the state a fresh install starts in, which the
	/// surrounding <c>TryGetValue</c> checks already handle.
	/// </remarks>
	internal static FullyQualifiedGitHubRepoName ClearSelectionIfRejected(
		FullyQualifiedGitHubRepoName selection,
		IReadOnlyList<FullyQualifiedGitHubRepoName> rejected)
	{
		Ensure.NotNull(rejected);

		return rejected.Contains(selection) ? new() : selection;
	}

	/// <summary>
	/// Rejects every saved repository this application cannot act on, clears anything left pointing
	/// at one, and reports each rejection.
	/// </summary>
	/// <param name="options">The freshly loaded options, modified in place.</param>
	/// <param name="log">Where to report each rejected repository.</param>
	/// <returns>The names of the repositories that were dropped.</returns>
	/// <remarks>
	/// The whole of what the constructor does after loading, in one place, so it can be driven
	/// without an ImGui context.
	/// </remarks>
	internal static IReadOnlyList<FullyQualifiedGitHubRepoName> MakeLoadedOptionsSafe(ProjectDirectorOptions options, Action<string> log)
	{
		Ensure.NotNull(options);
		Ensure.NotNull(log);

		IReadOnlyList<FullyQualifiedGitHubRepoName> rejected = RejectUnsupportedRepos(options.Repos, options.ClonedRepos);
		options.BaseRepo = ClearSelectionIfRejected(options.BaseRepo, rejected);
		options.CompareRepo = ClearSelectionIfRejected(options.CompareRepo, rejected);

		foreach (FullyQualifiedGitHubRepoName name in rejected)
		{
			log($"Ignoring saved repository '{name}': only GitHub repositories are supported at this time.");
		}

		return rejected;
	}

	private void QueueLog(string logMessage) => LogQueue.Add(logMessage);

	/// <summary>
	/// Reports what git did in the log panel. This is what the panel carries now that libgit2's
	/// debug trace is gone, and it is considerably more useful: the panel shows the transfer
	/// progress and any failure git reported, rather than library internals.
	/// </summary>
	/// <remarks>
	/// Safe to call from the background tasks that run fetch and pull, because the queue behind it
	/// is concurrent.
	/// </remarks>
	private void QueueGitLog(string description, GitResult result)
	{
		QueueLog($"[{DateTimeOffset.Now}] {description}{(result.Succeeded ? string.Empty : " failed")}");
		foreach (string line in result.AllLines)
		{
			QueueLog($"    {line}");
		}
	}

	private void WindowResized()
	{
		Options.WindowState = ImGuiApp.WindowState;
		QueueSaveOptions();
	}

	private void DividerResized(ImGuiWidgets.DividerContainer container)
	{
		Options.DividerStates[container.Id] = [.. container.GetSizes()];
		QueueSaveOptions();
	}

	private void RestoreDividerStates()
	{

		if (Options.DividerStates.TryGetValue(DividerContainerCols.Id, out List<float>? sizes))
		{
			DividerContainerCols.SetSizesFromList(sizes);
		}

		if (Options.DividerStates.TryGetValue(DividerContainerRows.Id, out sizes))
		{
			DividerContainerRows.SetSizesFromList(sizes);
		}

		if (Options.DividerStates.TryGetValue(DividerDiff.Id, out sizes))
		{
			DividerDiff.SetSizesFromList(sizes);
		}
	}

	// Don't call this directly, call QueueSaveOptions instead so that we can debounce the saves and avoid saving multiple times per frame or multiple frames in a row
	private void SaveOptionsInternal() => Options.Save();

	internal void QueueSaveOptions() => SaveOptionsQueuedTime = DateTime.UtcNow;

	/// <summary>
	/// Writes a queued save now instead of waiting out the debounce.
	/// </summary>
	/// <remarks>
	/// <see cref="SaveOptionsIfRequired"/> only writes once three seconds pass with no newer change, so
	/// a setting changed just before the window closes was never saved (ktsu-dev/ProjectDirector#454).
	/// Called when the window closes and after <see cref="ImGuiApp.Start"/> returns.
	/// </remarks>
	/// <returns><see langword="true"/> when a queued save was written.</returns>
	internal bool FlushQueuedSave()
	{
		if (SaveOptionsQueuedTime <= LastSaveOptionsTime)
		{
			return false;
		}

		SaveOptionsInternal();
		LastSaveOptionsTime = DateTime.UtcNow;
		return true;
	}

	/// <summary>
	/// Writes the secret store's complaint to the log, if it has one. <see cref="TokenStorage"/>
	/// records the message rather than logging it, because the log is an instance member here.
	/// </summary>
	private void DrainSecretStoreReport() => QueueLogIfAny(TokenStorage.DrainUnavailableReport());

	private void QueueLogIfAny(string message)
	{
		if (message.Length > 0)
		{
			QueueLog(message);
		}
	}

	/// <summary>
	/// Picks the credentials for a request against <paramref name="owner"/>.
	/// </summary>
	/// <returns>
	/// The owner's own token when it has one, otherwise the account-level login and token, or
	/// <see langword="null"/> when neither is usable — which leaves the client unauthenticated
	/// rather than authenticating with a blank secret.
	/// </returns>
	/// <remarks>
	/// The owner token shadowing the account token is the rule that makes a private repository in
	/// another organization reachable, so it is here as a plain method rather than inline in the
	/// scan loop.
	/// </remarks>
	internal static Credentials? ResolveGitHubCredentials(
		GitHubOwnerName owner,
		GitHubToken ownerToken,
		GitHubLogin login,
		GitHubToken accountToken)
	{
		if (!string.IsNullOrEmpty(ownerToken))
		{
			return new Credentials(owner, ownerToken);
		}

		return !string.IsNullOrEmpty(login) && !string.IsNullOrEmpty(accountToken)
			? new Credentials(login, accountToken)
			: null;
	}

	/// <summary>
	/// Stores the token a user typed for <paramref name="owner"/>.
	/// </summary>
	/// <returns>
	/// The message to log when the secret store refused the token, or empty when it took it. A
	/// refusal has to reach the user: the popup closes either way, so silence would look like
	/// success.
	/// </returns>
	internal static string ApplyOwnerToken(GitHubOwnerName owner, string typed) =>
		TokenStorage.WriteOwnerToken(owner, GitHubToken.Create<GitHubToken>(typed))
			? string.Empty
			: TokenStorage.DrainUnavailableReport();

	/// <summary>
	/// What the startup token pass decided: how many tokens moved out of the settings file, the
	/// credentials to start with, and the line to log.
	/// </summary>
	internal sealed record TokenStartup(int Migrated, Credentials? Credentials, string Log);

	/// <summary>
	/// Migrates any tokens left in the settings file, then works out the credentials to start with.
	/// </summary>
	/// <remarks>
	/// The order is the point. Migration has to run before the account token is read, because for a
	/// user upgrading from a version that kept the token in the settings file, the token only exists
	/// in the secret store once migration has put it there. Resolving first would start the session
	/// unauthenticated and only pick the credentials up on the next launch.
	/// </remarks>
	internal static TokenStartup PrepareTokens(ProjectDirectorOptions options)
	{
		Ensure.NotNull(options);

		int migrated = TokenStorage.MigrateLegacyTokens(options);
		Credentials? credentials = ResolveGitHubCredentials(new(), new(), options.GitHubLogin, options.GitHubToken);
		return new(migrated, credentials, DescribeTokenMigration(migrated));
	}

	/// <summary>
	/// The configured owners in a stable display order.
	/// </summary>
	/// <remarks>
	/// The owner registry used to be a dictionary, whose enumeration order is not guaranteed, so the
	/// owner panels and the token menu could disagree between runs. Ordering them once, here, is what
	/// keeps both lists the same and predictable.
	/// </remarks>
	internal static IEnumerable<GitHubOwnerName> OwnersInDisplayOrder(IEnumerable<GitHubOwnerName> owners)
	{
		Ensure.NotNull(owners);
		return owners.OrderBy(owner => owner.ToString(), StringComparer.Ordinal);
	}

	/// <summary>
	/// The line to log after a startup migration, or empty when nothing moved.
	/// </summary>
	internal static string DescribeTokenMigration(int migratedTokens) =>
		migratedTokens > 0
			? $"Moved {migratedTokens} GitHub token(s) out of the settings file into the OS secret store"
			: string.Empty;

	private void SaveOptionsIfRequired()
	{
		//debounce the save requests and avoid saving multiple times per frame or multiple frames in a row
		if ((SaveOptionsQueuedTime > LastSaveOptionsTime)
			&& ((DateTime.UtcNow - SaveOptionsQueuedTime) > SaveOptionsDebounceTime))
		{
			SaveOptionsInternal();
			LastSaveOptionsTime = DateTime.UtcNow;
		}
	}

	private void FetchAllReposIfStale() => ForEachPresentClone(FetchRepoIfStale);
	private void FetchAllRepos() => ForEachPresentClone(FetchRepo);

	/// <summary>
	/// Pulls every cloned repository, asking once before pulling any that has uncommitted changes.
	/// </summary>
	/// <remarks>
	/// The per-repository Pull button asks first when the working tree is dirty
	/// (<see cref="PullRepoConfirmingUncommittedChanges"/>), and Pull All used to skip that question.
	/// Now the clean repositories are pulled straight away and the dirty ones are listed in one
	/// prompt: pulling them anyway stays available, and skipping names each one in the log.
	/// </remarks>
	private void PullAllRepos()
	{
		ForgetMissingClones();

		(List<FullyQualifiedLocalRepoPath> clean, List<FullyQualifiedLocalRepoPath> dirty) = PartitionForPullAll(Options.ClonedRepos.Keys);

		clean.ForEach(PullClonedRepo);

		if (dirty.Count == 0)
		{
			return;
		}

		PopupConfirmPull.Open(
			"Uncommitted Changes",
			DescribePullAllConfirmation(dirty),
			new Dictionary<string, Action?>
			{
				["Pull Anyway"] = () => dirty.ForEach(PullClonedRepo),
				["Skip"] = () => dirty.ForEach(path => QueueLog($"[{DateTimeOffset.Now}] Skipped pulling {path}: uncommitted changes")),
			},
			ImGuiPopups.PromptTextLayoutType.Wrapped,
			new Vector2(420, 0));
	}

	/// <summary>
	/// Runs an action for every recorded clone, after forgetting the ones whose folder is gone.
	/// </summary>
	/// <param name="action">The git operation to run for each clone.</param>
	private void ForEachPresentClone(Action<FullyQualifiedGitHubRepoName> action)
	{
		ForgetMissingClones();
		Options.ClonedRepos.Values.ForEach(action);
	}

	/// <summary>
	/// Stops treating a clone whose folder was deleted or moved outside the app as cloned, before
	/// any git command is started against it.
	/// </summary>
	/// <remarks>
	/// Otherwise the background fetch runs git against the missing folder about once a minute for
	/// good, and each failure is a log line that pushes real output out of the capped log.
	/// </remarks>
	private void ForgetMissingClones()
	{
		Collection<FullyQualifiedLocalRepoPath> missing = PruneMissingClonedRepos(Options.ClonedRepos, Directory.Exists);
		if (missing.Count == 0)
		{
			return;
		}

		foreach (FullyQualifiedLocalRepoPath path in missing)
		{
			QueueLog($"[{DateTimeOffset.Now}] {path} is no longer there, so it is no longer treated as cloned");
		}

		QueueSaveOptions();
	}

	/// <summary>
	/// Removes the recorded clones whose folder no longer exists.
	/// </summary>
	/// <param name="clonedRepos">The recorded clones, keyed by path.</param>
	/// <param name="directoryExists">Whether a folder exists. <see cref="Directory.Exists(string)"/> outside tests.</param>
	/// <returns>The paths that were removed.</returns>
	/// <remarks>
	/// This runs on the render thread every frame, so it asks only whether the folder exists, which
	/// is cheap, rather than whether it is still a repository, which would start a git process.
	/// </remarks>
	internal static Collection<FullyQualifiedLocalRepoPath> PruneMissingClonedRepos(
		Dictionary<FullyQualifiedLocalRepoPath, FullyQualifiedGitHubRepoName> clonedRepos,
		Func<string, bool> directoryExists)
	{
		Ensure.NotNull(clonedRepos);
		Ensure.NotNull(directoryExists);

		Collection<FullyQualifiedLocalRepoPath> missing = [.. clonedRepos.Keys.Where(path => !directoryExists(path))];
		foreach (FullyQualifiedLocalRepoPath path in missing)
		{
			_ = clonedRepos.Remove(path);
		}

		return missing;
	}

	private void PullClonedRepo(FullyQualifiedLocalRepoPath repoPath)
	{
		// Looked up again rather than captured, because the prompt can be answered after a rescan.
		if (Options.ClonedRepos.TryGetValue(repoPath, out FullyQualifiedGitHubRepoName? repoName))
		{
			PullRepo(repoName);
		}
	}

	/// <summary>
	/// Splits the repositories Pull All would pull into those it can pull straight away and those
	/// <see cref="DecidePull"/> says the user should be asked about first.
	/// </summary>
	/// <param name="repoPaths">The working trees Pull All would pull into.</param>
	/// <returns>The clean working trees, and the ones with uncommitted changes, each in input order.</returns>
	/// <remarks>
	/// Separated from <see cref="PullAllRepos"/> for the same reason <see cref="DecidePull"/> is:
	/// everything around it draws ImGui, and this is the part with a rule in it.
	/// </remarks>
	internal static (List<FullyQualifiedLocalRepoPath> Clean, List<FullyQualifiedLocalRepoPath> Dirty) PartitionForPullAll(IEnumerable<FullyQualifiedLocalRepoPath> repoPaths)
	{
		List<FullyQualifiedLocalRepoPath> clean = [];
		List<FullyQualifiedLocalRepoPath> dirty = [];

		foreach (FullyQualifiedLocalRepoPath repoPath in repoPaths)
		{
			(DecidePull(repoPath) == PullDecision.PullNow ? clean : dirty).Add(repoPath);
		}

		return (clean, dirty);
	}

	/// <summary>
	/// Builds the prompt Pull All shows for the repositories that have uncommitted changes.
	/// </summary>
	/// <param name="dirty">The working trees with uncommitted changes.</param>
	/// <returns>The prompt text, naming every one of them.</returns>
	internal static string DescribePullAllConfirmation(IReadOnlyCollection<FullyQualifiedLocalRepoPath> dirty)
	{
		StringBuilder text = new();
		text.Append(dirty.Count == 1 ? "This repository has" : $"These {dirty.Count} repositories have")
			.Append(" uncommitted changes:\n\n");

		foreach (FullyQualifiedLocalRepoPath path in dirty)
		{
			text.Append(path.WeakString).Append('\n');
		}

		text.Append("\nPulling now may fail partway or leave a working tree in a confusing state. The other repositories are being pulled.\n\nPull these anyway?");
		return text.ToString();
	}

	private void FetchRepo(FullyQualifiedGitHubRepoName repoName)
	{
		if (Options.Repos.TryGetValue(repoName, out GitRepository? repo))
		{
			FetchRepo(repo);
		}
	}

	private void PullRepo(FullyQualifiedGitHubRepoName repoName)
	{
		if (Options.Repos.TryGetValue(repoName, out GitRepository? repo))
		{
			PullRepo(repo);
		}
	}

	private void FetchRepoIfStale(FullyQualifiedGitHubRepoName repoName)
	{
		if (Options.Repos.TryGetValue(repoName, out GitRepository? repo))
		{
			FetchRepoIfStale(repo);
		}
	}

	private void FetchRepoIfStale(GitRepository repo)
	{
		if (repo.MinFetchIntervalSeconds > 0 && (DateTime.UtcNow - repo.LastFetchTime) > TimeSpan.FromSeconds(repo.MinFetchIntervalSeconds))
		{
			FetchRepo(repo, userStarted: false);
		}
	}

	private void FetchRepo(GitRepository repo, bool userStarted = true)
	{
		FullyQualifiedLocalRepoPath repoPath = repo.LocalPath;

		// Authentication is the platform credential helper's job now, which is also what makes SSH
		// remotes work without any configuration here.
		if (Fetches.TryRun(repoPath, () => LogPanel.FetchAndLog(repoPath, $"Fetching {repo.RemotePath}", userStarted, QueueGitLog), out _))
		{
			// Backdated by a random amount so repositories fetched together drift apart instead of
			// going stale on the same frame again.
			repo.LastFetchTime = DateTime.UtcNow - FetchScheduler.Jitter(repo.MinFetchIntervalSeconds, Random.Shared);
			QueueSaveOptions();
		}
	}

	/// <summary>
	/// Decides whether pulling a repository should ask the user first.
	/// </summary>
	/// <param name="repoPath">The working tree that would be pulled into.</param>
	/// <returns>
	/// <see cref="PullDecision.Confirm"/> when the working tree has uncommitted changes,
	/// <see cref="PullDecision.PullNow"/> otherwise.
	/// </returns>
	/// <remarks>
	/// Separated from <see cref="PullRepoConfirmingUncommittedChanges"/> so the decision can be
	/// tested. Everything around it draws ImGui and needs a live context and a display; this is
	/// the part with a rule in it, and <c>ProjectDirectorPullTests</c> drives it against real
	/// throwaway repositories.
	/// </remarks>
	internal static PullDecision DecidePull(FullyQualifiedLocalRepoPath repoPath) =>
		GitCli.HasUncommittedChanges(repoPath) ? PullDecision.Confirm : PullDecision.PullNow;

	/// <summary>
	/// Pulls <paramref name="repo"/>, first asking the user to confirm if the working tree has
	/// uncommitted changes.
	/// </summary>
	/// <param name="repo">The repository to pull.</param>
	/// <remarks>
	/// <see cref="PullRepo(GitRepository)"/> already passes <c>--ff-only</c>, so a divergent
	/// branch is refused rather than merged. That protects the history but says nothing about the
	/// working tree: a pull across uncommitted changes can still fail partway, or succeed and
	/// leave the user unsure which changes were theirs. Asking first is the point of the
	/// confirmation -- it is a warning, not a safety mechanism, so pulling anyway stays available.
	/// </remarks>
	private void PullRepoConfirmingUncommittedChanges(GitRepository repo)
	{
		if (DecidePull(repo.LocalPath) == PullDecision.PullNow)
		{
			PullRepo(repo);
			return;
		}

		PopupConfirmPull.Open(
			"Uncommitted Changes",
			$"{repo.LocalPath} has uncommitted changes.\n\nPulling now may fail partway or leave the working tree in a confusing state.\n\nPull anyway?",
			new Dictionary<string, Action?>
			{
				["Pull Anyway"] = () => PullRepo(repo),
				["Cancel"] = null,
			},
			ImGuiPopups.PromptTextLayoutType.Wrapped,
			new Vector2(420, 0));
	}

	private void PullRepo(GitRepository repo)
	{
		FullyQualifiedLocalRepoPath repoPath = repo.LocalPath;
		// --ff-only rather than a real merge. The previous code committed a merge unattended and
		// swallowed the conflict exception, which left the working tree mid-conflict with nothing
		// said about it. Refusing to advance a divergent branch, and reporting why in the log
		// panel, is the safer default for an unattended background pull.
		Task task = new(() => QueueGitLog($"Pulling {repo.RemotePath}", GitCli.RunIn(repoPath, "pull", "--ff-only")));

		task.Start();
	}

	/// <summary>
	/// The number of pending paths the commit prompt lists before summarising the rest.
	/// </summary>
	private const int MaxListedPendingChanges = 20;

	/// <summary>
	/// Builds the text shown above the commit message box: the paths that will be committed.
	/// </summary>
	/// <param name="changes">The pending paths, as <see cref="GitCli.ListPendingChanges"/> reports them.</param>
	/// <returns>A count line followed by one indented path per line, capped.</returns>
	/// <remarks>
	/// Committing stages everything, untracked files included, so the user has to be able to see
	/// what that sweeps up before agreeing to it. The cap exists because a repository mid-rebuild
	/// can have thousands of pending paths, and a prompt taller than the display cannot be
	/// dismissed. Pure, so <c>ProjectDirectorCommitTests</c> can drive it without an ImGui context.
	/// </remarks>
	internal static string DescribePendingChanges(Collection<string> changes)
	{
		Ensure.NotNull(changes);

		StringBuilder builder = new();
		_ = builder.Append(changes.Count == 1
			? "1 file will be committed:"
			: $"{changes.Count} files will be committed:");

		int listed = Math.Min(changes.Count, MaxListedPendingChanges);
		for (int i = 0; i < listed; ++i)
		{
			_ = builder.Append("\n    ").Append(changes[i]);
		}

		int remaining = changes.Count - listed;
		if (remaining > 0)
		{
			_ = builder.Append($"\n    ... and {remaining} more");
		}

		return builder.ToString();
	}

	/// <summary>
	/// Asks for a commit message, showing what will be committed, then commits on confirmation.
	/// </summary>
	/// <param name="repo">The repository to commit.</param>
	/// <remarks>
	/// The pending paths are gathered before the prompt opens rather than while it is up, so the
	/// list the user agreed to is the one they were shown. It is still advisory: the working tree
	/// can change while the prompt is open, and git is the authority on what actually gets staged.
	/// </remarks>
	private void CommitRepoAfterConfirmation(GitRepository repo)
	{
		Collection<string> unmerged = GitCli.ListUnmergedPaths(repo.LocalPath);
		if (unmerged.Count > 0)
		{
			QueueLog($"[{DateTimeOffset.Now}] {repo.LocalPath} has unresolved merge conflicts");
			foreach (string line in GitCli.DescribeUnmergedPaths(unmerged).Split('\n'))
			{
				QueueLog(line);
			}

			return;
		}

		Collection<string> changes = GitCli.ListPendingChanges(repo.LocalPath);
		if (changes.Count == 0)
		{
			QueueLog($"[{DateTimeOffset.Now}] {repo.LocalPath} has nothing to commit");
			return;
		}

		PopupCommitMessage.Open(
			"Commit Message?",
			DescribePendingChanges(changes),
			string.Empty,
			message =>
			{
				if (!string.IsNullOrWhiteSpace(message))
				{
					CommitRepo(repo, message);
				}
			});
	}

	/// <summary>
	/// Stages everything and commits it, reporting both steps in the log panel.
	/// </summary>
	/// <param name="repo">The repository to commit.</param>
	/// <param name="message">The commit message.</param>
	/// <remarks>
	/// The commit is skipped when staging fails, because committing after a failed <c>add</c>
	/// would record a subset of what the user was shown without saying so.
	/// </remarks>
	private void CommitRepo(GitRepository repo, string message)
	{
		FullyQualifiedLocalRepoPath repoPath = repo.LocalPath;
		Task task = new(() =>
		{
			(string description, GitResult result) = DescribeCommitOutcome(repoPath, GitCli.StageAllAndCommit(repoPath, message));
			QueueGitLog(description, result);
		});

		task.Start();
	}

	/// <summary>
	/// Chooses which step of a commit the log panel reports, and under which description.
	/// </summary>
	/// <param name="repositoryLabel">How to name the repository in the description.</param>
	/// <param name="outcome">What staging and committing reported.</param>
	/// <returns>The description to log and the result it describes.</returns>
	/// <remarks>
	/// A null commit result means staging failed and the commit was never attempted, so the staging
	/// failure is what there is to report. Getting this backwards is not cosmetic: a user whose
	/// <c>git add</c> failed would be told "Committing ... failed" and go looking at the wrong step.
	/// Pure, so it can be tested without an ImGui context.
	/// </remarks>
	internal static (string Description, GitResult Result) DescribeCommitOutcome(string repositoryLabel, GitCommitOutcome outcome)
	{
		Ensure.NotNull(outcome);

		return outcome.Committed is null
			? ($"Staging {repositoryLabel}", outcome.Staged)
			: ($"Committing {repositoryLabel}", outcome.Committed);
	}

	/// <summary>
	/// Pushes the current branch, reporting the result in the log panel.
	/// </summary>
	/// <param name="repo">The repository to push.</param>
	/// <remarks>
	/// A plain <c>push</c> with no refspec and no force. A rejection is a non-zero exit that
	/// <see cref="QueueGitLog"/> surfaces along with git's own explanation, rather than being
	/// swallowed. Credentials come from the platform credential helper, as everywhere else here.
	/// </remarks>
	private void PushRepo(GitRepository repo)
	{
		FullyQualifiedLocalRepoPath repoPath = repo.LocalPath;
		Task task = new(() => QueueGitLog($"Pushing {repo.RemotePath}", GitCli.Push(repoPath)));

		task.Start();
	}

	private void SwitchPage(FullyQualifiedGitHubRepoName baseRepo)
	{
		if (Options.Repos.TryGetValue(baseRepo, out GitRepository? repo))
		{
			_ = UpdateClonedStatus(repo);
			UpdateSimilarRepos(repo);
		}

		SwitchPage(baseRepo, new(), new());
	}

	private void SwitchPage(FullyQualifiedGitHubRepoName baseRepo, FullyQualifiedGitHubRepoName compareRepo) => SwitchPage(baseRepo, compareRepo, new());
	private void SwitchPage(FullyQualifiedGitHubRepoName baseRepo, FullyQualifiedGitHubRepoName compareRepo, RelativeFilePath compareFile)
	{
		Options.BaseRepo = baseRepo;
		Options.CompareRepo = compareRepo;
		Options.CompareFile = compareFile;
		if (compareRepo.IsEmpty())
		{
			SwitchRepoBrowserPath(baseRepo, new());
		}
		else
		{
			SwitchCompareBrowserPath(baseRepo, compareRepo, new());
		}

		QueueSaveOptions();
	}

	private void Tick(float dt)
	{
		DividerContainerCols.Tick(dt);

		if (OwnerPendingTokenPopup is not null)
		{
			GitHubOwnerName owner = OwnerPendingTokenPopup;
			OwnerPendingTokenPopup = null;
			PopupSetGitHubOwnerToken.Open(
				$"Set Token for {owner}",
				"Personal Access Token",
				credential => QueueLogIfAny(ApplyOwnerToken(owner, credential is global::ktsu.CredentialCache.CredentialWithToken withToken ? withToken.Token.ToString() : string.Empty)));
		}

		Clones.RefreshIfRequested(RefreshAfterClones);

		_ = PopupSetDevDirectory.ShowIfOpen();
		_ = PopupAddNewGitHubOwner.ShowIfOpen();
		_ = PopupSetGitHubOwnerToken.ShowIfOpen();
		_ = PopupConfirmPull.ShowIfOpen();
		_ = PopupCommitMessage.ShowIfOpen();

		FetchAllReposIfStale();
		SaveOptionsIfRequired();
	}

	private void ShowTopPanel(float dt)
	{
		// The divider draws each zone as its own child window, so this window is the whole top zone.
		// Marking it lets a picture of the application stop above the splitter and the log.
		Vector2 topPanelPosition = ImGui.GetWindowPos();
		ImGuiProbes.MarkRegion("TopPanel", topPanelPosition, topPanelPosition + ImGui.GetWindowSize());

		if (Options.Repos.TryGetValue(Options.BaseRepo, out GitRepository? repo))
		{
			ImGui.TextUnformatted($"Selected Repo: {Options.BaseRepo}");
			ImGui.TextUnformatted($"Local Path: {repo.LocalPath}");
			ImGui.TextUnformatted($"Remote Path: {repo.RemotePath}");

			ShowCollapsiblePanel($"Git Actions", () =>
			{
				if (!Options.ClonedRepos.ContainsValue(Options.BaseRepo))
				{
					// The button is hidden while its clone runs, and the page is refreshed by the next
					// tick, on the render thread, rather than by the clone.
					if (!Clones.IsInFlight(repo.LocalPath) && ImGui.Button("Clone", new Vector2(FieldWidth, 0)))
					{
						_ = Clones.TryRun(repo.LocalPath, MakeClone(repo.RemotePath, repo.LocalPath, QueueGitLog), out _);
					}
				}
				else
				{
					if (ImGui.Button("Open in GHD", new Vector2(FieldWidth, 0)))
					{
						_ = Launcher.TryOpen("github", repo.LocalPath, QueueLog, hideWindow: true);
					}

					ImGui.SameLine();
					if (ImGui.Button("Open in Explorer", new Vector2(FieldWidth, 0)))
					{
						_ = Launcher.TryOpen("explorer", repo.LocalPath, QueueLog);
					}

					//int fetchInterval = repo.MinFetchIntervalSeconds;
					//if (ImGuiWidgets.Knob("Min Fetch Interval", ref fetchInterval, 0, 300, 150))
					//{
					//	repo.MinFetchIntervalSeconds = fetchInterval;
					//}

					//ImGui.SameLine();

					//int timeUntilFetch = fetchInterval - (int)(DateTime.UtcNow - repo.LastFetchTime).TotalSeconds;
					//_ = ImGuiWidgets.Knob("Fetch In", ref timeUntilFetch, 0, 300, 150);

					if (ImGui.Button("Pull", new Vector2(FieldWidth, 0)))
					{
						PullRepoConfirmingUncommittedChanges(repo);
					}

					ImGui.SameLine();

					if (ImGui.Button("Commit", new Vector2(FieldWidth, 0)))
					{
						CommitRepoAfterConfirmation(repo);
					}

					ImGui.SameLine();

					if (ImGui.Button("Push", new Vector2(FieldWidth, 0)))
					{
						PushRepo(repo);
					}
				}
			});

			// One comparison feeds all three of these panels, and exactly one of them draws, so the
			// pending state is decided here rather than repeated inside each. Until the comparison
			// publishes there is nothing to show but the previous repository's answer, which is
			// worse than showing nothing.
			if (repo.SimilarReposPending)
			{
				ShowCollapsiblePanel($"Similar Repos", () => ImGui.TextUnformatted(PendingComparisonMessage));
			}
			else if (!Options.CompareFile.IsEmpty())
			{
				ShowCollapsiblePanel($"Compare File", () => ShowComparedFile(dt, repo));
			}
			else if (!Options.CompareRepo.IsEmpty())
			{
				ShowCollapsiblePanel($"Compare Repo", () => ShowComparedRepo(repo));
			}
			else
			{
				ShowCollapsiblePanel($"Repo Browser", ShowRepoBrowser);
				ShowCollapsiblePanel($"Similar Repos", () => ShowSimilarRepos(repo));
			}
		}
	}

	/// <summary>
	/// Makes the clone the Clone button runs in the background.
	/// </summary>
	/// <param name="remotePath">The repository to clone.</param>
	/// <param name="localPath">The folder to clone it into.</param>
	/// <param name="log">Records the result. Called from the thread the clone runs on.</param>
	/// <returns>The clone, which touches no UI state.</returns>
	internal static Action MakeClone(GitRemotePath remotePath, FullyQualifiedLocalRepoPath localPath, Action<string, GitResult> log) =>
		() => log($"Cloning {remotePath}", GitCli.Run("clone", remotePath.ToString(), localPath.ToString()));

	/// <summary>
	/// Records the clones that finished and refreshes the page only as far as they affect it.
	/// </summary>
	/// <param name="completed">The folders whose clones finished.</param>
	/// <remarks>
	/// Cloning takes a while, so another repository is often selected by the time a clone finishes.
	/// Refreshing only the selected repository left the cloned one out of
	/// <see cref="ProjectDirectorOptions.ClonedRepos"/>, so Fetch All, Pull All and the background fetch
	/// skipped it. The selected page is refreshed in full only when its own clone finished. Otherwise
	/// its comparison runs again, because every repository is its sibling and the new clone has files
	/// to compare, but its browse path and compare file are left where they are.
	/// </remarks>
	private void RefreshAfterClones(IReadOnlyList<FullyQualifiedLocalRepoPath> completed)
	{
		if (RecordCompletedClones(Options, completed))
		{
			QueueSaveOptions();
		}

		if (!Options.Repos.TryGetValue(Options.BaseRepo, out GitRepository? selected))
		{
			return;
		}

		if (completed.Contains(selected.LocalPath))
		{
			RefreshPage();
		}
		else
		{
			UpdateSimilarRepos(selected);
		}
	}

	/// <summary>
	/// Records, from disk, the clone status of the repositories in the folders whose clones finished.
	/// </summary>
	/// <param name="options">The options whose repositories and clones are updated.</param>
	/// <param name="completed">The folders whose clones finished, successfully or not.</param>
	/// <returns><see langword="true"/> if any repository's clone status changed.</returns>
	internal static bool RecordCompletedClones(ProjectDirectorOptions options, IEnumerable<FullyQualifiedLocalRepoPath> completed)
	{
		Ensure.NotNull(options);
		Ensure.NotNull(completed);

		HashSet<FullyQualifiedLocalRepoPath> folders = [.. completed];
		bool changed = false;
		foreach (GitRepository repo in options.Repos.Values.Where(repo => folders.Contains(repo.LocalPath)).ToArray())
		{
			changed |= UpdateClonedStatus(options, repo);
		}

		return changed;
	}

	private void RefreshPage()
	{
		if (Options.Repos.TryGetValue(Options.BaseRepo, out GitRepository? repo))
		{
			_ = UpdateClonedStatus(repo);
			UpdateSimilarRepos(repo);
		}

		SwitchPage(Options.BaseRepo, Options.CompareRepo, Options.CompareFile);
	}

	private void ShowBottomPanel(float dt)
	{
		if (ImGui.BeginChild("Log", new Vector2(0, 0), ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar))
		{
			LogQueue.ForEach(ImGui.TextUnformatted);

			// Follow new lines only from the bottom, so a user who scrolled up to read a failure
			// isn't dragged back down on the next frame.
			if (LogPanel.ShouldFollow(ImGui.GetScrollY(), ImGui.GetScrollMaxY()))
			{
				ImGui.SetScrollHereY(1);
			}
		}

		ImGui.EndChild();
		ImGuiProbes.MarkItem("Log");
	}

	private void ShowLeftPanel(float dt)
	{
		ImGui.TextUnformatted($"Dev Dir: {Options.DevDirectory}");

		if (ImGui.Button("Fetch All"))
		{
			FetchAllRepos();
		}

		ImGui.SameLine();
		bool pullAll = ImGui.Button("Pull All");
		ImGuiProbes.MarkItem("Pull All");
		if (pullAll)
		{
			PullAllRepos();
		}

		ShowOwners();
	}

	private void ShowRightPanel(float dt) => DividerContainerRows.Tick(dt);

	private void ShowCollapsiblePanel(string name, Action contentDelegate)
	{
		if (!Options.PanelStates.TryGetValue(name, out bool open))
		{
			open = true;
			Options.PanelStates[name] = open;
			QueueSaveOptions();
		}

		ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None;
		if (open)
		{
			flags |= ImGuiTreeNodeFlags.DefaultOpen;
		}

		bool wasOpen = open;
		bool expanded = ImGui.CollapsingHeader(name, flags);
		ImGuiProbes.MarkItem("panel", name);
		if (expanded)
		{
			// CollapsingHeader opens no ID scope of its own, so without this two panels drawing a widget
			// with the same label (each owner's ".github" row) would give both the same ID, and ImGui would
			// hand a click on the second to the first.
			ImGui.PushID(name);
			contentDelegate?.Invoke();
			ImGui.PopID();
			open = true;
		}
		else
		{
			open = false;
		}

		if (open != wasOpen)
		{
			Options.PanelStates[name] = open;
			QueueSaveOptions();
		}
	}

	private void ShowMenu()
	{
		bool fileMenuOpen = ImGui.BeginMenu("File");
		ImGuiProbes.MarkItem("menu/File");
		if (fileMenuOpen)
		{
			bool setDevDirectory = ImGui.MenuItem("Set Dev Directory");
			ImGuiProbes.MarkItem("menu/Set Dev Directory");
			if (setDevDirectory)
			{
				PopupSetDevDirectory.Open("Set Dev Directory?", "Set Dev Directory?", Options.DevDirectory, result =>
				{
					DevDirectoryInput.Apply(
						result,
						Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
						devDirectory =>
						{
							Options.DevDirectory = devDirectory;
							QueueSaveOptions();
						},
						refusal => QueueLog($"[{DateTimeOffset.Now}] Set Dev Directory: {refusal}"));
				});
			}

			if (ImGui.MenuItem("Explore Dev Directory", !string.IsNullOrEmpty(Options.DevDirectory)))
			{
				_ = Launcher.TryOpen("explorer.exe", Options.DevDirectory, QueueLog);
			}

			ImGui.Separator();

			bool addOwner = ImGui.MenuItem("Add New GitHub Owner");
			ImGuiProbes.MarkItem("menu/Add New GitHub Owner");
			if (addOwner)
			{
				PopupAddNewGitHubOwner.Open("New Owner Name?", "New Owner Name?", "ktsu-io", result =>
				{
					if (!string.IsNullOrEmpty(result))
					{
						GitHubOwnerName newName = GitHubOwnerName.Create<GitHubOwnerName>(result);
						_ = Options.GitHubOwners.Add(newName);
						SyncGitHubOwnerInfo(newName);
						DrainSecretStoreReport();
					}
				});
			}

			if (Options.GitHubOwners.Count > 0 && ImGui.BeginMenu("Set GitHub Owner Token"))
			{
				foreach (GitHubOwnerName owner in OwnersInDisplayOrder(Options.GitHubOwners))
				{
					if (ImGui.MenuItem(owner))
					{
						RequestOwnerToken(owner);
					}
				}

				ImGui.EndMenu();
			}

			ImGui.Separator();

			if (ImGui.MenuItem("Exit"))
			{
				ImGuiApp.Stop();
			}

			ImGui.EndMenu();
		}

		if (ImGui.BeginMenu("Scan"))
		{
			if (ImGui.MenuItem("Dev Dir"))
			{
				ScanDevDirectoryForOwnersAndRepos();
			}

			if (ImGui.MenuItem("GitHub Owners"))
			{
				ScanRemoteAccountsForRepos();
			}

			ImGui.EndMenu();
		}
	}

	private void ShowOwners()
	{
		foreach (GitHubOwnerName owner in OwnersInDisplayOrder(Options.GitHubOwners))
		{
			ShowCollapsiblePanel(owner, () => ShowRepos(owner));
		}
	}

	private void ShowRepos(GitHubOwnerName owner)
	{
		foreach ((FullyQualifiedGitHubRepoName repoName, GitRepository repo) in Options.Repos.OrderBy(r => r.Key))
		{
			if (repo is GitHubRepository gitHubRepo)
			{
				if (gitHubRepo.OwnerName == owner)
				{
					bool isCloned = Options.ClonedRepos.ContainsKey(repo.LocalPath);
					ImGuiWidgets.ColorIndicator(Palette.Basic.Green, isCloned);
					ImGui.SameLine();
					bool isSelected = Options.BaseRepo == repoName;
					bool clicked = ImGui.Selectable(gitHubRepo.RepoName, ref isSelected);
					ImGuiProbes.MarkItem("repo", repoName);
					if (clicked)
					{
						SwitchPage(repoName);
					}
				}
			}
			else
			{
				_ = ImGui.Selectable(((string)repo.LocalPath).RemovePrefix(Options.DevDirectory + "\\"));
			}
		}
	}

	private void SyncGitHubOwnerInfo(GitHubOwnerName owner)
	{
		if (SyncOwner(GitHubClient, Options, owner, TokenStorage.ReadOwnerToken(owner), QueueLog))
		{
			QueueSaveOptions();
		}
	}

	/// <summary>
	/// Reads one owner from GitHub and records its account and repositories in the options.
	/// </summary>
	/// <param name="client">The client every owner shares.</param>
	/// <param name="options">The options the owner and its repositories are recorded in.</param>
	/// <param name="owner">The owner to read.</param>
	/// <param name="ownerToken">That owner's own token from the secret store, empty if it has none.</param>
	/// <param name="log">Receives the reason when the owner is skipped.</param>
	/// <returns>Whether the options changed and should be saved.</returns>
	/// <remarks>
	/// The client's credentials are assigned for every owner, including one with no token of its own
	/// and one that was only just added, or the previous owner's identity carries into this one. An
	/// owner GitHub refuses is logged and left as it was, so a scan carries on with the next owner.
	/// The owner's clone status is refreshed here rather than by the caller, so every path that adds
	/// repositories, Add New GitHub Owner included, records the ones already cloned under the dev directory. Without
	/// it they showed as not cloned and Fetch All, Pull All and the background fetch skipped them.
	/// </remarks>
	internal static bool SyncOwner(GitHubClient client, ProjectDirectorOptions options, GitHubOwnerName owner, GitHubToken ownerToken, Action<string> log)
	{
		Ensure.NotNull(options);
		Ensure.NotNull(log);

		ApplyCredentials(client, owner, ownerToken, options.GitHubLogin, options.GitHubToken);

		OwnerFetchResult fetched = FetchOwner(client, owner);
		if (fetched.Failure is not null)
		{
			log($"[{DateTimeOffset.Now}] Skipped GitHub owner {owner}: {fetched.Failure}");
			return false;
		}

		options.GitHubOwnerInfo[owner] = fetched.Owner!;
		MergeRemoteRepos(options.Repos, options.DevDirectory, owner, fetched.Repos);
		foreach (GitRepository repo in options.Repos.Values.Where(repo => repo is GitHubRepository gitHubRepo && gitHubRepo.OwnerName == owner).ToArray())
		{
			_ = UpdateClonedStatus(options, repo);
		}

		return true;
	}

	/// <summary>
	/// What asking GitHub about one owner returned.
	/// </summary>
	/// <param name="Owner">The owner's account, or <see langword="null"/> when the lookup failed.</param>
	/// <param name="Repos">The owner's repositories, empty when the lookup failed.</param>
	/// <param name="Failure">Why the owner could not be read, or <see langword="null"/> when it was.</param>
	internal sealed record OwnerFetchResult(User? Owner, IReadOnlyList<Repository> Repos, string? Failure);

	/// <summary>
	/// Reads one owner's account and repositories, answering a failure rather than throwing it.
	/// </summary>
	/// <param name="client">The client to ask, already carrying this owner's credentials.</param>
	/// <param name="owner">The owner to read.</param>
	/// <returns>The account and repositories, or the reason they could not be read.</returns>
	/// <remarks>
	/// Both callers run on the render thread, inside a menu or popup callback, so anything thrown here
	/// ends the scan partway and takes the window down with it. An owner that was renamed or deleted,
	/// a revoked token, an exhausted rate limit and being offline are all ordinary, and each one is
	/// answered here so the caller can log it and move on to the next owner. The calls use
	/// <c>GetAwaiter().GetResult()</c> rather than <c>.Result</c>, which wraps the failure in an
	/// <see cref="AggregateException"/> that an <see cref="ApiException"/> handler never matches.
	/// </remarks>
	internal static OwnerFetchResult FetchOwner(IGitHubClient client, GitHubOwnerName owner)
	{
		Ensure.NotNull(client);
		Ensure.NotNull(owner);

		try
		{
			User ownerInfo = client.User.Get(owner).GetAwaiter().GetResult();
			IEnumerable<Repository> remoteRepos = client.Repository.GetAllForUser(owner).GetAwaiter().GetResult();

			if (ownerInfo.Type == AccountType.Organization)
			{
				remoteRepos = remoteRepos.Concat(client.Repository.GetAllForOrg(owner).GetAwaiter().GetResult());
			}

			return new(ownerInfo, [.. remoteRepos], null);
		}
		catch (Exception e) when (e is ApiException or HttpRequestException)
		{
			return new(null, [], e.Message);
		}
	}

	/// <summary>
	/// Records an owner's repositories, as listed by <see cref="FetchOwner"/>, in the known repositories.
	/// </summary>
	/// <param name="repos">The known repositories, updated in place.</param>
	/// <param name="devDirectory">The dev directory a repository not yet cloned is placed under.</param>
	/// <param name="owner">The owner the repositories were listed for.</param>
	/// <param name="remoteRepos">The owner's repositories.</param>
	internal static void MergeRemoteRepos(Dictionary<FullyQualifiedGitHubRepoName, GitRepository> repos, AbsoluteDirectoryPath devDirectory, GitHubOwnerName owner, IEnumerable<Repository> remoteRepos)
	{
		Ensure.NotNull(repos);
		Ensure.NotNull(devDirectory);
		Ensure.NotNull(remoteRepos);

		foreach (Repository remoteRepo in remoteRepos)
		{
			FullyQualifiedGitHubRepoName repoName = GetFullyQualifiedRepoName(remoteRepo);
			FullyQualifiedLocalRepoPath localPath = ChooseSyncedLocalPath(
				repos,
				repoName,
				MakeFullyQualifyLocalRepoPath(devDirectory / RelativeDirectoryPath.Create<RelativeDirectoryPath>(remoteRepo.FullName)));
			GitRepository? repo = GitRepository.Create(GitRemotePath.Create<GitRemotePath>(remoteRepo.CloneUrl), localPath);
			if (repo is not null)
			{
				repos[repoName] = repo;
				if (repo is GitHubRepository gitHubRepo)
				{
					// The key above is GitHub's own spelling of the owner, so the owner name is too. GitHub
					// logins are case-insensitive, so the owner as typed (or as a clone's remote spells it)
					// can differ in case, and every name rebuilt from it would then miss the key (#451).
					string? login = remoteRepo.Owner?.Login;
					gitHubRepo.OwnerName = string.IsNullOrEmpty(login) ? owner : GitHubOwnerName.Create<GitHubOwnerName>(login);
					gitHubRepo.RepoName = GitHubRepoName.Create<GitHubRepoName>(remoteRepo.Name);
				}
				else
				{
					throw new InvalidOperationException("Only GitHub Repos are supported at this time");
				}
			}
		}
	}

	private void UpdateClonedStatus()
	{
		if (UpdateClonedStatus(Options))
		{
			QueueSaveOptions();
		}
	}

	/// <summary>
	/// Records, from disk, which of the known repositories are cloned.
	/// </summary>
	/// <param name="options">The options whose repositories are checked and whose clones are updated.</param>
	/// <returns><see langword="true"/> if any repository's clone status changed.</returns>
	internal static bool UpdateClonedStatus(ProjectDirectorOptions options)
	{
		Ensure.NotNull(options);

		bool changed = false;
		foreach ((FullyQualifiedGitHubRepoName _, GitRepository repo) in options.Repos)
		{
			changed |= UpdateClonedStatus(options, repo);
		}

		changed |= PruneStaleClonedRepos(options.ClonedRepos, options.Repos);
		return changed;
	}

	/// <summary>
	/// Chooses where a repository listed by a GitHub owner scan lives on disk.
	/// </summary>
	/// <param name="repos">The repositories already known.</param>
	/// <param name="repoName">The repository the scan listed.</param>
	/// <param name="conventionalPath">Where the scan would put it: <c>&lt;dev&gt;/&lt;owner&gt;/&lt;repo&gt;</c>.</param>
	/// <returns>
	/// The path the repository is already cloned at, if it is known and cloned, otherwise
	/// <paramref name="conventionalPath"/>.
	/// </returns>
	/// <remarks>
	/// Scan Dev Dir records a clone wherever it found it, often directly under the dev directory, and
	/// adds the clone's owner to the owners it scans. An owner scan that then replaced the path with
	/// the conventional one pointed the repository at a folder that does not exist, so every fetch of
	/// it failed and its git actions acted on nothing.
	/// </remarks>
	internal static FullyQualifiedLocalRepoPath ChooseSyncedLocalPath(
		IReadOnlyDictionary<FullyQualifiedGitHubRepoName, GitRepository> repos,
		FullyQualifiedGitHubRepoName repoName,
		FullyQualifiedLocalRepoPath conventionalPath)
	{
		Ensure.NotNull(repos);

		return repos.TryGetValue(repoName, out GitRepository? existing)
			&& !string.IsNullOrEmpty(existing.LocalPath)
			&& GitCli.IsRepository(existing.LocalPath)
			? existing.LocalPath
			: conventionalPath;
	}

	/// <summary>
	/// Removes the clones recorded at a path their repository no longer points at.
	/// </summary>
	/// <param name="clonedRepos">The recorded clones, keyed by path.</param>
	/// <param name="repos">The repositories they belong to.</param>
	/// <returns><see langword="true"/> if any entry was removed.</returns>
	/// <remarks>
	/// Cloned status is otherwise updated only by walking <paramref name="repos"/> at each
	/// repository's current path, so an entry left at an old path is never visited and outlives the
	/// change that moved its repository.
	/// </remarks>
	internal static bool PruneStaleClonedRepos(
		Dictionary<FullyQualifiedLocalRepoPath, FullyQualifiedGitHubRepoName> clonedRepos,
		IReadOnlyDictionary<FullyQualifiedGitHubRepoName, GitRepository> repos)
	{
		Ensure.NotNull(clonedRepos);
		Ensure.NotNull(repos);

		List<FullyQualifiedLocalRepoPath> stale = [.. clonedRepos
			.Where(entry => !repos.TryGetValue(entry.Value, out GitRepository? repo) || repo.LocalPath != entry.Key)
			.Select(entry => entry.Key)];

		foreach (FullyQualifiedLocalRepoPath path in stale)
		{
			_ = clonedRepos.Remove(path);
		}

		return stale.Count > 0;
	}

	private bool UpdateClonedStatus(GitRepository repo) => UpdateClonedStatus(Options, repo);

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0045:Convert to conditional expression", Justification = "<Pending>")]
	private static bool UpdateClonedStatus(ProjectDirectorOptions options, GitRepository repo)
	{
		FullyQualifiedLocalRepoPath repoPath = repo.LocalPath;
		bool wasCloned = options.ClonedRepos.ContainsKey(repoPath);
		bool isCloned = GitCli.IsRepository(repoPath);

		if (isCloned)
		{
			if (repo is GitHubRepository gitHubRepo)
			{
				options.ClonedRepos[repoPath] = GetFullyQualifiedRepoName(gitHubRepo.OwnerName, gitHubRepo.RepoName);
			}
			else
			{
				throw new InvalidOperationException("Only GitHub Repos are supported at this time");
			}
		}
		else
		{
			_ = options.ClonedRepos.Remove(repoPath);
		}

		return wasCloned != isCloned;
	}

	private static FullyQualifiedGitHubRepoName GetFullyQualifiedRepoName(Repository repo) => FullyQualifiedGitHubRepoName.Create<FullyQualifiedGitHubRepoName>(repo.FullName.Replace('/', '.'));
	private static FullyQualifiedGitHubRepoName GetFullyQualifiedRepoName(GitHubOwnerName ownerName, GitHubRepoName repoName) => FullyQualifiedGitHubRepoName.Create<FullyQualifiedGitHubRepoName>($"{ownerName}.{repoName}");

	/// <summary>
	/// Walks <paramref name="root"/> for <c>.git</c> directories, skipping any directory that cannot
	/// be read rather than abandoning the rest of the tree.
	/// </summary>
	/// <param name="root">The directory to walk.</param>
	/// <param name="listDirectories">
	/// Lists the immediate subdirectories of one directory. Defaults to <see cref="Directory.GetDirectories(string)"/>;
	/// the tests substitute a lister that denies a chosen directory, which is the one thing a test cannot
	/// arrange through the file system itself when it runs as a user that bypasses permission checks.
	/// </param>
	/// <remarks>
	/// The recursive form of <see cref="Directory.EnumerateDirectories(string, string, SearchOption)"/>
	/// leaves <see cref="EnumerationOptions.IgnoreInaccessible"/> off, and it is lazy, so one
	/// permission-denied folder anywhere under the dev directory throws part way through the walk and
	/// takes every repository that would have been found after it along with it. A dev directory
	/// realistically holds package caches, build output and IDE metadata, so such a folder is ordinary
	/// rather than exotic. Listing a level at a time keeps a refusal local to the directory that
	/// raised it.
	/// Descending stops at a <c>.git</c> directory, whose contents are git's own storage and hold no
	/// further working trees.
	/// </remarks>
	internal static IEnumerable<string> EnumerateGitDirectories(string root, Func<string, string[]>? listDirectories = null)
	{
		listDirectories ??= Directory.GetDirectories;

		Stack<string> pending = new();
		pending.Push(root);

		while (pending.Count > 0)
		{
			string current = pending.Pop();
			string[] subdirectories;

			try
			{
				subdirectories = listDirectories(current);
			}
			catch (UnauthorizedAccessException)
			{
				// The process cannot read this directory; the rest of the tree is still worth walking.
				continue;
			}
			catch (IOException)
			{
				// Covers a directory removed mid-walk, a dead junction, and an unreadable volume.
				continue;
			}

			foreach (string subdirectory in subdirectories)
			{
				// Matched without regard to case because that is what the previous pattern match did
				// on Windows, which is where this application primarily runs.
				if (string.Equals(Path.GetFileName(subdirectory), ".git", StringComparison.OrdinalIgnoreCase))
				{
					yield return subdirectory;
				}
				else
				{
					pending.Push(subdirectory);
				}
			}
		}
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "<Pending>")]
	private void ScanDevDirectoryForOwnersAndRepos()
	{
		// scan the dev directory for git repos and when we find one we add the owner to the list of owners and the repo to the list of repos
		IEnumerable<string> gitDirs = EnumerateGitDirectories(Options.DevDirectory);
		foreach (string gitDir in gitDirs)
		{
			// The working tree is the parent of the .git directory, so there is nothing to ask git
			// for here. Enumerating directories already skips worktrees and submodules, where .git
			// is a file rather than a directory.
			string workingDirectory = Directory.GetParent(gitDir)?.FullName ?? string.Empty;
			if (!GitCli.IsRepository(workingDirectory))
			{
				continue;
			}

			string originUrl = GitCli.GetRemoteUrl(workingDirectory, "origin");
			if (string.IsNullOrEmpty(originUrl))
			{
				// A repository with no origin has no remote to track against.
				continue;
			}

			FullyQualifiedLocalRepoPath localPath = MakeFullyQualifyLocalRepoPath(AbsoluteDirectoryPath.Create<AbsoluteDirectoryPath>(workingDirectory));
			GitRemotePath remoteUrl = GitRemotePath.Create<GitRemotePath>(originUrl);

			if (!GitHubRepository.TryParseRemote(originUrl, out string owner, out string name))
			{
				QueueLog($"[{DateTimeOffset.Now}] Skipped {workingDirectory}: origin {originUrl} is not a GitHub repository");
				continue;
			}

			try
			{
				GitRepository? repo = GitRepository.Create(remoteUrl, localPath);
				if (repo is GitHubRepository gitHubRepo)
				{
					GitHubRepoName repoName = GitHubRepoName.Create<GitHubRepoName>(name);
					GitHubOwnerName ownerName = GitHubOwnerName.Create<GitHubOwnerName>(owner);
					FullyQualifiedGitHubRepoName repoFullName = GetFullyQualifiedRepoName(ownerName, repoName);
					Options.Repos[repoFullName] = gitHubRepo;
					gitHubRepo.OwnerName = ownerName;
					gitHubRepo.RepoName = repoName;
					_ = Options.GitHubOwners.Add(gitHubRepo.OwnerName);
				}
			}
			catch (NotSupportedException)
			{
				// skip non-git repos
			}
		}

		UpdateClonedStatus();
	}

	/// <summary>
	/// Chooses the credentials one owner is scanned with.
	/// </summary>
	/// <param name="owner">The owner about to be scanned.</param>
	/// <param name="pat">That owner's own personal access token, empty if it has none.</param>
	/// <param name="login">The globally configured login, empty if there is none.</param>
	/// <param name="token">The globally configured token, empty if there is none.</param>
	/// <returns>
	/// The owner's own token where it has one, otherwise the global login where there is one,
	/// otherwise <see cref="Credentials.Anonymous"/>.
	/// </returns>
	/// <remarks>
	/// The answer has to be total. <see cref="Octokit.GitHubClient.Credentials"/> is one mutable
	/// property on a client shared by every owner in the scan, so an owner that leaves it alone is
	/// not scanned anonymously -- it is scanned as whoever was set last. A PAT configured for one
	/// owner therefore carried into the next owner that had none, which misses that owner's own
	/// private repositories and answers anything needing its auth with an
	/// <see cref="ApiException"/> that the caller swallows, leaving the repositories missing with
	/// no indication why.
	/// </remarks>
	internal static Credentials ChooseCredentials(GitHubOwnerName owner, GitHubToken pat, GitHubLogin login, GitHubToken token)
	{
		if (!string.IsNullOrEmpty(pat))
		{
			return new Credentials(owner, pat);
		}

		return !string.IsNullOrEmpty(login) && !string.IsNullOrEmpty(token)
			? new Credentials(login, token)
			: Credentials.Anonymous;
	}

	/// <summary>
	/// Points the shared client at the credentials one owner is scanned with.
	/// </summary>
	/// <param name="client">The client every owner in the scan shares.</param>
	/// <param name="owner">The owner about to be scanned.</param>
	/// <param name="pat">That owner's own personal access token, empty if it has none.</param>
	/// <param name="login">The globally configured login, empty if there is none.</param>
	/// <param name="token">The globally configured token, empty if there is none.</param>
	/// <remarks>
	/// Assigned for every owner, including one with no credentials of its own, so that the previous
	/// owner's identity cannot carry into this one. That is the whole of the rule, and it is here
	/// rather than inline in the loop so a test can watch one client across two owners, which is the
	/// shape the defect actually had.
	/// </remarks>
	internal static void ApplyCredentials(GitHubClient client, GitHubOwnerName owner, GitHubToken pat, GitHubLogin login, GitHubToken token)
	{
		Ensure.NotNull(client);
		client.Credentials = ChooseCredentials(owner, pat, login, token);
	}

	private void ScanRemoteAccountsForRepos()
	{
		foreach (GitHubOwnerName owner in Options.GitHubOwners.ToArray())
		{
			SyncGitHubOwnerInfo(owner);
		}

		DrainSecretStoreReport();

		UpdateClonedStatus();
	}

	private static FullyQualifiedLocalRepoPath MakeFullyQualifyLocalRepoPath(AbsoluteDirectoryPath localPath) => FullyQualifiedLocalRepoPath.Create<FullyQualifiedLocalRepoPath>(Path.GetFullPath(localPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

	/// <summary>
	/// Compares a repository against every sibling, on a background task.
	/// </summary>
	/// <remarks>
	/// This runs a pair of git subprocesses and a whole-file diff per sibling, so at the "dozens of
	/// sibling repositories" this tool is for it is far too much work to do between frames. Fetch,
	/// pull, push and clone all background their git calls for the same reason; this path did not,
	/// and it sits on the most frequent interaction there is, selecting a repository.
	/// </remarks>
	private void UpdateSimilarRepos(GitRepository repo) => _ = CompareSiblingsAsync(repo, Options.Repos.Values, QueueLog);

	/// <summary>
	/// Pairs each sibling of <paramref name="repo"/> with the name a comparison is keyed by.
	/// </summary>
	/// <param name="repo">The repository being compared, which is not its own sibling.</param>
	/// <param name="repos">Every known repository.</param>
	/// <returns>The siblings, paired with their fully qualified names.</returns>
	/// <exception cref="InvalidOperationException">A repository that is not a GitHub repository.</exception>
	/// <remarks>
	/// Called before the background task starts rather than inside it, so the work never enumerates
	/// <c>Options.Repos</c> while the UI can add to or remove from it, and so the unsupported-repository
	/// throw lands on the calling thread where it is still observable rather than on a task nobody awaits.
	/// </remarks>
	internal static Collection<KeyValuePair<FullyQualifiedGitHubRepoName, GitRepository>> PairSiblings(GitRepository repo, IEnumerable<GitRepository> repos)
	{
		Ensure.NotNull(repos);

		Collection<KeyValuePair<FullyQualifiedGitHubRepoName, GitRepository>> others = [];
		foreach (GitRepository otherRepo in repos.Where(otherRepo => repo != otherRepo))
		{
			others.Add(otherRepo is GitHubRepository gitHubRepo
				? new(GetFullyQualifiedRepoName(gitHubRepo.OwnerName, gitHubRepo.RepoName), otherRepo)
				: throw new InvalidOperationException("Only GitHub Repos are supported at this time"));
		}

		return others;
	}

	/// <summary>
	/// Starts a comparison of a repository against every sibling, on a background task.
	/// </summary>
	/// <param name="repo">The repository to compare.</param>
	/// <param name="repos">Every known repository.</param>
	/// <param name="log">Reports the finished comparison, on the background thread.</param>
	/// <returns>The task running the comparison, so a caller that cares can wait for it.</returns>
	/// <remarks>
	/// The comparison runs a pair of git subprocesses and a whole-file diff per sibling, so at the
	/// "dozens of sibling repositories" this tool is for it is far too much work to do between
	/// frames. Fetch, pull, push and clone all background their git calls for the same reason; this
	/// path did not, and it sits on the most frequent interaction there is, selecting a repository.
	/// The render thread discards the task, but returning it keeps the work observable.
	/// </remarks>
	internal static Task CompareSiblingsAsync(GitRepository repo, IEnumerable<GitRepository> repos, Action<string> log)
	{
		Ensure.NotNull(repo);
		Ensure.NotNull(log);

		Collection<KeyValuePair<FullyQualifiedGitHubRepoName, GitRepository>> others = PairSiblings(repo, repos);

		int token = repo.RequestSimilarRepoDiffs();
		Task task = new(() =>
		{
			Dictionary<FullyQualifiedGitHubRepoName, Dictionary<RelativeFilePath, DiffResult>> diffs;
			try
			{
				diffs = DiffAgainstAll(repo, others, log);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
			{
				// Nothing observes this task, so a throw out of it would leave the panels on
				// "Comparing repositories..." for good. Publishing an empty answer ends the pending
				// state, and the log says why there is nothing to show.
				if (repo.TryApplySimilarRepoDiffs(token, []))
				{
					log($"[{DateTimeOffset.Now}] Comparing {repo.RemotePath} failed: {e.Message}");
				}

				return;
			}

			if (repo.TryApplySimilarRepoDiffs(token, diffs))
			{
				log($"[{DateTimeOffset.Now}] Compared {repo.RemotePath} against {others.Count} other {(others.Count == 1 ? "repository" : "repositories")}");
			}
		});

		task.Start();
		return task;
	}

	/// <summary>
	/// Compares one repository against a set of siblings, returning the diffs keyed by sibling.
	/// </summary>
	/// <param name="repo">The repository every sibling is compared against.</param>
	/// <param name="others">The siblings, paired with the names to key the result by.</param>
	/// <param name="log">Reports each shared file that could not be read and so was left out.</param>
	/// <returns>The diffs for each sibling.</returns>
	/// <remarks>
	/// The base repository's tracked-file list is read once for the whole run rather than once per
	/// sibling, which is what <c>DiffRepos</c> used to do. Across N siblings that is N + 1 calls to
	/// <c>git ls-files</c> where there were 2N, and the list cannot go stale mid-run because it does
	/// not outlive one.
	/// </remarks>
	internal static Dictionary<FullyQualifiedGitHubRepoName, Dictionary<RelativeFilePath, DiffResult>> DiffAgainstAll(
		GitRepository repo,
		IEnumerable<KeyValuePair<FullyQualifiedGitHubRepoName, GitRepository>> others,
		Action<string>? log = null)
	{
		Collection<string> trackedFiles = GitCli.IsRepository(repo.LocalPath)
			? GitCli.ListTrackedFiles(repo.LocalPath)
			: [];

		Dictionary<FullyQualifiedGitHubRepoName, Dictionary<RelativeFilePath, DiffResult>> diffs = [];
		foreach ((FullyQualifiedGitHubRepoName otherRepoName, GitRepository otherRepo) in others)
		{
			diffs[otherRepoName] = DiffRepos(repo, trackedFiles, otherRepo, log);
		}

		return diffs;
	}

	private static Dictionary<RelativeFilePath, DiffResult> DiffRepos(GitRepository repoA, IEnumerable<string> trackedFilesA, GitRepository repoB, Action<string>? log)
	{
		Dictionary<RelativeFilePath, DiffResult> diffs = [];

		if (repoA == repoB || !GitCli.IsRepository(repoA.LocalPath) || !GitCli.IsRepository(repoB.LocalPath))
		{
			return diffs;
		}

		Collection<string> matches = trackedFilesA
			.Intersect(GitCli.ListTrackedFiles(repoB.LocalPath))
			.ToCollection();

		foreach (string match in matches)
		{
			// A submodule's gitlink is tracked but is a directory on disk, as is a tracked link to
			// one. Neither has content to diff, so the pair is left out rather than read.
			if (!TryReadTrackedFile(repoA.LocalPath, match, out TrackedFile file, out string? reason)
				|| !TryReadTrackedFile(repoB.LocalPath, match, out TrackedFile otherFile, out reason))
			{
				if (reason is not null)
				{
					log?.Invoke($"[{DateTimeOffset.Now}] Left {match} out of the comparison with {repoB.RemotePath}: {reason}");
				}

				continue;
			}

			DiffResult? diff = DiffTrackedFiles(file, otherFile);
			if (diff is not null)
			{
				diffs[RelativeFilePath.Create<RelativeFilePath>(match)] = diff;
			}
		}

		return diffs;
	}

	/// <summary>
	/// One side of a shared file: its text, or its bytes when it is binary.
	/// </summary>
	/// <param name="Text">The file's text, or empty when it is binary, missing or unreadable.</param>
	/// <param name="Binary">The file's bytes when it is binary, otherwise <see langword="null"/>.</param>
	private readonly record struct TrackedFile(string Text, byte[]? Binary);

	/// <summary>
	/// Line-diffs two sides of a shared file, or decides that the pair has no line diff.
	/// </summary>
	/// <param name="file">The base repository's side.</param>
	/// <param name="otherFile">The sibling's side.</param>
	/// <returns>
	/// The line diff of two text files; an empty diff for two byte-identical binaries, so they count
	/// as exact duplicates; or <see langword="null"/> when either side is binary and they differ.
	/// </returns>
	/// <remarks>
	/// A line diff of a binary offers take arrows, and a take rebuilds the file from decoded lines,
	/// which corrupts it. A differing binary is therefore left out of the comparison rather than given
	/// blocks, and a binary paired with a text file is never line-diffed either.
	/// </remarks>
	private static DiffResult? DiffTrackedFiles(TrackedFile file, TrackedFile otherFile)
	{
		if (file.Binary is null && otherFile.Binary is null)
		{
			return Differ.Instance.CreateLineDiffs(file.Text, otherFile.Text, ignoreWhitespace: false, ignoreCase: false);
		}

		return file.Binary is not null && otherFile.Binary is not null && file.Binary.AsSpan().SequenceEqual(otherFile.Binary)
			? new([], [], [])
			: null;
	}

	/// <summary>
	/// Reads a tracked file from a working tree, treating anything missing on disk as empty. A file
	/// can be tracked and still be absent, and a diff against nothing is the useful answer.
	/// </summary>
	/// <param name="repoPath">The working tree.</param>
	/// <param name="relativePath">The tracked path, relative to <paramref name="repoPath"/>.</param>
	/// <param name="contents">
	/// The file's text, or its bytes when <see cref="BinaryFiles.IsBinary"/> says it is binary. Empty
	/// text when it is missing or cannot be read.
	/// </param>
	/// <param name="reason">
	/// Why an existing file could not be read, or <see langword="null"/> when there is nothing to
	/// report: the file was read, was missing, or is a directory.
	/// </param>
	/// <returns>Whether there is file content to diff, which a directory never has.</returns>
	/// <remarks>
	/// Every failure is answered rather than thrown. The whole-repository comparison runs on a task
	/// nobody observes, and the single-file re-diff runs on the render thread.
	/// </remarks>
	private static bool TryReadTrackedFile(string repoPath, string relativePath, out TrackedFile contents, out string? reason)
	{
		contents = new(string.Empty, null);
		reason = null;

		string fullPath = Path.Join(repoPath, relativePath);
		if (Directory.Exists(fullPath))
		{
			return false;
		}

		try
		{
			byte[] bytes = File.ReadAllBytes(fullPath);
			if (BinaryFiles.IsBinary(bytes))
			{
				contents = new(string.Empty, bytes);
				return true;
			}

			// Decoded the way File.ReadAllText decodes: UTF-8 unless a byte order mark says otherwise.
			using StreamReader reader = new(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
			contents = new(reader.ReadToEnd(), null);
			return true;
		}
		catch (FileNotFoundException)
		{
			return true;
		}
		catch (DirectoryNotFoundException)
		{
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			reason = e.Message;
			return false;
		}
	}

	private static TrackedFile ReadFileOrEmpty(string repoPath, string relativePath)
	{
		_ = TryReadTrackedFile(repoPath, relativePath, out TrackedFile contents, out _);
		return contents;
	}

	/// <summary>
	/// Looks up one file's diff against a sibling repository.
	/// </summary>
	/// <param name="repo">The base repository holding the comparison.</param>
	/// <param name="otherRepoName">The sibling to compare against.</param>
	/// <param name="filePath">The file whose diff is wanted.</param>
	/// <returns>The diff, or <see langword="null"/> when none has been computed.</returns>
	/// <remarks>
	/// Every caller of this is a render path, and a comparison now runs in the background, so there
	/// is a window in which no diff exists yet. Asking rather than indexing is what keeps a refresh
	/// from taking the window down while the user is looking at a file.
	/// </remarks>
	internal static DiffResult? FindDiff(GitRepository repo, FullyQualifiedGitHubRepoName otherRepoName, RelativeFilePath filePath)
	{
		Ensure.NotNull(repo);

		return repo.SimilarRepoDiffs.TryGetValue(otherRepoName, out Dictionary<RelativeFilePath, DiffResult>? diffs)
			&& diffs.TryGetValue(filePath, out DiffResult? found)
				? found
				: null;
	}

	private static DiffResult? DiffSingleFile(GitRepository repoA, GitRepository repoB, RelativeFilePath filePath)
	{
		if (repoA == repoB || !GitCli.IsRepository(repoA.LocalPath) || !GitCli.IsRepository(repoB.LocalPath))
		{
			return new([], [], []);
		}

		return DiffTrackedFiles(ReadFileOrEmpty(repoA.LocalPath, filePath), ReadFileOrEmpty(repoB.LocalPath, filePath));
	}

	/// <summary>
	/// Re-diffs one file after its content changed, leaving the rest of the comparison alone.
	/// </summary>
	/// <param name="repoA">The base repository holding the comparison.</param>
	/// <param name="repoB">The sibling the file is compared against.</param>
	/// <param name="filePath">The file to re-diff.</param>
	internal static void RefreshFileDiff(GitRepository repoA, GitRepository repoB, RelativeFilePath filePath)
	{
		DiffResult? diff = DiffSingleFile(repoA, repoB, filePath);
		if (repoB is GitHubRepository gitHubRepo)
		{
			FullyQualifiedGitHubRepoName otherRepoName = GetFullyQualifiedRepoName(gitHubRepo.OwnerName, gitHubRepo.RepoName);

			// A whole-repository comparison can publish between the frame deciding to draw this
			// file and the button being pressed, replacing the dictionary this was about to write
			// into. The new comparison already read the file from disk, so dropping this update is
			// the right answer rather than reinstating an entry that run left out.
			if (repoA.SimilarRepoDiffs.TryGetValue(otherRepoName, out Dictionary<RelativeFilePath, DiffResult>? diffs))
			{
				// A file that has become a differing binary has no line diff, and is left out the
				// way a whole comparison leaves it out.
				if (diff is null)
				{
					_ = diffs.Remove(filePath);
				}
				else
				{
					diffs[filePath] = diff;
				}
			}
		}
		else
		{
			throw new InvalidOperationException("Only GitHub Repos are supported at this time");
		}
	}

	private void ShowSimilarRepos(GitRepository repo)
	{
		IEnumerable<FullyQualifiedGitHubRepoName> sortedRepos = repo.SimilarRepoDiffs
			.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Sum(x => x.Value.DiffBlocks.Sum(y => y.InsertCountB + y.DeleteCountA) > 0 ? 30 : 70))
			.OrderByDescending(kvp => kvp.Value)
			.Select(kvp => kvp.Key);

		if (ImGui.BeginTable("SimilarRepos", 3, ImGuiTableFlags.Borders))
		{
			ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch, 40);
			ImGui.TableSetupColumn("Similar", ImGuiTableColumnFlags.None, 3);
			ImGui.TableSetupColumn("Exact", ImGuiTableColumnFlags.None, 3);
			ImGui.TableHeadersRow();

			foreach (FullyQualifiedGitHubRepoName? otherRepoName in sortedRepos)
			{
				int numExactDuplicates = repo.SimilarRepoDiffs[otherRepoName]
					.Count(kvp => kvp.Value.DiffBlocks.Count == 0);

				int numMatches = repo.SimilarRepoDiffs[otherRepoName].Count;

				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					_ = ImGui.Selectable(otherRepoName, selected: false, ImGuiSelectableFlags.SpanAllColumns);
					ImGuiProbes.MarkItem("similar", otherRepoName);
					if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
					{
						SwitchPage(Options.BaseRepo, otherRepoName);
					}
				}

				if (ImGui.TableNextColumn())
				{
					ImGui.TextUnformatted($"{numMatches}");
				}

				if (ImGui.TableNextColumn())
				{
					ImGui.TextUnformatted($"{numExactDuplicates}");
				}
			}
		}

		ImGui.EndTable();
	}

	private void ShowComparedRepo(GitRepository repo)
	{
		if (ImGui.ArrowButton("Back", ImGuiDir.Left))
		{
			Options.CompareRepo = new();
			return;
		}

		ImGui.SameLine();
		ImGui.TextUnformatted($"Comparing {Options.BaseRepo} vs {Options.CompareRepo}");

		if (repo.SimilarRepoDiffs.TryGetValue(Options.CompareRepo, out Dictionary<RelativeFilePath, DiffResult>? diffs))
		{
			IEnumerable<RelativeFilePath> sortedDiffs = diffs
				.ToDictionary(kvp => kvp.Key, CountChangedLinesInDiffBlock)
				.Where(kvp => kvp.Value > 0)
				.OrderBy(kvp => kvp.Value)
				.Select(kvp => kvp.Key);

			if (ImGui.BeginTable("SimilarFiles", 3, ImGuiTableFlags.Borders))
			{
				ImGui.TableSetupColumn("Similar Files", ImGuiTableColumnFlags.WidthStretch, 40);
				ImGui.TableSetupColumn("Deletions", ImGuiTableColumnFlags.None, 4);
				ImGui.TableSetupColumn("Additions", ImGuiTableColumnFlags.None, 4);
				ImGui.TableHeadersRow();

				foreach (RelativeFilePath? filePath in sortedDiffs)
				{
					DiffResult diff = diffs[filePath];

					ImGui.TableNextRow();
					if (ImGui.TableNextColumn())
					{
						_ = ImGui.Selectable(filePath, selected: false, ImGuiSelectableFlags.SpanAllColumns);
						ImGuiProbes.MarkItem("changed", filePath);
						if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
						{
							SwitchPage(Options.BaseRepo, Options.CompareRepo, filePath);
						}
					}

					if (ImGui.TableNextColumn())
					{
						ImGui.TextUnformatted($"{diff.DiffBlocks.Sum(x => x.DeleteCountA)}");
					}

					if (ImGui.TableNextColumn())
					{
						ImGui.TextUnformatted($"{diff.DiffBlocks.Sum(x => x.InsertCountB)}");
					}
				}
			}

			ImGui.EndTable();

			ImGui.NewLine();
			ShowCompareBrowser();
		}
	}

	private static int CountChangedLinesInDiffBlock(KeyValuePair<RelativeFilePath, DiffResult> kvp) =>
					kvp.Value.DiffBlocks.Sum(y => y.InsertCountB + y.DeleteCountA);

	private void ShowComparedFile(float dt, GitRepository repo)
	{
		if (ImGui.ArrowButton("Back", ImGuiDir.Left))
		{
			Options.CompareFile = new();
			return;
		}

		ImGui.SameLine();
		ImGui.TextUnformatted($"Comparing {Options.BaseRepo} vs {Options.CompareRepo}");
		ImGui.SameLine();

		if (FindDiff(repo, Options.CompareRepo, Options.CompareFile) is not DiffResult diff)
		{
			ImGui.TextUnformatted(PendingComparisonMessage);
			return;
		}

		ShowWholeDiffSummary(diff);

		// The padding only has to apply to the child's own Begin, so it is popped whatever BeginChild
		// returns. A child squeezed out of view returns false, and popping only on true left the
		// style stack unbalanced, which aborts the process natively at the next End (#475).
		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
		bool diffVisible = ImGui.BeginChild("Diff", new(0, 0), ImGuiChildFlags.None, ImGuiWindowFlags.NoDecoration);
		ImGui.PopStyleVar();
		if (diffVisible)
		{
			DividerDiff.Tick(dt);
		}

		ImGui.EndChild();
	}

	private const float DiffColorDesaturate = 0.3f;

	private static readonly Vector4 DiffDeletionLineColor = new(1, DiffColorDesaturate, DiffColorDesaturate, 0.4f);
	private static readonly Vector4 DiffDeletionFillerLineColor = new(1, DiffColorDesaturate, DiffColorDesaturate, 0.2f);
	private static readonly Vector4 DiffAdditionLineColor = new(DiffColorDesaturate, 1, DiffColorDesaturate, 0.4f);
	private static readonly Vector4 DiffAdditionFillerLineColor = new(DiffColorDesaturate, 1, DiffColorDesaturate, 0.2f);
	private static readonly Vector4 UnchangedLineColor = new(1, 1, 1, 0.1f);

	private static Vector2 ScrollLeft { get; set; }
	private static Vector2 ScrollRight { get; set; }
	private void ShowDiffLeft(GitRepository repoA, GitRepository repoB, DiffResult? diff)
	{
		if (diff is null)
		{
			return;
		}

		int i = 0;
		foreach (DiffBlock? block in diff.DiffBlocks)
		{
			if (ImGui.ArrowButton($"DiffTakeLeft{i}", ImGuiDir.Right))
			{
				QueueLogIfAny(DiffTake.Take(Path.Join(repoB.LocalPath, Options.CompareFile), DiffTake.TakeOldIntoNew(diff, block), DateTimeOffset.Now));
				RefreshFileDiff(repoA, repoB, Options.CompareFile);
			}

			ImGui.SameLine();
			ShowDiffBlockSummary(block);
			if (ImGui.BeginTable($"DiffBlockLeft{i}", 3, ImGuiTableFlags.SizingFixedFit))
			{
				ShowPrologueForDeletedLines(diff, block);
				ShowDeletedLines(diff, block);
				ShowEpilogueForDeletedLines(diff, block);
			}

			ImGui.EndTable();
			ImGui.NewLine();
			++i;
		}

		// synchronize left and right scrollbars
		if (ImGui.IsWindowHovered())
		{
			ScrollRight = new(ImGui.GetScrollX(), ImGui.GetScrollY());
		}
		else
		{
			ImGui.SetScrollX(ScrollLeft.X);
			ImGui.SetScrollY(ScrollLeft.Y);
		}

		ScrollLeft = new(ImGui.GetScrollX(), ImGui.GetScrollY());

		void ShowPrologueForDeletedLines(DiffResult diff, DiffBlock block)
		{
			int startIndex = Math.Max(block.DeleteStartA - 3, 0);
			int endIndex = block.DeleteStartA;
			IEnumerable<string> formattedLines = FormatUnchangedLines(diff.PiecesOld.Skip(startIndex).Take(endIndex - startIndex));
			ShowDiffLines(formattedLines, startIndex, string.Empty, UnchangedLineColor);
		}

		void ShowDeletedLines(DiffResult diff, DiffBlock block)
		{
			int startIndex = block.DeleteStartA;
			int endIndex = startIndex + block.DeleteCountA;
			IEnumerable<string> formattedLines = FormatDeletedLines(diff.PiecesOld.Skip(startIndex).Take(endIndex - startIndex));
			ShowDiffLines(formattedLines, startIndex, "-", DiffDeletionLineColor);

			int extraLines = Math.Max(0, block.InsertCountB - block.DeleteCountA);
			ShowDiffLines(Enumerable.Repeat(string.Empty, extraLines), -1, "-", DiffAdditionFillerLineColor);
		}

		void ShowEpilogueForDeletedLines(DiffResult diff, DiffBlock block)
		{
			int startIndex = block.DeleteStartA + block.DeleteCountA;
			int endIndex = Math.Min(startIndex + 3, diff.PiecesOld.Count);
			IEnumerable<string> formattedLines = FormatUnchangedLines(diff.PiecesOld.Skip(startIndex).Take(endIndex - startIndex));
			ShowDiffLines(formattedLines, startIndex, string.Empty, UnchangedLineColor);
		}
	}

	private void ShowDiffRight(GitRepository repoA, GitRepository repoB, DiffResult? diff)
	{
		if (diff is null)
		{
			return;
		}

		int i = 0;
		foreach (DiffBlock? block in diff.DiffBlocks)
		{
			if (ImGui.ArrowButton($"DiffTakeRight{i}", ImGuiDir.Left))
			{
				QueueLogIfAny(DiffTake.Take(Path.Join(repoA.LocalPath, Options.CompareFile), DiffTake.TakeNewIntoOld(diff, block), DateTimeOffset.Now));
				RefreshFileDiff(repoA, repoB, Options.CompareFile);
			}

			ImGui.SameLine();
			ShowDiffBlockSummary(block);
			if (ImGui.BeginTable($"DiffBlockRight{i}", 3, ImGuiTableFlags.SizingFixedFit))
			{
				ShowPrologueForNewLines(diff, block);
				ShowNewLines(diff, block);
				ShowEpilogueForNewLines(diff, block);
			}

			ImGui.EndTable();
			ImGui.NewLine();
			++i;
		}

		// synchronize left and right scrollbars
		if (ImGui.IsWindowHovered())
		{
			ScrollLeft = new(ImGui.GetScrollX(), ImGui.GetScrollY());
		}
		else
		{
			ImGui.SetScrollX(ScrollRight.X);
			ImGui.SetScrollY(ScrollRight.Y);
		}

		ScrollRight = new(ImGui.GetScrollX(), ImGui.GetScrollY());

		void ShowPrologueForNewLines(DiffResult diff, DiffBlock block)
		{
			int startIndex = Math.Max(block.InsertStartB - 3, 0);
			int endIndex = block.InsertStartB;
			IEnumerable<string> formattedLines = FormatUnchangedLines(diff.PiecesNew.Skip(startIndex).Take(endIndex - startIndex));
			ShowDiffLines(formattedLines, startIndex, string.Empty, UnchangedLineColor);
		}

		void ShowNewLines(DiffResult diff, DiffBlock block)
		{
			int startIndex = block.InsertStartB;
			int endIndex = startIndex + block.InsertCountB;
			IEnumerable<string> formattedLines = FormatAddedLines(diff.PiecesNew.Skip(startIndex).Take(endIndex - startIndex));
			ShowDiffLines(formattedLines, startIndex, "+", DiffAdditionLineColor);

			int extraLines = Math.Max(0, block.DeleteCountA - block.InsertCountB);
			ShowDiffLines(Enumerable.Repeat(string.Empty, extraLines), -1, "-", DiffDeletionFillerLineColor);
		}

		void ShowEpilogueForNewLines(DiffResult diff, DiffBlock block)
		{
			int startIndex = block.InsertStartB + block.InsertCountB;
			int endIndex = Math.Min(startIndex + 3, diff.PiecesNew.Count);
			IEnumerable<string> formattedLines = FormatUnchangedLines(diff.PiecesNew.Skip(startIndex).Take(endIndex - startIndex));
			ShowDiffLines(formattedLines, startIndex, string.Empty, UnchangedLineColor);
		}
	}

	/// <summary>
	/// Gets the line number the side-by-side diff shows beside a line.
	/// </summary>
	/// <param name="lineIndex">The line's 0-based index into the file's pieces, or a negative value for a filler row.</param>
	/// <returns>The 1-based line number an editor and a <c>git diff</c> hunk header use, or null for a filler row.</returns>
	/// <remarks>
	/// Every caller passes an index into DiffPlex's <c>PiecesOld</c> or <c>PiecesNew</c>, which count
	/// from 0. Showing it as given labelled the first line <c>0</c> and put every hunk one line above
	/// where an editor finds it.
	/// </remarks>
	internal static string? DiffLineNumber(int lineIndex) =>
		lineIndex >= 0 ? (lineIndex + 1).ToString(CultureInfo.InvariantCulture) : null;

	private static void ShowDiffLines(IEnumerable<string> lines, int lineIndex, string prefix, Vector4 color)
	{
		foreach (string line in lines)
		{
			if (ImGui.TableNextColumn())
			{
				ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.ColorConvertFloat4ToU32(color));
				if (DiffLineNumber(lineIndex) is string number)
				{
					ImGui.TextUnformatted(number);
					lineIndex++;
				}
			}

			if (ImGui.TableNextColumn())
			{
				ImGui.TextUnformatted(prefix);
			}

			if (ImGui.TableNextColumn())
			{
				ImGui.TextUnformatted(line);
			}
		}
	}

	private static void ShowWholeDiffSummary(DiffResult diff) => ShowDiffSummaryText(diff.DiffBlocks.Sum(x => x.DeleteCountA), diff.DiffBlocks.Sum(x => x.InsertCountB));

	private static void ShowDiffBlockSummary(DiffBlock diff) => ShowDiffSummaryText(diff.DeleteCountA, diff.InsertCountB);

	private static void ShowDiffSummaryText(int linesDeleted, int linesAdded)
	{
		int totalModifications = linesDeleted + linesAdded;
		if (totalModifications > 0)
		{
			int displayedModifications = Math.Clamp(totalModifications, 1, 10);
			int displayedDeletions = (int)Math.Round((double)linesDeleted / totalModifications * displayedModifications, 0);
			int displayedAdditions = displayedModifications - displayedDeletions;

			ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1, 0, 0, 1));
			ImGui.TextUnformatted($"{new string('-', displayedDeletions)}");
			ImGui.PopStyleColor();
			ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(2, 0));
			ImGui.SameLine();
			ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0, 1, 0, 1));
			ImGui.TextUnformatted($"{new string('+', displayedAdditions)}");
			ImGui.PopStyleColor();
			ImGui.PopStyleVar();
		}
		else
		{
			ImGui.TextUnformatted("No Changes");
		}
	}

	private static IEnumerable<string> FormatLines(IEnumerable<string> lines) => lines.Select(x => x.ReplaceOrdinal("\t", "  ").Trim('\r', '\n'));
	private static IEnumerable<string> FormatDeletedLines(IEnumerable<string> lines) => FormatLines(lines);
	private static IEnumerable<string> FormatAddedLines(IEnumerable<string> lines) => FormatLines(lines);
	private static IEnumerable<string> FormatUnchangedLines(IEnumerable<string> lines) => FormatLines(lines);

#pragma warning disable CA1502

	private void ShowCompareBrowser()
	{
		Collection<RelativePath> allFilesystemEntries = RepoBrowsing.Merge(BrowserContentsBase, BrowserContentsCompare);
		string baseRoot = Options.Repos[Options.BaseRepo].LocalPath;
		string compareRoot = Options.Repos[Options.CompareRepo].LocalPath;
		Collection<RelativePath> directories = ListBrowserDirectories(allFilesystemEntries, baseRoot, compareRoot);
		Collection<RelativePath> files = allFilesystemEntries.Except(directories).ToCollection();

		bool actedOn = false;

		if (ImGui.BeginTable("CompareBrowser", 3, ImGuiTableFlags.Borders))
		{
			ImGui.TableSetupColumn("Path", ImGuiTableColumnFlags.WidthStretch, 40);
			ImGui.TableSetupColumn("", ImGuiTableColumnFlags.None, 1);
			ImGui.TableSetupColumn("", ImGuiTableColumnFlags.None, 1);
			ImGui.TableHeadersRow();

			if (!Options.BrowsePath.IsEmpty())
			{
				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					_ = ImGui.Selectable($"..");
					if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
					{
						string newPath = Path.GetDirectoryName(((string)Options.BrowsePath).RemoveSuffix(Path.DirectorySeparatorChar.ToString()))!;
						if (string.IsNullOrEmpty(newPath))
						{
							SwitchCompareBrowserPath(Options.BaseRepo, Options.CompareRepo, new());
						}
						else
						{
							SwitchCompareBrowserPath(Options.BaseRepo, Options.CompareRepo, RelativeDirectoryPath.Create<RelativeDirectoryPath>(newPath));
						}
					}
				}
			}

			foreach (RelativePath? path in directories)
			{
				bool existsInA = BrowserContentsBase.Contains(path);
				bool existsInB = BrowserContentsCompare.Contains(path);

				// Every row draws the same Give/Take and X buttons. Without a scope per row they all
				// share one ID, and only the first row's buttons ever respond to a click.
				ImGui.PushID(path.WeakString);

				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					// Answered by the Selectable itself rather than by hover plus a mouse press: the
					// row lies under its own Give/Take and X, and a press on one of those would
					// otherwise also open the directory, so the button never sees its release.
					bool open = ImGui.Selectable(path, selected: false, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap);
					ImGuiProbes.MarkItem("compare-dir", path);
					if (open)
					{
						GitRepository repoA = Options.Repos[Options.BaseRepo];
						GitRepository repoB = Options.Repos[Options.CompareRepo];
						if (repoA is GitHubRepository githubRepoA && repoB is GitHubRepository githubRepoB)
						{
							SwitchCompareBrowserPath(GetFullyQualifiedRepoName(githubRepoA.OwnerName, githubRepoA.RepoName), GetFullyQualifiedRepoName(githubRepoB.OwnerName, githubRepoB.RepoName), RelativeDirectoryPath.Create<RelativeDirectoryPath>(path.WeakString));

						}
						else
						{
							throw new InvalidOperationException("Only GitHub Repos are supported at this time");
						}
					}
				}

				actedOn |= ShowCompareBrowserActions(path, existsInA, existsInB, baseRoot, compareRoot);

				ImGui.PopID();
			}

			foreach (RelativePath? path in files)
			{
				bool existsInA = BrowserContentsBase.Contains(path);
				bool existsInB = BrowserContentsCompare.Contains(path);

				ImGui.PushID(path.WeakString);

				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					_ = ImGui.Selectable(path, selected: false, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap);
				}

				actedOn |= ShowCompareBrowserActions(path, existsInA, existsInB, baseRoot, compareRoot);

				ImGui.PopID();
			}
		}

		ImGui.EndTable();

		// The listing is otherwise rebuilt only on navigation, so a row that was just given, taken
		// or deleted would keep its buttons, and a second click would act on what is no longer there.
		if (actedOn)
		{
			SwitchCompareBrowserPath(Options.BaseRepo, Options.CompareRepo, Options.BrowsePath);
		}
	}

#pragma warning disable CA1502

	private void ShowRepoBrowser()
	{
		Collection<RelativePath> allFilesystemEntries = BrowserContentsBase;
		GitRepository baseRepo = Options.Repos[Options.BaseRepo];
		Collection<RelativePath> directories = ListBrowserDirectories(allFilesystemEntries, baseRepo.LocalPath);
		Collection<RelativePath> files = allFilesystemEntries.Except(directories).ToCollection();

		bool shouldOpenPopup = false;

		if (ImGui.BeginTable("RepoBrowser", 3, ImGuiTableFlags.Borders))
		{
			ImGui.TableSetupColumn("Path", ImGuiTableColumnFlags.WidthStretch, 40);
			ImGui.TableSetupColumn("", ImGuiTableColumnFlags.None, 10);
			ImGui.TableSetupColumn("", ImGuiTableColumnFlags.None, 1);
			ImGui.TableHeadersRow();

			if (!Options.BrowsePath.IsEmpty())
			{
				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					_ = ImGui.Selectable($"..");
					if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
					{
						string newPath = Path.GetDirectoryName(((string)Options.BrowsePath).RemoveSuffix(Path.DirectorySeparatorChar.ToString()))!;
						if (string.IsNullOrEmpty(newPath))
						{
							SwitchRepoBrowserPath(Options.BaseRepo, new());
						}
						else
						{
							SwitchRepoBrowserPath(Options.BaseRepo, RelativeDirectoryPath.Create<RelativeDirectoryPath>(newPath));
						}
					}
				}
			}

			foreach (RelativePath? path in directories)
			{
				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					_ = ImGui.Selectable(path);
					if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
					{
						GitRepository repoA = Options.Repos[Options.BaseRepo];
						if (repoA is GitHubRepository githubRepoA)
						{
							SwitchRepoBrowserPath(GetFullyQualifiedRepoName(githubRepoA.OwnerName, githubRepoA.RepoName), RelativeDirectoryPath.Create<RelativeDirectoryPath>(path.WeakString));
						}
						else
						{
							throw new InvalidOperationException("Only GitHub Repos are supported at this time");
						}
					}
				}

				if (ImGui.TableNextColumn())
				{
					//if (ImGui.Button($"Propagate Directory###Propagate{path.Replace(Path.DirectorySeparatorChar, '.').Replace(Path.AltDirectorySeparatorChar, '.')}"))
					//{
					//	shouldOpenPopup |= true;
					//	Options.PropagatePath = path;
					//}
				}

				if (ImGui.TableNextColumn())
				{
					//if (ImGui.Button($"X"))
					//{
					//	//Directory.Delete(Path.Combine(Options.Repos[Options.BaseRepo].LocalPath, Options.BrowsePath, path));
					//}

					//if (ImGui.IsItemHovered())
					//{
					//	ImGui.BeginTooltip();
					//	ImGui.TextUnformatted("Delete Directory");
					//	ImGui.EndTooltip();
					//}
				}
			}

			foreach (RelativePath? path in files)
			{
				ImGui.TableNextRow();
				if (ImGui.TableNextColumn())
				{
					_ = ImGui.Selectable(path);
					ImGuiProbes.MarkItem("browse", path);
					if (ImGui.BeginPopupContextItem(path, ImGuiPopupFlags.MouseButtonRight))
					{
						ImGui.Selectable(path);
						ImGui.Separator();
						bool propagate = ImGui.Selectable($"Propagate");
						ImGuiProbes.MarkItem("browse-menu/Propagate");
						if (propagate)
						{
							shouldOpenPopup |= true;
							Options.PropagatePath = path;
						}

						ImGui.EndPopup();
					}
				}

				if (ImGui.TableNextColumn())//&& ImGui.Button($"Propagate###Propagate{path.Replace(Path.DirectorySeparatorChar, '.').Replace(Path.AltDirectorySeparatorChar, '.')}"))
				{
					//shouldOpenPopup |= true;
					//Options.PropagatePath = path;
				}

				if (ImGui.TableNextColumn())
				{
					//if (ImGui.Button($"X"))
					//{
					//	//File.Delete(Path.Combine(Options.Repos[Options.BaseRepo].LocalPath, Options.BrowsePath, path));
					//}

					//if (ImGui.IsItemHovered())
					//{
					//	ImGui.BeginTooltip();
					//	ImGui.TextUnformatted("Delete File");
					//	ImGui.EndTooltip();
					//}
				}
			}
		}

		ImGui.EndTable();

		if (shouldOpenPopup)
		{
			PopupPropagateFile.Open(Options, QueueLog);
		}

		_ = PopupPropagateFile.ShowIfOpen();
	}

	/// <summary>
	/// Draws a compare browser row's Give or Take arrow and its X, for an entry on one side only.
	/// </summary>
	/// <param name="path">The entry, relative to the repository root.</param>
	/// <param name="existsInA">Whether the base repository has it.</param>
	/// <param name="existsInB">Whether the compared repository has it.</param>
	/// <param name="baseRoot">The base repository's working tree.</param>
	/// <param name="compareRoot">The compared repository's working tree.</param>
	/// <returns>Whether a button was clicked, so the listing needs re-reading.</returns>
	private bool ShowCompareBrowserActions(RelativePath path, bool existsInA, bool existsInB, string baseRoot, string compareRoot)
	{
		if (existsInA == existsInB)
		{
			_ = ImGui.TableNextColumn();
			_ = ImGui.TableNextColumn();
			return false;
		}

		// Whichever side has the entry is the one it is given from, or deleted from.
		string holderRoot = existsInA ? baseRoot : compareRoot;
		string otherRoot = existsInA ? compareRoot : baseRoot;
		bool acted = false;

		if (ImGui.TableNextColumn())
		{
			if (ImGui.ArrowButton("##Copy", existsInA ? ImGuiDir.Right : ImGuiDir.Left))
			{
				acted = true;
				LogBrowserFailure("Copying", path, RepoBrowsing.Copy(path, holderRoot, otherRoot));
			}

			ImGuiProbes.MarkItem(existsInA ? "give" : "take", path);
			ShowTooltipIfHovered(existsInA ? "Give" : "Take");
		}

		if (ImGui.TableNextColumn())
		{
			if (ImGui.Button("X##Remove"))
			{
				acted = true;
				LogBrowserFailure("Deleting", path, RepoBrowsing.Delete(path, holderRoot));
			}

			ImGuiProbes.MarkItem("remove", path);
			ShowTooltipIfHovered("Delete");
		}

		return acted;
	}

	private static void ShowTooltipIfHovered(string text)
	{
		if (ImGui.IsItemHovered())
		{
			if (ImGui.BeginTooltip())
			{
				ImGui.TextUnformatted(text);
			}

			ImGui.EndTooltip();
		}
	}

	private void LogBrowserFailure(string action, RelativePath path, string? failure)
	{
		if (failure is not null)
		{
			QueueLog($"{action} {path} failed: {failure}");
		}
	}

	/// <summary>
	/// Picks out the entries of a browser listing that are directories in any of the given repositories.
	/// </summary>
	/// <param name="entries">The listing, each entry relative to the repository root (so already including the browsed directory).</param>
	/// <param name="repoRoots">The working trees the listing was taken from.</param>
	/// <returns>The entries that are directories, in listing order.</returns>
	/// <remarks>
	/// Asked of the file system rather than read off the entry's spelling: a <see cref="RelativePath"/>
	/// does not keep a trailing separator, so a test for one finds no directories at all, and the
	/// compare browser used to list every directory as a file that could not be opened.
	/// </remarks>
	internal static Collection<RelativePath> ListBrowserDirectories(IEnumerable<RelativePath> entries, params string[] repoRoots) =>
		entries.Where(entry => RepoBrowsing.IsDirectory(entry, repoRoots)).ToCollection();

	private void SwitchCompareBrowserPath(FullyQualifiedGitHubRepoName baseRepo, FullyQualifiedGitHubRepoName compareRepo, RelativeDirectoryPath newPath)
	{
		Options.BrowsePath = newPath;
		GitRepository repoA = Options.Repos[baseRepo];
		GitRepository repoB = Options.Repos[compareRepo];

		BrowserContentsBase.Clear();
		BrowserContentsCompare.Clear();

		BrowserContentsBase = RepoBrowsing.List(repoA.LocalPath, Options.BrowsePath);
		BrowserContentsCompare = RepoBrowsing.List(repoB.LocalPath, Options.BrowsePath);

		QueueSaveOptions();
	}

	private void SwitchRepoBrowserPath(FullyQualifiedGitHubRepoName baseRepo, RelativeDirectoryPath newPath)
	{
		if (baseRepo.IsEmpty())
		{
			return;
		}

		Options.BrowsePath = newPath;
		GitRepository repoA = Options.Repos[baseRepo];

		BrowserContentsBase.Clear();
		BrowserContentsCompare.Clear();

		BrowserContentsBase = RepoBrowsing.List(repoA.LocalPath, Options.BrowsePath);

		QueueSaveOptions();
	}
}
