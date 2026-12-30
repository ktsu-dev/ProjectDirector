# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

ProjectDirector is a .NET 9.0 Windows desktop application for managing and comparing multiple Git repositories. It provides a visual interface to scan local development directories, browse GitHub repositories, compare files across repos, and propagate changes between similar projects.

## Build Commands

```bash
# Build the project
dotnet build

# Build in Release mode
dotnet build --configuration Release

# Run the application (GUI app - opens a window)
dotnet run

# Publish for distribution
dotnet publish --configuration Release --output ./staging
```

Tests live in `ProjectDirector.Test` (MSTest, via `MSTest.Sdk` + `ktsu.Sdk`). The app exposes its internals to the test project through `InternalsVisibleTo` in `ProjectDirector/AssemblyInfo.cs`. `GitCliTests` drives `GitCli` against throwaway repositories under the temp directory; the ImGui layer is not unit-tested.

`tests/ProjectDirector.UITests` drives the real application headlessly through `ktsu.ImGui.App.Testing` to render the app gallery (`Gallery/`), and exists for that purpose. It reaches the app through `ProjectDirector.BuildConfig()` and the internal options constructor. It replaces the settings file and the secret store with in-memory ones, and points the app at three repositories it seeds offline under `/tmp/projectdirector-gallery`. That path is fixed because it appears in the pictures. Every picture is cropped above the log panel, because the log prints wall-clock timestamps. `PROJECTDIRECTOR_GALLERY_OUT` names the output directory; `.github/workflows/app-gallery.yml` regenerates `docs/gallery/` after CI passes on `main`. A new view or dialog worth showing gets an entry in `Gallery/GalleryCatalog.cs`.

That last point is why the repository actions are shaped the way they are: the part of each with a rule in it is pulled out into a plain method so it can be driven without a live ImGui context or a display. `ProjectDirector.DecidePull` decides whether pulling interrupts the user first, and `PartitionForPullAll` applies it to Pull All so dirty clones are asked about in one prompt rather than pulled silently (`PullDecisionTests`), and `GitCli.ListPendingChanges` plus `ProjectDirector.DescribePendingChanges` decide what a commit will sweep up and how that is shown (`CommitTests`). `RepoBrowsing` holds the repo and compare browsers' path handling: every entry is relative to the repository root and already includes the browse path, and folders are recognised on disk rather than by a trailing separator (`RepoBrowsingTests`). `DiffTake` builds the file a take arrow in the diff view produces and writes it back with the destination's BOM and each untouched line's own ending, so a file with mixed endings changes only where the block was taken (`DiffTakeTests`). `DevDirectoryInput` reads the Set Dev Directory popup's text: it trims whitespace and one pair of quotes, expands a leading `~`, and refuses anything still not fully qualified instead of throwing on the render thread (`DevDirectoryInputTests`). `BinaryFiles` recognises a binary the way git does (a NUL in the first 8000 bytes, unless a UTF-16/32 BOM says it is wide text): the comparison never line-diffs one, so a differing binary has no take arrows, and `DiffTake` refuses to write over one (`SimilarReposTests`, `DiffTakeTests`). `FetchScheduler` runs the background fetches at most four at a time and never two in one repository, and backdates each fetch time by a random jitter so repositories drift out of lockstep (`FetchSchedulerTests`). `LogPanel` decides when the log follows new lines (only from the bottom, so a user who scrolled up stays put) and leaves out a timer-driven fetch that succeeded and fetched nothing, and `LogBuffer` keeps the newest 1000 lines (`LogPanelTests`). `Launcher` opens a folder in GitHub Desktop or Explorer and reports a missing program to the log instead of throwing out of the render loop, passing the path as one argument (`LauncherTests`). Anything genuinely worth testing that is still tangled up with drawing is usually worth extracting the same way.

```powershell
dotnet test --configuration Release
```

## Architecture

### Core Components

**[ProjectDirector.cs](ProjectDirector/ProjectDirector.cs)** - Main application class (~1600 lines)
- Entry point with ImGui application loop via `ktsu.ImGuiApp`
- Three-panel layout: left (repo list), right-top (repo details/diff), right-bottom (log)
- Key operations: fetch/pull repos, diff files across repos, propagate files

**[ProjectDirectorOptions.cs](ProjectDirector/ProjectDirectorOptions.cs)** - Application state
- Extends `AppData<T>` from ktsu.AppDataStorage for automatic JSON persistence
- Stores: dev directory path, which GitHub owners are configured, repo cache, UI state (divider
  positions, panel states)
- **Not** GitHub tokens. Those live in the OS secret store via
  [TokenStorage.cs](ProjectDirector/TokenStorage.cs), because this file sits next to UI preferences
  and is rewritten on every debounced save
- `LegacyGitHubToken` and `LegacyGitHubOwners` keep the old JSON names purely for the one-time
  migration run at startup: tokens are written to the secret store first, then emptied here
- Semantic string types for type-safe paths and identifiers

**[GitRepository.cs](ProjectDirector/GitRepository.cs)** - Repository abstraction
- Abstract base class with polymorphic JSON serialization (`[JsonDerivedType]`)
- Concrete implementations: `GitHubRepository`, `AzureDevOpsRepository`
- Tracks: remote/local paths, fetch timing, diff results against other repos

**[GitCli.cs](ProjectDirector/GitCli.cs)** - Git access
- `GitResult` (exit code plus both streams) and the runner that produces it, built on `ktsu.RunCommand`
- Arguments are passed as a list rather than as a command string, so paths containing spaces need no quoting
- `RunIn` uses `git -C <repo>`, which never touches the process working directory and so stays safe while repositories are fetched concurrently
- Queries answer from git's exit code rather than by searching its output for "fatal"
- `StageAllAndCommit` returns a null commit result when staging failed, so a caller can tell "never attempted" from "git refused". A clean tree is the second kind: git exits non-zero and that refusal is passed through rather than being pre-empted here
- `StageAllAndCommit` stages nothing when `ListUnmergedPaths` finds a conflicted path, and returns the refusal, naming the paths, as a failed staging result. `git add` would mark the path resolved, markers and all, and the commit would conclude the merge or split the rebase. The Commit button checks first and logs the paths instead of opening the prompt
- `Push` sends no refspec and no force, so a branch with no upstream and a diverged branch are both refused by git, with its own explanation, rather than guessed at or overwritten
- `ListPendingChanges` parses `status --porcelain -z` by *consuming* a rename's trailing source entry rather than by testing each entry for a status prefix. A source path such as `ab cd.txt` has a space in the third position and is indistinguishable from a record by inspection, so a prefix test would list a file that no longer exists

### Why the git command line rather than a library

Git LFS is a pair of filters plus a set of hooks, and all of them belong to the git command. A library that reads and writes the object database directly bypasses them: a commit stores raw bytes where a pointer belongs, and a clone or checkout lands the pointer text on disk where the file belongs. This application clones, fetches and pulls, so it is the checkout side that matters here. `ProjectDirector.Test` pins both halves down.

Authentication follows from the same decision. There are no credentials in this code for git operations, because git uses the platform credential helper, which is also what makes SSH remotes work. The GitHub API tokens the app does hold follow the same principle: `TokenStorage` keeps them in the platform secret store (Windows Credential Manager, macOS Keychain, libsecret on Linux), derives a persona per token from a versioned namespace plus the login or owner name, and never falls back to a plain file. With no usable store, tokens read as empty and the reason reaches the log once — a throw out of a token read would take down the render loop.

### Key Dependencies

- **ktsu.RunCommand** - Starts the git command line, which is how all git work is done (see below)
- **Octokit** - GitHub API (list repos, user info)
- **ktsu.ImGuiCredentialPopups** - The masked "Set Token for {owner}" prompt (`OwnerTokenPopup`). It accepts an empty field, because storing an empty token is how a stored one is removed. `tests/ProjectDirector.UITests/OwnerTokenTests.cs` checks that it draws a mask rather than the token
- **DiffPlex** - Line-by-line file diffing
- **Hexa.NET.ImGui** - Immediate mode GUI framework
- **ktsu.ImGuiApp** - Application wrapper and window management
- **ktsu.AppDataStorage** - Persistent options storage in %APPDATA%

### Semantic Type Pattern

The codebase uses semantic string wrappers for type safety:
```csharp
public sealed record class GitHubOwnerName : SemanticString<GitHubOwnerName> { }
public sealed record class FullyQualifiedGitHubRepoName : SemanticString<FullyQualifiedGitHubRepoName> { }
public sealed record class FullyQualifiedLocalRepoPath : SemanticString<FullyQualifiedLocalRepoPath> { }
```

### UI Components

- `DividerContainer` - Resizable split panels (columns/rows)
- `PopupPropagateFile` - Modal dialog for copying files to multiple repos
- `ImGuiPopups.InputString` - Text input dialogs
- Collapsible panels with persisted open/closed state

### Data Flow

1. User sets dev directory → app scans for `.git` folders → discovers repos
2. User adds GitHub owners → app fetches repo list via Octokit API
3. Selected repo shows similar repos ranked by shared files
4. Comparing repos shows file diffs using DiffPlex
5. Changes can be applied to copy content between repos

## SDK Configuration

Uses custom ktsu MSBuild SDKs:
- `ktsu.Sdk` - Base configuration, analyzers, packaging
- `ktsu.Sdk.App` - GUI application settings (`OutputType=WinExe` on Windows)

The project targets `net9.0` only (not multi-targeted like library projects).
