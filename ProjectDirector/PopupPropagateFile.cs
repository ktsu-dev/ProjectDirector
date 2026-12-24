// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using DiffPlex.Model;
using Hexa.NET.ImGui;
using ktsu.Extensions;
using ktsu.ImGui.Popups;
using Semantics.Paths;

internal sealed class PopupPropagateFile
{
	private ImGuiPopups.Modal Modal { get; } = new();
	private ProjectDirectorOptions Options { get; set; } = new();
	private Dictionary<FullyQualifiedGitHubRepoName, bool> Propagation { get; } = [];
	private ImGuiPopups.Prompt Prompt { get; } = new();
	private bool ShouldClose { get; set; }

	/// <summary>
	/// The siblings that are cloned, worked out once when the popup opens rather than every frame,
	/// because telling a clone from a bare folder runs git.
	/// </summary>
	private HashSet<FullyQualifiedGitHubRepoName> Offered { get; } = [];

	/// <summary>
	/// Where this popup reports what propagating did, so a batch copy is accounted for in the log
	/// panel the same way every git action already is.
	/// </summary>
	private Action<string> Log { get; set; } = _ => { };

	public void Open(ProjectDirectorOptions options, Action<string> log)
	{
		ShouldClose = false;
		Options = options;
		Log = log;
		Propagation.Clear();
		Offered.Clear();
		if (options.Repos.TryGetValue(options.BaseRepo, out GitRepository? baseRepo))
		{
			Offered.UnionWith(FilePropagation.OfferedSiblings(baseRepo.SimilarRepoDiffs.Keys, options.Repos));
		}

		Modal.Open("Propagate File", ShowContent);
	}

	private void ShowContent()
	{
		string normalizePath(string path) => path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
		bool hasSimilarFile(KeyValuePair<FullyQualifiedGitHubRepoName, Dictionary<RelativeFilePath, DiffResult>> kvp) => kvp.Value.Any(x => normalizePath(x.Key) == normalizePath(Options.PropagatePath));

		GitRepository repo = Options.Repos[Options.BaseRepo];

		IOrderedEnumerable<KeyValuePair<FullyQualifiedGitHubRepoName, bool>> sortedRepos = repo.SimilarRepoDiffs
			.Where(kvp => Offered.Contains(kvp.Key))
			.ToDictionary(kvp => kvp.Key, hasSimilarFile)
			.OrderByDescending(kvp => kvp.Value)
			.ThenBy(kvp => kvp.Key);

		ImGui.TextUnformatted("Propagate file to other repos");
		ImGui.Separator();
		ImGui.TextUnformatted($"From: {Options.BaseRepo}");
		ImGui.TextUnformatted($"Path: {Options.PropagatePath}");
		ImGui.Separator();
		ImGui.TextUnformatted("Repos to propagate to:");
		foreach ((FullyQualifiedGitHubRepoName name, bool similar) in sortedRepos)
		{
			bool shouldPropagate = Propagation.GetOrCreate(name, similar);
			_ = ImGui.Checkbox($"{name}{(similar ? "*" : string.Empty)}", ref shouldPropagate);
			Propagation[name] = shouldPropagate;
		}

		ImGui.Separator();
		if (ImGui.Button("Propagate"))
		{
			int propagationCount = Propagation.Count(kvp => kvp.Value);
			Prompt.Open("Propagation", $"Are you sure you want to propagate {Options.PropagatePath} to {propagationCount} repos?", new()
			{
				{ "Yes", Propagate },
				{ "NO", null }
			});
		}

		if (ShouldClose)
		{
			ImGui.CloseCurrentPopup();
		}

		_ = Prompt.ShowIfOpen();
	}

	private void Propagate()
	{
		GitRepository repo = Options.Repos[Options.BaseRepo];
		string from = Path.Combine(repo.LocalPath, Options.PropagatePath);
		Dictionary<FullyQualifiedGitHubRepoName, string> destinations = FilePropagation.ResolveDestinations(Propagation, Options.Repos, Options.PropagatePath);
		FilePropagationReport report = FilePropagation.Propagate(from, destinations, name => FilePropagation.IsCloned(name, Options.Repos));

		foreach (string line in FilePropagation.DescribeForLog(report, DateTimeOffset.Now))
		{
			Log(line);
		}

		ShouldClose = true;
	}

	/// <summary>
	/// Show the modal if it is open.
	/// </summary>
	/// <returns>True if the modal is open.</returns>
	public bool ShowIfOpen() => Modal.ShowIfOpen();
}
