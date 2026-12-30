using System.Text;
using Cubebuilder.Core.Config;
using Cubebuilder.Core.Plugin;
using Cubebuilder.Plugins.CSharp;
using KubeMachinery.FileSystem;

namespace Cubebuilder.Cli;

/// <summary>
/// Options for <c>cubebuilder alpha update</c>.
/// </summary>
public sealed class AlphaUpdateOptions
{
    public string FromVersion { get; set; } = string.Empty;
    public string ToVersion { get; set; } = string.Empty;
    public string FromBranch { get; set; } = string.Empty;
    public string OutputBranch { get; set; } = string.Empty;
    public bool Force { get; set; }
    public bool DryRun { get; set; }
    public bool Push { get; set; }
    public string[] RestorePaths { get; set; } = [];
    public bool OpenGhIssue { get; set; }
    public bool UseGhModels { get; set; }
    public bool ShowCommits { get; set; }
    public string MergeMessage { get; set; } = string.Empty;
    public string ConflictMessage { get; set; } = string.Empty;
    public string[] GitConfig { get; set; } = [];
}

/// <summary>
/// Implements <c>cubebuilder alpha update</c> as a 3-way git merge upgrade helper
/// (ancestor -&gt; original + upgrade -&gt; merge -&gt; squashed or full-history output branch)
/// using an injectable <see cref="IGitCommandRunner"/>, optional <see cref="CubebuilderCliOptions.VersionedScaffoldRunner"/>,
/// and optional <see cref="CubebuilderCliOptions.PostGenerateRunner"/>.
/// </summary>
internal sealed class AlphaUpdateRunner(CubebuilderCliOptions options)
{
    internal static readonly string[] DefaultGitConfigs =
    [
        "merge.renameLimit=999999",
        "diff.renameLimit=999999",
        "merge.conflictStyle=merge"
    ];

    private readonly CubebuilderCliOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    public int Run(AlphaUpdateOptions updateOptions)
    {
        ArgumentNullException.ThrowIfNull(updateOptions);

        var fs = _options.FileSystem;
        var git = _options.GitRunner;
        var workDir = fs.GetCurrentDirectory();

        if (updateOptions.FromBranch.Length > 0) ValidateBranch(updateOptions.FromBranch, "--from-branch");
        if (updateOptions.OutputBranch.Length > 0) ValidateBranch(updateOptions.OutputBranch, "--output-branch");

        // Validate and resolve --git-config entries up front
        IReadOnlyList<string> effectiveGitConfigs;
        try
        {
            effectiveGitConfigs = ResolveGitConfigs(updateOptions.GitConfig);
        }
        catch (Exception ex)
        {
            _options.Stderr.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        // 1. Verify git repository
        var insideTree = git.Run(workDir, "rev-parse", "--is-inside-work-tree");
        if (!insideTree.Succeeded || !insideTree.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            _options.Stderr.WriteLine("Error: alpha update requires a git repository.");
            return 1;
        }

        // 2. Reject detached HEAD so rollback and branch orchestration cannot wipe user code
        var currentBranchResult = git.Run(workDir, "rev-parse", "--abbrev-ref", "HEAD");
        if (!currentBranchResult.Succeeded || string.IsNullOrWhiteSpace(currentBranchResult.StandardOutput))
        {
            _options.Stderr.WriteLine("Error: failed to determine current git branch.");
            return 1;
        }

        var startingBranch = currentBranchResult.StandardOutput.Trim();
        if (string.Equals(startingBranch, "HEAD", StringComparison.Ordinal))
        {
            _options.Stderr.WriteLine(
                "Error: repository is in a detached HEAD state. Checkout a branch before running 'alpha update'.");
            return 1;
        }

        // 3. Reject dirty working tree
        var status = git.Run(workDir, "status", "--porcelain");
        if (!status.Succeeded)
        {
            _options.Stderr.WriteLine($"Error: failed to inspect git working tree: {status.StandardError.Trim()}");
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            _options.Stderr.WriteLine(
                "Error: git working tree has uncommitted changes. Commit or stash your changes before running 'alpha update'.");
            return 1;
        }

        // 4. Resolve and verify fromBranch
        var fromBranch = updateOptions.FromBranch;
        if (string.IsNullOrEmpty(fromBranch))
        {
            fromBranch = startingBranch;
        }

        ValidateBranch(fromBranch, "--from-branch");
        var verifyBranch = git.Run(workDir, "rev-parse", "--verify", $"refs/heads/{fromBranch}");
        if (!verifyBranch.Succeeded)
        {
            _options.Stderr.WriteLine($"Error: base branch '{fromBranch}' does not exist.");
            return 1;
        }

        // Pin all reads and the final parent to the verified commit.
        var baseCommit = verifyBranch.StandardOutput.Trim();
        if (baseCommit.Length == 0) throw new InvalidOperationException($"Cannot resolve base branch '{fromBranch}'.");

        // 5. Load PROJECT from fromBranch (not the current branch if they differ)
        IConfig config;
        try
        {
            config = LoadProjectConfigFromBranch(git, workDir, baseCommit, fromBranch);
        }
        catch (Exception ex)
        {
            _options.Stderr.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        // 6. Validate and normalize --restore-path values up front
        var restorePaths = new List<string>();
        try
        {
            foreach (var rawEntry in updateOptions.RestorePaths ?? [])
            {
                if (string.IsNullOrWhiteSpace(rawEntry))
                {
                    continue;
                }

                foreach (var part in rawEntry.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    restorePaths.Add(FileSystemPathGuard.NormalizeRelativePath(part, "restore-path"));
                }
            }
        }
        catch (Exception ex)
        {
            _options.Stderr.WriteLine($"Error: invalid --restore-path: {ex.Message}");
            return 1;
        }

        if (updateOptions.ShowCommits && restorePaths.Count > 0)
        {
            _options.Stderr.WriteLine("Error: the --restore-path flag is not supported with --show-commits.");
            return 1;
        }

        // 7. Resolve versions and output branch name
        var fromVersion = !string.IsNullOrWhiteSpace(updateOptions.FromVersion)
            ? updateOptions.FromVersion.Trim()
            : (!string.IsNullOrWhiteSpace(config.CliVersion) ? config.CliVersion : _options.CliVersion);

        var toVersion = !string.IsNullOrWhiteSpace(updateOptions.ToVersion)
            ? updateOptions.ToVersion.Trim()
            : _options.CliVersion;

        var outputBranch = !string.IsNullOrWhiteSpace(updateOptions.OutputBranch)
            ? updateOptions.OutputBranch
            : $"cubebuilder-update-from-{fromVersion}-to-{toVersion}";

        if (string.Equals(outputBranch, fromBranch, StringComparison.Ordinal))
        {
            _options.Stderr.WriteLine(
                $"Error: --output-branch ('{outputBranch}') cannot be the same as --from-branch ('{fromBranch}'). " +
                "Specify a distinct output branch so the base branch is not overwritten.");
            return 1;
        }

        ValidateBranch(outputBranch, "--output-branch");
        if (!updateOptions.Force)
        {
            var check = git.Run(workDir, "show-ref", "--verify", "--quiet", $"refs/heads/{outputBranch}");
            if (check.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Branch '{outputBranch}' already exists. Pass --force to replace it or choose another --output-branch.");
            }
            if (check.ExitCode != 1)
                throw new InvalidOperationException($"Cannot check output branch '{outputBranch}': {check.StandardError.Trim()}");
        }

        var suffix = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-ffff}-{Guid.NewGuid().ToString("N")[..6]}";
        var ancestorBranch = $"tmp-ancestor-{suffix}";
        var originalBranch = $"tmp-original-{suffix}";
        var upgradeBranch = $"tmp-upgrade-{suffix}";
        var mergeBranch = $"tmp-merge-{suffix}";

        if (updateOptions.DryRun)
        {
            _options.Stdout.WriteLine("Dry-run: alpha update plan");
            _options.Stdout.WriteLine($"  From version : {fromVersion}");
            _options.Stdout.WriteLine($"  To version   : {toVersion}");
            _options.Stdout.WriteLine($"  From branch  : {fromBranch}");
            _options.Stdout.WriteLine($"  Output branch: {outputBranch}");
            _options.Stdout.WriteLine($"  Force        : {updateOptions.Force}");
            _options.Stdout.WriteLine($"  Show commits : {updateOptions.ShowCommits}");
            _options.Stdout.WriteLine($"  Push         : {updateOptions.Push}");
            if (restorePaths.Count > 0)
            {
                _options.Stdout.WriteLine($"  Restore paths: {string.Join(", ", restorePaths)}");
            }

            if (effectiveGitConfigs.Count > 0)
            {
                _options.Stdout.WriteLine($"  Git config   : {string.Join(", ", effectiveGitConfigs)}");
            }

            _options.Stdout.WriteLine($"  Open GH issue: {updateOptions.OpenGhIssue}");
            _options.Stdout.WriteLine($"  Use GH models: {updateOptions.UseGhModels}");
            _options.Stdout.WriteLine($"  Temp branches: {ancestorBranch}, {originalBranch}, {upgradeBranch}, {mergeBranch}");
            _options.Stdout.WriteLine("No branches or files were modified.");
            return 0;
        }

        var fromBinary = ResolveScaffoldBinary(fromVersion, "--from-version");
        var toBinary = ResolveScaffoldBinary(toVersion, "--to-version");
        // Git worktrees omit the ignored bin/ directory installed by make.
        string? workspaceGenerator = null;
        if (git is ProcessGitCommandRunner && _options.VersionedScaffoldRunner is null && _options.PostGenerateRunner is null)
        {
            var root = RunGitOrThrow(git, workDir, "rev-parse", "--show-toplevel").TrimEnd('\r', '\n');
            workspaceGenerator = FindLocalControllerGen(Path.GetFullPath(root));
        }

        var githubRepo = TryGetGitHubRepo(git, workDir);
        var createdTempBranches = new List<string>();
        var liveDir = workDir;
        var tempFs = git is ProcessGitCommandRunner ? new OsFileSystem() : fs;
        workDir = tempFs.CreateTempDirectory("cubebuilder-update-");
        var added = false;
        var keepMergeBranchForManualResolution = false;
        try
        {
            RunGitOrThrow(git, liveDir, "worktree", "add", "--detach", workDir, baseCommit);
            added = true;
            fs = new ScopedFileSystem(tempFs, workDir);
            if (!fs.FileExists(YamlConfigStore.DefaultFileName))
            {
                throw new FileNotFoundException(
                    $"'{YamlConfigStore.DefaultFileName}' file not found on branch '{fromBranch}'.",
                    YamlConfigStore.DefaultFileName);
            }

            // 2. Prepare ancestor branch with clean scaffold + regenerated manifests/code for fromVersion
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", "-b", ancestorBranch, baseCommit);
            createdTempBranches.Add(ancestorBranch);

            RunScaffoldForVersion(fromVersion, fromBinary, fs);
            RunPostScaffoldGeneration(fs, workspaceGenerator);

            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "add", "-A");
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "commit", "--allow-empty", "-m", $"chore(cubebuilder): ancestor scaffold ({fromVersion})");

            // 3. Prepare original branch as a child of ancestor whose tree equals fromBranch's EXACT tree
            //    (clearing ancestor's tree first so user-deleted files are NOT resurrected!)
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", "-b", originalBranch, ancestorBranch);
            createdTempBranches.Add(originalBranch);

            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "rm", "-rf", "--ignore-unmatch", ".");
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", baseCommit, "--", ".");
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "add", "-A");
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "commit", "--allow-empty", "-m", $"chore(cubebuilder): original state from {fromBranch}");

            // 4. Prepare upgrade branch off ancestor with regenerated scaffold + manifests/code for toVersion
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", "-b", upgradeBranch, ancestorBranch);
            createdTempBranches.Add(upgradeBranch);

            RunScaffoldForVersion(toVersion, toBinary, fs);
            RunPostScaffoldGeneration(fs, workspaceGenerator);

            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "add", "-A");
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "commit", "--allow-empty", "-m", $"chore(cubebuilder): upgrade scaffold ({toVersion})");

            // 5. Perform 3-way merge of original into upgrade on merge branch
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", "-b", mergeBranch, upgradeBranch);
            createdTempBranches.Add(mergeBranch);

            var mergeResult = RunGitWithConfig(git, workDir, effectiveGitConfigs, "merge", "--no-edit", "--no-commit", originalBranch);
            var conflictedFiles = Array.Empty<string>();
            if (!mergeResult.Succeeded)
            {
                conflictedFiles = GetUnmergedFiles(git, workDir);
                var isRealMergeConflict = mergeResult.ExitCode == 1 && conflictedFiles.Length > 0;
                if (!isRealMergeConflict)
                {
                    var detail = !string.IsNullOrWhiteSpace(mergeResult.StandardError)
                        ? mergeResult.StandardError.Trim()
                        : mergeResult.StandardOutput.Trim();
                    throw new InvalidOperationException(
                        $"git merge failed (exit code {mergeResult.ExitCode}): {detail}");
                }
            }

            // Resolve conflicts in preserved paths before deciding whether generation is safe.
            if (restorePaths.Count > 0 && conflictedFiles.Length > 0)
            {
                RestorePathsFromBranch(git, workDir, baseCommit, restorePaths);
                conflictedFiles = GetUnmergedFiles(git, workDir);
            }

            var hasConflicts = conflictedFiles.Length > 0;
            if (hasConflicts && !updateOptions.Force)
            {
                // Reproduce the pending merge on the live branch for normal git merge --abort / --continue.
                // Only Git touches the live checkout and it must refuse ignored-file collisions.
                RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", "--detach", "--force", upgradeBranch);
                RunGitWithConfigOrThrow(git, liveDir, effectiveGitConfigs, "checkout", "--no-overwrite-ignore", mergeBranch);
                keepMergeBranchForManualResolution = true;
                var manual = RunGitWithConfig(git, liveDir, effectiveGitConfigs, "merge", "--no-overwrite-ignore", "--no-edit", "--no-commit", originalBranch);
                if (manual.ExitCode != 1 || GetUnmergedFiles(git, liveDir).Length == 0)
                    throw new InvalidOperationException($"Could not prepare manual merge: {manual.StandardError.Trim()}");
                foreach (var path in restorePaths)
                {
                    RunGitOrThrow(git, liveDir, "--literal-pathspecs", "restore", "--staged", "--worktree", $"--source={baseCommit}", "--", path);
                }

                _options.Stderr.WriteLine(
                    BuildConflictGuidance(githubRepo, fromVersion, toVersion, fromBranch, mergeBranch, conflictedFiles));
                return 1;
            }

            // Re-run manifest/code generation after merge when safe (no API or Makefile conflicts).
            if (!HasBlockingCodegenConflicts(conflictedFiles))
            {
                RunPostScaffoldGeneration(fs, workspaceGenerator);
            }

            // 6. Restore after generation, including files newly generated in preserved directories.
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "add", "-A");
            RestorePathsFromBranch(git, workDir, baseCommit, restorePaths);

            var commitMessage = ResolveCommitMessage(updateOptions, fromVersion, toVersion, hasConflicts);

            // 7. Commit merged tree on mergeBranch, then either keep full history (--show-commits)
            //    or squash into a single clean commit on outputBranch off fromBranch.
            RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "commit", "--allow-empty", "-m", commitMessage);

            string targetCommitSha;
            if (updateOptions.ShowCommits)
            {
                var headResult = git.Run(workDir, "rev-parse", "--verify", "HEAD");
                if (!headResult.Succeeded || string.IsNullOrWhiteSpace(headResult.StandardOutput))
                {
                    throw new InvalidOperationException("Failed to resolve the merge commit for --show-commits.");
                }

                targetCommitSha = headResult.StandardOutput.Trim();
            }
            else
            {
                RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "checkout", "--detach", baseCommit);
                RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "read-tree", "--reset", "-u", mergeBranch);
                RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "commit", "--allow-empty", "-m", commitMessage);

                var squashed = git.Run(workDir, "rev-parse", "--verify", "HEAD");
                if (!squashed.Succeeded || string.IsNullOrWhiteSpace(squashed.StandardOutput))
                {
                    throw new InvalidOperationException("Failed to resolve the squashed update commit.");
                }

                targetCommitSha = squashed.StandardOutput.Trim();
            }

            // Let checkout publish the ref and switch branches together. A refused checkout
            // (e.g. an ignored-file collision) then also leaves an existing output ref intact.
            RunGitOrThrow(git, liveDir, "checkout", "--no-overwrite-ignore",
                updateOptions.Force ? "-B" : "-b", outputBranch, targetCommitSha);

            // 8. Optional --push
            if (updateOptions.Push)
            {
                RunGitWithConfigOrThrow(git, workDir, effectiveGitConfigs, "push", "-u", "origin", outputBranch);
            }

            // 9. Optional --open-gh-issue / --use-gh-models
            HandleGitHubIssueOptions(updateOptions, workDir, githubRepo, fromVersion, toVersion, fromBranch, outputBranch, conflictedFiles);

            if (hasConflicts)
            {
                _options.Stdout.WriteLine(
                    $"Update completed with conflicts committed (--force) on branch '{outputBranch}'.");
                _options.Stdout.WriteLine($"Conflicted files: {string.Join(", ", conflictedFiles)}");
                var compareUrl = BuildVersionCompareUrl(githubRepo, fromVersion, toVersion);
                if (compareUrl is not null)
                {
                    _options.Stdout.WriteLine($"Compare URL: {compareUrl}");
                }
            }
            else
            {
                _options.Stdout.WriteLine(
                    $"Update completed cleanly from {fromVersion} to {toVersion} on branch '{outputBranch}'.");
            }

            return 0;
        }
        catch (Exception ex)
        {
            _options.Stderr.WriteLine($"Error: alpha update failed: {ex.Message}");
            return 1;
        }
        finally
        {
            if (added)
            {
                var removal = git.Run(liveDir, "worktree", "remove", "--force", workDir);
                if (!removal.Succeeded)
                    _options.Stderr.WriteLine($"Warning: failed to remove worktree '{workDir}': {removal.StandardError.Trim()}");
            }
            else
            {
                tempFs.DeleteDirectory(workDir, recursive: true);
            }
            CleanupTempBranches(git, liveDir, createdTempBranches, keepMergeBranchForManualResolution ? mergeBranch : outputBranch);
        }
    }

    internal static IReadOnlyList<string> ResolveGitConfigs(string[]? userConfigs)
    {
        var hasDisable = false;
        var filtered = new List<string>();
        if (userConfigs is not null)
        {
            foreach (var raw in userConfigs)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                if (string.Equals(trimmed, "disable", StringComparison.OrdinalIgnoreCase))
                {
                    hasDisable = true;
                    continue;
                }

                var eqIdx = trimmed.IndexOf('=');
                if (eqIdx <= 0)
                {
                    throw new ArgumentException(
                        $"Invalid --git-config entry '{raw}'. Expected 'key=value' or 'disable'.");
                }

                filtered.Add(trimmed);
            }
        }

        if (hasDisable)
        {
            return filtered;
        }

        var combined = new List<string>(DefaultGitConfigs.Length + filtered.Count);
        combined.AddRange(DefaultGitConfigs);
        combined.AddRange(filtered);
        return combined;
    }

    internal static string ResolveCommitMessage(
        AlphaUpdateOptions updateOptions,
        string fromVersion,
        string toVersion,
        bool hasConflicts)
    {
        if (hasConflicts)
        {
            return !string.IsNullOrWhiteSpace(updateOptions.ConflictMessage)
                ? updateOptions.ConflictMessage
                : $"chore(cubebuilder): update scaffold {fromVersion} -> {toVersion} (manual conflict resolution required)";
        }

        return !string.IsNullOrWhiteSpace(updateOptions.MergeMessage)
            ? updateOptions.MergeMessage
            : $"chore(cubebuilder): update scaffold {fromVersion} -> {toVersion}";
    }

    internal static string? ParseGitHubRepoFromRemoteUrl(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return null;
        }

        var trimmed = remoteUrl.Trim();
        string? path = null;
        if (trimmed.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            path = trimmed["https://github.com/".Length..];
        }
        else if (trimmed.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            path = trimmed["http://github.com/".Length..];
        }
        else if (trimmed.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
        {
            path = trimmed["git@github.com:".Length..];
        }
        else if (trimmed.StartsWith("ssh://git@github.com/", StringComparison.OrdinalIgnoreCase))
        {
            path = trimmed["ssh://git@github.com/".Length..];
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        path = path.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? $"{parts[0]}/{parts[1]}" : null;
    }

    internal static string? BuildVersionCompareUrl(string? githubRepo, string fromVersion, string toVersion) =>
        string.IsNullOrWhiteSpace(githubRepo)
            ? null
            : $"https://github.com/{githubRepo}/compare/{fromVersion}...{toVersion}";

    internal static string? BuildBranchCompareUrl(string? githubRepo, string fromBranch, string outputBranch) =>
        string.IsNullOrWhiteSpace(githubRepo)
            ? null
            : $"https://github.com/{githubRepo}/compare/{fromBranch}...{outputBranch}?expand=1";

    internal static string BuildConflictGuidance(
        string? githubRepo,
        string fromVersion,
        string toVersion,
        string fromBranch,
        string mergeBranch,
        IReadOnlyList<string> conflictedFiles)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Error: merge conflicts detected while updating from {fromVersion} to {toVersion} on branch '{mergeBranch}'.");
        sb.AppendLine("Conflicted files:");
        foreach (var file in conflictedFiles)
        {
            sb.AppendLine($"  - {file}");
        }

        var versionCompareUrl = BuildVersionCompareUrl(githubRepo, fromVersion, toVersion);
        if (versionCompareUrl is not null)
        {
            sb.AppendLine($"Compare changes: {versionCompareUrl}");
        }

        sb.AppendLine("Resolution checklist:");
        sb.AppendLine("  1. Resolve conflict markers in the listed files.");
        sb.AppendLine("  2. Regenerate manifests and code: make manifests generate fmt lint");
        sb.AppendLine("  3. Build and verify tests: dotnet test");
        sb.AppendLine("  4. Commit the resolved merge (or re-run with --force to commit conflict markers).");
        _ = fromBranch;
        return sb.ToString().TrimEnd();
    }

    internal static string BuildGitHubIssueBody(
        string? githubRepo,
        string fromVersion,
        string toVersion,
        string fromBranch,
        string outputBranch,
        IReadOnlyList<string> conflictedFiles,
        bool useGhModels)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Description");
        sb.AppendLine();
        sb.AppendLine($"Automated Cubebuilder scaffold update from `{fromVersion}` to `{toVersion}` on branch `{outputBranch}`.");

        var versionCompareUrl = BuildVersionCompareUrl(githubRepo, fromVersion, toVersion);
        if (versionCompareUrl is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"Version compare: {versionCompareUrl}");
        }

        var branchCompareUrl = BuildBranchCompareUrl(githubRepo, fromBranch, outputBranch);
        if (branchCompareUrl is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"Create a Pull Request: {branchCompareUrl}");
        }

        sb.AppendLine();
        sb.AppendLine("## Resolution Checklist");
        if (conflictedFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Manual conflict resolution required for:");
            foreach (var file in conflictedFiles)
            {
                sb.AppendLine($"- [ ] Resolve conflicts in `{file}`");
            }
        }

        sb.AppendLine("- [ ] Run `make manifests generate fmt lint`");
        sb.AppendLine("- [ ] Build and run `dotnet test`");
        sb.AppendLine("- [ ] Review changes and merge the upgrade branch");

        if (useGhModels)
        {
            sb.AppendLine();
            sb.AppendLine("_(GitHub Models summary requested via `--use-gh-models`.)_");
        }

        return sb.ToString().TrimEnd();
    }

    private static string? TryGetGitHubRepo(IGitCommandRunner git, string workDir)
    {
        var remote = git.Run(workDir, "remote", "get-url", "origin");
        return remote.Succeeded ? ParseGitHubRepoFromRemoteUrl(remote.StandardOutput) : null;
    }

    private static bool HasBlockingCodegenConflicts(string[] conflictedFiles)
    {
        foreach (var file in conflictedFiles)
        {
            var normalized = file.Replace('\\', '/');
            if (string.Equals(normalized, "Makefile", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("Api/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateBranch(string name, string option)
    {
        if (name is "" or "HEAD" or "@" || name.StartsWith('-') || name.EndsWith('.')
            || name.Contains("..", StringComparison.Ordinal) || name.Contains("@{", StringComparison.Ordinal)
            || name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "~^:?*[\\".Contains(c))
            || name.Split('/').Any(part => part.Length == 0 || part.StartsWith('.') || part.EndsWith(".lock", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Invalid Git branch name for {option}: '{name}'.");
        }
    }

    private void RunScaffoldForVersion(string version, string? binaryPath, IFileSystem fs)
    {
        if (_options.VersionedScaffoldRunner is not null)
        {
            var exitCode = _options.VersionedScaffoldRunner(version, fs);
            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Versioned scaffold runner failed for version '{version}' (exit code {exitCode}).");
            }
        }
        else if (binaryPath is not null)
        {
            RunExternalVersionedGenerate(binaryPath, fs.GetCurrentDirectory(), version);
        }
        else
        {
            var generator = new AlphaGenerateRunner(_options.WithFileSystemOverride(fs));
            generator.Run(inputDir: ".", outputDir: null);
        }
    }

    private void RunPostScaffoldGeneration(IFileSystem fs, string? workspaceGenerator)
    {
        if (_options.PostGenerateRunner is not null)
        {
            var exitCode = _options.PostGenerateRunner(fs);
            if (exitCode != 0)
            {
                _options.Stderr.WriteLine(
                    $"Warning: post-scaffold manifest/code generation exited with code {exitCode}.");
            }

            return;
        }

        if (_options.VersionedScaffoldRunner is not null || _options.GitRunner is not ProcessGitCommandRunner)
        {
            return;
        }

        var workDir = fs.GetCurrentDirectory();
        var controllerGen = workspaceGenerator ?? FindLocalControllerGen(workDir) ?? FindControllerGenOnPath();
        if (controllerGen is null)
        {
            return;
        }

        var manifestResult = PluginUtil.RunCommandAsync(
            controllerGen,
            [
                "rbac:roleName=manager-role",
                "crd",
                "webhook",
                "paths=./...",
                "output:crd:artifacts:config=config/crd/bases",
                "output:rbac:artifacts:config=config/rbac",
                "output:webhook:artifacts:config=config/webhook"
            ],
            workDir).GetAwaiter().GetResult();

        if (!manifestResult.Succeeded)
        {
            _options.Stderr.WriteLine(
                $"Warning: controller-gen manifests generation failed (exit code {manifestResult.ExitCode}): {manifestResult.StandardError.Trim()}");
        }

        var objectArg = fs.FileExists(CSharpPluginConstants.BoilerplatePath)
            ? $"object:headerFile={CSharpPluginConstants.BoilerplatePath},year={DateTime.UtcNow.Year}"
            : "object";

        var objectResult = PluginUtil.RunCommandAsync(
            controllerGen,
            [objectArg, "paths=./..."],
            workDir).GetAwaiter().GetResult();

        if (!objectResult.Succeeded)
        {
            _options.Stderr.WriteLine(
                $"Warning: controller-gen object generation failed (exit code {objectResult.ExitCode}): {objectResult.StandardError.Trim()}");
        }
    }

    private static string ControllerGenExecutable => OperatingSystem.IsWindows() ? "controller-gen.exe" : "controller-gen";

    private static string? FindLocalControllerGen(string directory)
    {
        var path = Path.Combine(directory, "bin", ControllerGenExecutable);
        return File.Exists(path) ? path : null;
    }

    private static string? FindControllerGenOnPath()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(dir, ControllerGenExecutable);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private string? ResolveScaffoldBinary(string version, string flag)
    {
        static string Normalize(string value) => value.StartsWith('v') ? value[1..] : value;

        var normalized = Normalize(version);
        if (_options.VersionedScaffoldRunner is not null ||
            string.Equals(normalized, Normalize(_options.CliVersion), StringComparison.Ordinal))
        {
            return null;
        }

        if (normalized is "" or "." or ".." || normalized.Contains('/') || normalized.Contains('\\'))
        {
            throw new InvalidOperationException($"Invalid {flag} '{version}'. Expected a release version.");
        }

        var exeSuffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("CUBEBUILDER_BINARY_DIR") is { Length: > 0 } configuredDir)
        {
            candidates.Add(Path.Combine(configuredDir, $"cubebuilder-{normalized}{exeSuffix}"));
            candidates.Add(Path.Combine(configuredDir, $"cubebuilder-v{normalized}{exeSuffix}"));
            candidates.Add(Path.Combine(configuredDir, normalized, $"cubebuilder{exeSuffix}"));
            candidates.Add(Path.Combine(configuredDir, $"v{normalized}", $"cubebuilder{exeSuffix}"));
        }

        if (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home)
        {
            var cacheRoot = Path.Combine(home, ".cache", "cubebuilder", "releases");
            candidates.Add(Path.Combine(cacheRoot, normalized, $"cubebuilder{exeSuffix}"));
            candidates.Add(Path.Combine(cacheRoot, $"v{normalized}", $"cubebuilder{exeSuffix}"));
        }

        if (_options.GitRunner is ProcessGitCommandRunner && candidates.FirstOrDefault(File.Exists) is { } binary)
        {
            return Path.GetFullPath(binary);
        }

        throw new InvalidOperationException(
            $"Cannot resolve {flag} '{version}'. The running CLI is '{_options.CliVersion}'. " +
            $"Install cubebuilder-{normalized}{exeSuffix} in CUBEBUILDER_BINARY_DIR or select the current version.");
    }

    private static void RunExternalVersionedGenerate(string binaryPath, string targetDirectory, string version)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(binaryPath)
        {
            WorkingDirectory = targetDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("alpha");
        psi.ArgumentList.Add("generate");

        using var proc = System.Diagnostics.Process.Start(psi)
                         ?? throw new InvalidOperationException($"Failed to start cubebuilder binary '{binaryPath}' for version '{version}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(120_000))
        {
            proc.Kill(entireProcessTree: true);
            throw new TimeoutException($"Timed out running '{binaryPath} alpha generate' for version '{version}'.");
        }

        Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"'{binaryPath} alpha generate' failed for version '{version}' (exit code {proc.ExitCode}): {stderr.Trim()}");
        }
    }

    private static IConfig LoadProjectConfigFromBranch(
        IGitCommandRunner git,
        string workDir,
        string baseCommit,
        string fromBranch)
    {
        var showResult = git.Run(workDir, "show", $"{baseCommit}:{YamlConfigStore.DefaultFileName}");
        if (!showResult.Succeeded || string.IsNullOrWhiteSpace(showResult.StandardOutput))
        {
            throw new FileNotFoundException(
                $"'{YamlConfigStore.DefaultFileName}' file not found on branch '{fromBranch}'.",
                YamlConfigStore.DefaultFileName);
        }

        var memFs = new InMemoryFileSystem();
        memFs.WriteAllText(YamlConfigStore.DefaultFileName, showResult.StandardOutput);
        var store = new YamlConfigStore(memFs);
        store.Load();
        return store.Config!;
    }

    private void RestorePathsFromBranch(
        IGitCommandRunner git,
        string workDir,
        string fromBranch,
        IReadOnlyList<string> restorePaths)
    {
        foreach (var path in restorePaths)
        {
            RunGitOrThrow(git, workDir, "--literal-pathspecs", "rm", "-rf", "--ignore-unmatch", "--", path);

            var existsInBase = git.Run(workDir, "cat-file", "-e", $"{fromBranch}:{path}");
            if (!existsInBase.Succeeded)
            {
                _options.Stdout.WriteLine(
                    $"Notice: restore path '{path}' did not exist on branch '{fromBranch}'; keeping it removed.");
                continue;
            }

            var checkoutResult = git.Run(workDir, "--literal-pathspecs", "checkout", fromBranch, "--", path);
            if (!checkoutResult.Succeeded)
            {
                var detail = !string.IsNullOrWhiteSpace(checkoutResult.StandardError)
                    ? checkoutResult.StandardError.Trim()
                    : checkoutResult.StandardOutput.Trim();
                throw new InvalidOperationException(
                    $"Failed to restore path '{path}' from '{fromBranch}': {detail}");
            }
        }
    }

    private void HandleGitHubIssueOptions(
        AlphaUpdateOptions updateOptions,
        string workDir,
        string? githubRepo,
        string fromVersion,
        string toVersion,
        string fromBranch,
        string outputBranch,
        string[] conflictedFiles)
    {
        if (!updateOptions.OpenGhIssue)
        {
            if (updateOptions.UseGhModels)
            {
                _options.Stdout.WriteLine(
                    "Notice: --use-gh-models has no effect without --open-gh-issue.");
            }

            return;
        }

        if (_options.GitRunner is not ProcessGitCommandRunner)
        {
            _options.Stdout.WriteLine(
                "Notice: skipping GitHub issue creation (--open-gh-issue) under non-process git runner.");
            return;
        }

        try
        {
            var ghCheck = PluginUtil.RunCommandAsync("gh", ["--version"], workDir).GetAwaiter().GetResult();
            if (!ghCheck.Succeeded)
            {
                _options.Stdout.WriteLine(
                    "Notice: 'gh' CLI is unavailable; skipping GitHub issue creation (--open-gh-issue).");
                return;
            }

            var title = $"[Action Required] Upgrade the Scaffold: {fromVersion} -> {toVersion}";
            var body = BuildGitHubIssueBody(
                githubRepo,
                fromVersion,
                toVersion,
                fromBranch,
                outputBranch,
                conflictedFiles,
                updateOptions.UseGhModels);

            var issueResult = PluginUtil.RunCommandAsync(
                "gh",
                ["issue", "create", "--title", title, "--body", body],
                workDir).GetAwaiter().GetResult();

            if (issueResult.Succeeded)
            {
                _options.Stdout.WriteLine($"Opened GitHub issue: {issueResult.StandardOutput.Trim()}");
            }
            else
            {
                var detail = !string.IsNullOrWhiteSpace(issueResult.StandardError)
                    ? issueResult.StandardError.Trim()
                    : issueResult.StandardOutput.Trim();
                _options.Stdout.WriteLine(
                    $"Notice: could not create GitHub issue via 'gh' ({detail}); update branch '{outputBranch}' was preserved.");
            }
        }
        catch (Exception ex)
        {
            _options.Stdout.WriteLine(
                $"Notice: 'gh' CLI unavailable ({ex.Message}); skipping GitHub issue creation.");
        }
    }

    private static string[] GetUnmergedFiles(IGitCommandRunner git, string workDir)
    {
        var conflictList = git.Run(workDir, "diff", "--name-only", "--diff-filter=U");
        if (!conflictList.Succeeded)
        {
            return [];
        }

        return conflictList.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static CommandResult RunGitWithConfig(
        IGitCommandRunner git,
        string workDir,
        IReadOnlyList<string> gitConfigs,
        params string[] args)
    {
        if (gitConfigs.Count == 0)
        {
            return git.Run(workDir, args);
        }

        var fullArgs = new string[gitConfigs.Count * 2 + args.Length];
        var pos = 0;
        foreach (var cfg in gitConfigs)
        {
            fullArgs[pos++] = "-c";
            fullArgs[pos++] = cfg;
        }

        Array.Copy(args, 0, fullArgs, pos, args.Length);
        return git.Run(workDir, fullArgs);
    }

    private static void RunGitWithConfigOrThrow(
        IGitCommandRunner git,
        string workDir,
        IReadOnlyList<string> gitConfigs,
        params string[] args)
    {
        var result = RunGitWithConfig(git, workDir, gitConfigs, args);
        if (!result.Succeeded)
        {
            var detail = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed (exit code {result.ExitCode}): {detail}");
        }
    }

    private static string RunGitOrThrow(IGitCommandRunner git, string workDir, params string[] args)
    {
        var result = git.Run(workDir, args);
        if (!result.Succeeded)
        {
            var detail = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed (exit code {result.ExitCode}): {detail}");
        }

        return result.StandardOutput;
    }

    private static void CleanupTempBranches(
        IGitCommandRunner git,
        string workDir,
        IEnumerable<string> tempBranches,
        string keepBranch)
    {
        foreach (var branch in tempBranches)
        {
            if (string.Equals(branch, keepBranch, StringComparison.Ordinal))
            {
                continue;
            }

            git.Run(workDir, "branch", "-D", branch);
        }
    }
}
