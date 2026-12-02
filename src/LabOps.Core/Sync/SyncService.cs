using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LabOps.Core.Repositories;

namespace LabOps.Core.Sync;

/// <summary>Where the local copy stands relative to GitHub.</summary>
public enum SyncState
{
    Unknown,
    UpToDate,
    Behind,
    Ahead,
    Diverged,
    Syncing,
    Conflict,
    Offline,
    Error,
}

/// <summary>Everything the status bar shows about syncing.</summary>
public sealed record SyncStatus(
    SyncState State,
    int Ahead = 0,
    int Behind = 0,
    IReadOnlyList<string>? LocalChanges = null,
    string? Message = null,
    DateTimeOffset? LastSynced = null)
{
    public IReadOnlyList<string> Changes => LocalChanges ?? [];
}

/// <summary>Someone else changed the same quote or project. Nothing was lost; the user's commit is kept locally.</summary>
/// <param name="Files">The files in conflict.</param>
/// <param name="Items">The quote numbers or project names they belong to.</param>
/// <param name="OtherAuthor">Who made the change on GitHub, when known.</param>
public sealed record SyncConflict(IReadOnlyList<string> Files, IReadOnlyList<string> Items, string? OtherAuthor)
{
    public string Message
    {
        get
        {
            var who = string.IsNullOrWhiteSpace(OtherAuthor) ? "Someone else" : OtherAuthor;
            var what = Items.Count > 0 ? string.Join(", ", Items) : string.Join(", ", Files);
            return $"{who} changed {what} at the same time. Your change is saved on this computer but "
                + "has not been shared. You can redo your change on top of the latest version.";
        }
    }
}

/// <summary>The outcome of saving and syncing.</summary>
/// <param name="Committed">A commit was made.</param>
/// <param name="Pushed">It reached GitHub.</param>
/// <param name="Conflict">Someone else changed the same item; nothing was shared.</param>
/// <param name="Error">Something else stopped the save or the sync.</param>
/// <param name="Refused">
/// The pre-commit check's errors, when it refused the commit. Nothing was committed, and the
/// files are left as they are for the user (or Claude) to fix.
/// </param>
public sealed record SaveResult(
    bool Committed, bool Pushed, SyncConflict? Conflict = null, string? Error = null, IReadOnlyList<string>? Refused = null)
{
    public bool Succeeded => Conflict is null && Error is null;
}

/// <summary>Rebuilds an item's generated files; used to resolve conflicts in them.</summary>
public interface IGeneratedFileRebuilder
{
    /// <summary>Rebuilds the item in <paramref name="folder"/> (relative, forward slashes).</summary>
    Task RebuildAsync(string folder, CancellationToken cancellationToken);
}

/// <summary>For a repository with no generated files in its item folders.</summary>
public sealed class NoGeneratedFiles : IGeneratedFileRebuilder
{
    public Task RebuildAsync(string folder, CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"{folder} has no generated files to rebuild.");
}

/// <summary>A problem the pre-commit check found in what is staged.</summary>
public sealed record CommitProblem(string Level, string Message)
{
    public bool IsError => string.Equals(Level, "ERROR", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"{Level}: {Message}";
}

/// <summary>
/// Judges what is staged before it is committed (the projects repository's pre-commit check).
/// Git history keeps whatever is committed, so this runs before the commit, never after.
/// </summary>
public interface IPreCommitCheck
{
    Task<IReadOnlyList<CommitProblem>> CheckStagedAsync(CancellationToken cancellationToken);
}

/// <summary>The pre-commit check refused the staged files.</summary>
public sealed class CommitRefusedException(IReadOnlyList<string> problems)
    : Exception("The pre-commit check refused the commit: " + string.Join("; ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>
/// Keeps the local clone and GitHub in step the way pwiz-ai does: commit directly to main,
/// always rebase before pushing, never create a merge commit, never force-push.
/// </summary>
/// <remarks>
/// <para>
/// Quotes and projects live in separate folders, so two people working on different ones
/// touch different files and a rebase replays one person's commit on top of the other's with no
/// conflict at all. That is the normal case, and it needs nothing from the user.
/// </para>
/// <para>
/// Generated files (calculation.md and quote.md) can conflict when two people change the same
/// quote's inputs in compatible ways, or when quote.py itself changed. They are never merged by
/// hand: the conflict is resolved by rebuilding them from the merged quote.yaml, which is what
/// they would have contained anyway. The README index is taken from GitHub, where a workflow
/// regenerates it.
/// </para>
/// <para>
/// A conflict in anything a person edits, quote.yaml or project.yaml above all, is real, and
/// guessing would lose someone's work. The rebase is aborted, the user's commit stays on this
/// computer, and the user is told who changed it.
/// </para>
/// <para>
/// In a repository whose profile checks commits, the staged files must pass the pre-commit check
/// before anything is committed.
/// </para>
/// Every operation runs under one lock, so a background fetch can never overlap a save.
/// </remarks>
public sealed partial class SyncService
{
    private const string Remote = "origin";
    private const string Branch = "main";
    private const int MaxPushAttempts = 3;

    private readonly GitClient _git;
    private readonly RepositoryProfile _profile;
    private readonly IGeneratedFileRebuilder _rebuilder;
    private readonly IPreCommitCheck? _check;
    private readonly ILogger<SyncService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sharingLock = new();
    private Task _sharing = Task.CompletedTask;

    public SyncService(
        GitClient git, RepositoryProfile profile, IGeneratedFileRebuilder rebuilder, IPreCommitCheck? check = null,
        ILogger<SyncService>? log = null)
    {
        if (profile.ChecksCommits && check is null)
        {
            throw new ArgumentException($"The {profile.Id} repository needs a pre-commit check.", nameof(check));
        }

        _git = git;
        _profile = profile;
        _rebuilder = rebuilder;
        _check = check;
        _log = log ?? NullLogger<SyncService>.Instance;
    }

    public RepositoryProfile Profile => _profile;

    /// <summary>Raised when the status changes. May fire on a background thread.</summary>
    public event Action<SyncStatus>? StatusChanged;

    /// <summary>Raised after a sync brought in other people's commits, so the list should reload.</summary>
    public event Action? RepositoryUpdated;

    public SyncStatus Status { get; private set; } = new(SyncState.Unknown);

    /// <summary>
    /// The environment variable that tells LabOps-Projects' pre-commit hook which staged tree this
    /// app has just checked, so the hook need not check the same tree again.
    /// </summary>
    public const string CheckedTreeVariable = "LABOPS_CHECKED_TREE";

    /// <summary>The same, by the app's earlier name, for a clone whose hook predates the rename.</summary>
    public const string LegacyCheckedTreeVariable = "CHARGESTATE_CHECKED_TREE";

    /// <summary>
    /// True when this copy finished a sync with GitHub within <paramref name="span"/> and nothing
    /// has gone wrong since: then a fetch before the next change would almost always find nothing.
    /// </summary>
    public bool SyncedWithin(TimeSpan span) =>
        Status is { State: SyncState.UpToDate or SyncState.Ahead, LastSynced: { } last } && DateTimeOffset.Now - last < span;

    /// <summary>Completes when every share started with <see cref="ShareAsync"/> so far has finished.</summary>
    public Task WhenIdleAsync()
    {
        lock (_sharingLock)
        {
            return _sharing;
        }
    }

    /// <summary>
    /// Shares local commits with GitHub (and brings in others' work), as <see cref="SyncAsync"/>,
    /// while the caller carries on. <see cref="WhenIdleAsync"/> waits for it.
    /// </summary>
    public Task<SaveResult> ShareAsync(CancellationToken cancellationToken = default)
    {
        lock (_sharingLock)
        {
            var share = SyncAsync(cancellationToken);
            var before = _sharing;
            _sharing = Task.WhenAll(before, share);
            return share;
        }
    }

    /// <summary>
    /// Commits the given paths (if anything changed) without contacting GitHub; follow it with
    /// <see cref="ShareAsync"/>. The screen can show the change as soon as this returns, instead
    /// of after a fetch, rebase and push.
    /// </summary>
    public async Task<SaveResult> SaveLocallyAsync(IEnumerable<string> paths, string message, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Publish(Status with { State = SyncState.Syncing, Message = "Saving..." });
            var committed = await CommitAsync(paths.ToList(), message, cancellationToken).ConfigureAwait(false);
            var status = await ReadStatusAsync(cancellationToken).ConfigureAwait(false);

            // With nothing committed the status keeps its own words ("Up to date"); clearing them
            // left the status bar showing the state's code name, "UpToDate".
            Publish(status with
            {
                Message = committed ? "Saved; sharing with GitHub..." : status.Message,
                LastSynced = Status.LastSynced,
            });
            return new SaveResult(committed, false);
        }
        catch (CommitRefusedException refused)
        {
            const string text = "Not saved: the check found problems in the files.";
            Publish((await ReadStatusAsync(cancellationToken).ConfigureAwait(false)) with { State = SyncState.Error, Message = text });
            return new SaveResult(false, false, Error: text, Refused: refused.Problems);
        }
        catch (GitException ex)
        {
            Publish(new SyncStatus(SyncState.Error, Message: Friendly(ex.Message), LastSynced: Status.LastSynced));
            return new SaveResult(false, false, Error: Friendly(ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-reads ahead/behind and local changes, fetching first when asked.</summary>
    public async Task<SyncStatus> RefreshAsync(bool fetch, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (fetch)
            {
                var fetched = await _git.RunAsync(["fetch", "--quiet", Remote, Branch], cancellationToken).ConfigureAwait(false);
                if (!fetched.Succeeded)
                {
                    return Publish(new SyncStatus(OfflineOrError(fetched.ErrorText), Message: Friendly(fetched.ErrorText),
                        LastSynced: Status.LastSynced));
                }
            }

            return Publish(await ReadStatusAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Commits the given paths (if anything changed) and syncs with GitHub.</summary>
    /// <param name="paths">Paths relative to the repository, usually item folders.</param>
    /// <param name="message">Commit message, for example <c>MacCoss-2026-NWU-SC: draft</c>.</param>
    public async Task<SaveResult> SaveAsync(IEnumerable<string> paths, string message, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Publish(Status with { State = SyncState.Syncing, Message = "Saving..." });
            var committed = await CommitAsync(paths.ToList(), message, cancellationToken).ConfigureAwait(false);
            var result = await SyncCoreAsync(cancellationToken).ConfigureAwait(false);
            return result with { Committed = committed };
        }
        catch (CommitRefusedException refused)
        {
            const string text = "Not saved: the check found problems in the files.";
            Publish((await ReadStatusAsync(cancellationToken).ConfigureAwait(false)) with { State = SyncState.Error, Message = text });
            return new SaveResult(false, false, Error: text, Refused: refused.Problems);
        }
        catch (GitException ex)
        {
            Publish(new SyncStatus(SyncState.Error, Message: Friendly(ex.Message), LastSynced: Status.LastSynced));
            return new SaveResult(false, false, Error: Friendly(ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Every file changed in the copy and not committed, one by one, split into records and rule
    /// files (see <see cref="UnsavedChanges"/>). The status bar's count is the same changes.
    /// </summary>
    public async Task<UnsavedChanges> ReadUnsavedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // -z gives paths as they are, and all untracked files one by one rather than a new
            // folder as one line, so each can be chosen.
            var output = await _git.RequireAsync(["status", "--porcelain=v1", "-z", "--untracked-files=all"], cancellationToken)
                .ConfigureAwait(false);
            return UnsavedChanges.Parse(output, _profile);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// What changed in one unsaved file, as lines taken out (-) and added (+), so a person can judge
    /// a change made outside the app before saving it. A new file is shown whole.
    /// </summary>
    public async Task<string> DiffAsync(UnsavedFile file, CancellationToken cancellationToken = default)
    {
        if (file.Change == "new" && file.OriginalPath is null && _git.RepositoryPath is { } root
            && await _git.RunAsync(["ls-files", "--error-unmatch", "--", file.Path], cancellationToken).ConfigureAwait(false) is { Succeeded: false })
        {
            return await NewFileTextAsync(Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar)), cancellationToken)
                .ConfigureAwait(false);
        }

        var diff = await _git.RunAsync(["-c", "core.quotePath=false", "diff", "--no-color", "HEAD", "--", .. file.Paths], cancellationToken)
            .ConfigureAwait(false);
        return diff.Succeeded
            ? string.IsNullOrWhiteSpace(diff.StandardOutput) ? "No difference from the saved version." : diff.StandardOutput
            : Friendly(diff.ErrorText);
    }

    /// <summary>A file git does not know yet, every line as added; a binary file (a spreadsheet, say) by its size.</summary>
    internal static async Task<string> NewFileTextAsync(string path, CancellationToken ct)
    {
        const int largest = 1_000_000;
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return "The file is no longer there.";
        }

        // The size first: a raw file or a large attachment is never read just to say it is too big.
        var bytes = info.Length > largest ? [] : await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (info.Length > largest || bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).Contains((byte)0))
        {
            return $"A new file of {Math.Max(1, (info.Length + 1023) / 1024):N0} KB, which cannot be shown as text.";
        }

        var lines = System.Text.Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        return "A new file:\n\n" + string.Join("\n", lines.Select(l => "+" + l));
    }

    /// <summary>
    /// Saves changes made outside the app (by a Claude session in a terminal, or <c>labops</c> run by
    /// hand): commits exactly <paramref name="files"/>, after the same pre-commit check as any save,
    /// and syncs. Nothing else is committed, even when it is already staged; a refused change is
    /// unstaged and left in the files. While a rebase is in progress (one started by hand in a
    /// terminal, most likely by the same session that made the changes) nothing is committed: the
    /// commit would land inside that rebase.
    /// </summary>
    public Task<SaveResult> SaveChangesAsync(IReadOnlyList<UnsavedFile> files, CancellationToken cancellationToken = default) =>
        RebaseInProgress ? Task.FromResult(new SaveResult(false, false, Error: RebaseByHandMessage))
        : files.Count == 0 ? SyncAsync(cancellationToken)
        : SaveAsync([.. files.SelectMany(f => f.Paths).Distinct(StringComparer.Ordinal)], UnsavedChanges.CommitMessage(files),
            cancellationToken);

    /// <summary>True while a rebase is stopped partway in this copy, whoever started it.</summary>
    public bool RebaseInProgress => _git.RebaseInProgress();

    /// <summary>What to tell the person while a rebase started outside LabOps is in progress.</summary>
    public const string RebaseByHandMessage =
        "A rebase started outside LabOps is in progress in this copy. Finish it there (or run git rebase --abort); "
        + "LabOps leaves it alone and syncs once it is done.";

    /// <summary>Brings in other people's work and shares any local commits.</summary>
    public async Task<SaveResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SyncCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (GitException ex)
        {
            Publish(new SyncStatus(SyncState.Error, Message: Friendly(ex.Message), LastSynced: Status.LastSynced));
            return new SaveResult(false, false, Error: Friendly(ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// After a conflict: keeps the user's version on a local branch and moves main back to
    /// GitHub's version, so syncing works again and nothing is lost.
    /// </summary>
    /// <remarks>
    /// The branch stays on this computer. Its name goes to Claude, which can read the set-aside
    /// change with <c>git show</c> (allowed, read-only) and reapply it to the current version.
    /// That commit skips the pre-commit check: it never leaves this computer, and refusing it
    /// would leave the user's work uncommitted when main is reset.
    /// </remarks>
    /// <returns>The name of the branch holding the user's version.</returns>
    public async Task<string> SetAsideAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Uncommitted changes outside the item folder (CLAUDE.md, a skill, the hook, edited in a
            // terminal and not chosen for saving) are no part of the conflict, and the reset below
            // would erase them: they are kept in git's stash and put back after it. Should that
            // fail, the set-aside stops here rather than lose them.
            var stashes = await StashCountAsync(cancellationToken).ConfigureAwait(false);
            await _git.RequireAsync(["stash", "push", "--include-untracked", "--quiet",
                "-m", "LabOps: files outside the item folder, kept through a set-aside",
                "--", ".", $":(exclude){_profile.RootFolder}"], cancellationToken).ConfigureAwait(false);
            var stashed = await StashCountAsync(cancellationToken).ConfigureAwait(false) > stashes;

            // Anything not yet committed in the item folder goes onto the set-aside branch too, before the reset.
            await CommitAsync([_profile.RootFolder], "Set aside after a conflict", cancellationToken, localOnly: true).ConfigureAwait(false);

            var branch = $"set-aside/{DateTime.Now:yyyyMMdd-HHmmss}";
            await _git.RequireAsync(["branch", branch, "HEAD"], cancellationToken).ConfigureAwait(false);
            await _git.RequireAsync(["fetch", "--quiet", Remote, Branch], cancellationToken).ConfigureAwait(false);
            await _git.RequireAsync(["reset", "--hard", $"{Remote}/{Branch}"], cancellationToken).ConfigureAwait(false);
            _log.LogWarning("Set the local version aside on {Branch} and reset main to GitHub.", branch);
            if (stashed && await _git.RunAsync(["stash", "pop", "--quiet"], cancellationToken).ConfigureAwait(false) is { Succeeded: false } popped)
            {
                _log.LogWarning("Could not put back the changes outside the item folder; they stay in git's stash: {Error}",
                    popped.ErrorText.Trim());
            }

            Publish((await ReadStatusAsync(cancellationToken).ConfigureAwait(false)) with { LastSynced = DateTimeOffset.Now });
            RepositoryUpdated?.Invoke();
            return branch;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> CommitAsync(IReadOnlyList<string> paths, string message, CancellationToken ct, bool localOnly = false)
    {
        if (paths.Count == 0)
        {
            return false;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // A path gone from both the files and the index (a git rm or git mv already staged in a
        // terminal) would stop git add with "did not match any files"; its change is staged already.
        var present = await PresentAsync(paths, ct).ConfigureAwait(false);
        if (present.Count > 0)
        {
            await _git.RequireAsync(["add", "-A", "--", .. present], ct).ConfigureAwait(false);
        }
        if (!localOnly)
        {
            await UnstageOthersAsync(paths, ct).ConfigureAwait(false);
        }

        // Exit code 1 means something is staged; 0 means there is nothing to commit.
        var staged = await _git.RunAsync(["diff", "--cached", "--quiet"], ct).ConfigureAwait(false);
        if (staged.ExitCode == 0)
        {
            return false;
        }

        if (_check is not null && !localOnly)
        {
            var errors = (await _check.CheckStagedAsync(ct).ConfigureAwait(false)).Where(p => p.IsError).ToList();
            if (errors.Count > 0)
            {
                // Unstage, so nothing refused waits in the index for a later commit to pick up.
                await _git.RunAsync(["reset", "--quiet", "--", .. paths], ct).ConfigureAwait(false);
                _log.LogWarning("The pre-commit check refused {Message}: {Problems}", message, string.Join("; ", errors));
                throw new CommitRefusedException(errors.Select(e => e.Message).ToList());
            }
        }

        // The repository's own hook (if any) runs too, except for a local-only set-aside commit.
        // When the check above has just passed, the hook is told which staged tree it passed
        // (git write-tree names the index exactly), and skips checking that same tree again.
        string[] commit = localOnly ? ["commit", "--quiet", "--no-verify", "-m", message] : ["commit", "--quiet", "-m", message];
        var environment = new Dictionary<string, string?>();
        if (_check is not null && !localOnly)
        {
            var tree = (await _git.RequireAsync(["write-tree"], ct).ConfigureAwait(false)).Trim();
            environment[CheckedTreeVariable] = tree;
            environment[LegacyCheckedTreeVariable] = tree;
        }

        var committed = await _git.RunAsync(commit, environment, ct).ConfigureAwait(false);
        if (!committed.Succeeded)
        {
            throw new GitException(committed.ErrorText);
        }

        _log.LogInformation("Committed: {Message} ({Milliseconds} ms)", message,
            (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return true;
    }

    /// <summary>The paths that are in the working folder or the index, which git add can take.</summary>
    private async Task<IReadOnlyList<string>> PresentAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var root = _git.RepositoryPath ?? "";
        var missing = paths.Where(p => !Path.Exists(Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar)))).ToList();
        if (missing.Count == 0)
        {
            return paths;
        }

        var tracked = (await _git.RequireAsync(["ls-files", "-z", "--", .. missing], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var gone = missing.Where(p =>
        {
            var scope = p.TrimEnd('/');
            return !tracked.Any(t => t == scope || t.StartsWith(scope + "/", StringComparison.Ordinal));
        }).ToHashSet(StringComparer.Ordinal);
        return [.. paths.Where(p => !gone.Contains(p))];
    }

    /// <summary>
    /// Unstages anything staged outside <paramref name="paths"/>, so a commit holds only what it
    /// was asked to save. A Claude session or a terminal can stage a file with <c>git add</c>
    /// (CLAUDE.md, say); <c>git commit</c> commits the whole index, so without this the next save
    /// of a step would share that file with everyone, unseen. The change stays in the file.
    /// </summary>
    private async Task UnstageOthersAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var scopes = paths.Select(p => p.TrimEnd('/')).ToList();
        var staged = (await _git.RequireAsync(["diff", "--cached", "--name-only", "-z", "--no-renames"], ct).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var others = staged.Where(f => !scopes.Any(s => s is "" or "." || f == s || f.StartsWith(s + "/", StringComparison.Ordinal)))
            .ToList();
        if (others.Count == 0)
        {
            return;
        }

        _log.LogInformation("Left out of the commit, staged elsewhere: {Files}", string.Join(", ", others));
        await _git.RequireAsync(["reset", "--quiet", "--", .. others], ct).ConfigureAwait(false);
    }

    private async Task<SaveResult> SyncCoreAsync(CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await SyncCoreUntimedAsync(ct).ConfigureAwait(false);
        _log.LogDebug("Synced with GitHub ({Milliseconds} ms): {Outcome}",
            (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            result.Pushed ? "pushed" : result.Succeeded ? "nothing to push" : result.Conflict is not null ? "conflict" : result.Error);
        return result;
    }

    private async Task<SaveResult> SyncCoreUntimedAsync(CancellationToken ct)
    {
        Publish(Status with { State = SyncState.Syncing, Message = "Syncing with GitHub..." });

        if (_git.RebaseInProgress())
        {
            if (!File.Exists(await RebaseMarkerAsync(ct).ConfigureAwait(false)))
            {
                // Someone is rebasing by hand (in a terminal, or a Claude session there): theirs to finish.
                return Stopped(await ReadStatusAsync(ct).ConfigureAwait(false), RebaseByHandMessage);
            }

            // One an earlier sync started and could neither finish nor abort: put the copy back first.
            _log.LogWarning("A rebase LabOps started was left partway; restoring the copy to where it started.");
            if (await AbortRebaseAsync(ct).ConfigureAwait(false) is { } kept)
            {
                return Stopped(await ReadStatusAsync(ct).ConfigureAwait(false), kept);
            }
        }

        for (var attempt = 1; attempt <= MaxPushAttempts; attempt++)
        {
            var fetched = await _git.RunAsync(["fetch", "--quiet", Remote, Branch], ct).ConfigureAwait(false);
            if (!fetched.Succeeded)
            {
                Publish(new SyncStatus(OfflineOrError(fetched.ErrorText), Message: Friendly(fetched.ErrorText), LastSynced: Status.LastSynced));
                return new SaveResult(false, false, Error: Friendly(fetched.ErrorText));
            }

            var inUse = await FilesInUseAsync(ct).ConfigureAwait(false);
            if (inUse.Count > 0)
            {
                _log.LogWarning("Sync waits: {Files} open in another program.", string.Join(", ", inUse));
                return Stopped(await ReadStatusAsync(ct).ConfigureAwait(false), InUseMessage(inUse));
            }

            var before = (await _git.RequireAsync(["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
            var marker = await RebaseMarkerAsync(ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(marker, before, ct).ConfigureAwait(false);
            (SyncConflict? Conflict, string? Error) rebased;
            try
            {
                rebased = await RebaseAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (!_git.RebaseInProgress())
                {
                    File.Delete(marker);
                }
            }

            var (conflict, error) = rebased;
            if (error is not null)
            {
                return Stopped(await ReadStatusAsync(ct).ConfigureAwait(false), error);
            }

            if (conflict is not null)
            {
                var status = await ReadStatusAsync(ct).ConfigureAwait(false);
                Publish(status with { State = SyncState.Conflict, Message = conflict.Message });
                return new SaveResult(false, false, conflict);
            }

            var after = (await _git.RequireAsync(["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
            var upstreamChanged = await BroughtInCommitsAsync(before, ct).ConfigureAwait(false);

            var current = await ReadStatusAsync(ct).ConfigureAwait(false);
            if (current.Ahead == 0)
            {
                if (upstreamChanged || before != after)
                {
                    RepositoryUpdated?.Invoke();
                }

                Publish(current with { LastSynced = DateTimeOffset.Now });
                return new SaveResult(false, false);
            }

            var pushed = await _git.RunAsync(["push", "--quiet", Remote, $"HEAD:{Branch}"], ct).ConfigureAwait(false);
            if (pushed.Succeeded)
            {
                if (upstreamChanged)
                {
                    RepositoryUpdated?.Invoke();
                }

                Publish((await ReadStatusAsync(ct).ConfigureAwait(false)) with { LastSynced = DateTimeOffset.Now });
                return new SaveResult(false, true);
            }

            if (!IsRejectedBecauseBehind(pushed.ErrorText))
            {
                Publish(new SyncStatus(OfflineOrError(pushed.ErrorText), current.Ahead, current.Behind, current.Changes,
                    Friendly(pushed.ErrorText), Status.LastSynced));
                return new SaveResult(false, false, Error: Friendly(pushed.ErrorText));
            }

            // Someone pushed between our fetch and our push. Rebase onto their work and try again.
            _log.LogInformation("Push rejected because GitHub moved on; rebasing again (attempt {Attempt}).", attempt);
        }

        const string busy = "GitHub kept changing while syncing. Try Sync again in a moment.";
        Publish(Status with { State = SyncState.Error, Message = busy });
        return new SaveResult(false, false, Error: busy);
    }

    /// <summary>The sync stopped without sharing anything: the copy is as it was, and the reason is shown.</summary>
    private SaveResult Stopped(SyncStatus status, string message)
    {
        Publish(status with { State = SyncState.Error, Message = message });
        return new SaveResult(false, false, Error: message);
    }

    /// <summary>Rebases local commits onto GitHub's main, resolving generated-file conflicts.</summary>
    /// <returns>
    /// The conflict that stopped it (someone else changed the same thing), or an error (it stopped
    /// for another reason; the copy is back as it was); both null when the rebase finished.
    /// </returns>
    private async Task<(SyncConflict? Conflict, string? Error)> RebaseAsync(CancellationToken ct)
    {
        var result = await _git.RunAsync(["rebase", "--autostash", $"{Remote}/{Branch}"], ct).ConfigureAwait(false);

        // A rebase of one commit can stop several times, once per conflicting commit.
        for (var round = 0; !result.Succeeded && _git.RebaseInProgress() && round < 50; round++)
        {
            if (IsBlockedByWorkingTree(result.ErrorText))
            {
                // A file git had to replace could not be (open in another program, most often):
                // nothing conflicts, so this is never someone else's change to set aside.
                _log.LogWarning("Rebase stopped on a file it could not replace: {Error}", result.ErrorText.Trim());
                var kept = await AbortRebaseAsync(ct).ConfigureAwait(false);
                return (null, "A file LabOps had to update is open in another program (Word, Excel or a PDF viewer, perhaps). "
                    + "Close it; nothing is lost, and your work is shared at the next sync." + (kept is null ? "" : " " + kept));
            }

            var conflicted = Lines(await _git.RequireAsync(["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false));
            if (conflicted.Count == 0)
            {
                // Stopped with nothing in conflict. Skipped only when git says the commit became
                // empty (its change was already on GitHub); any other stop would drop the commit.
                var staged = await _git.RunAsync(["diff", "--cached", "--quiet"], ct).ConfigureAwait(false);
                if (staged.ExitCode == 0 && !BecameEmpty(result.StandardOutput + "\n" + result.ErrorText))
                {
                    break;
                }

                result = staged.ExitCode == 0
                    ? await _git.RunAsync(["rebase", "--skip"], ct).ConfigureAwait(false)
                    : await _git.RunAsync(["rebase", "--continue"], ct).ConfigureAwait(false);
                continue;
            }

            if (!conflicted.All(IsGenerated))
            {
                return (await AbortWithConflictAsync(conflicted, ct).ConfigureAwait(false), null);
            }

            foreach (var file in conflicted.Where(f => f == "README.md"))
            {
                // During a rebase "ours" is the branch being rebased onto: GitHub's version.
                await _git.RequireAsync(["checkout", "--ours", "--", file], ct).ConfigureAwait(false);
                await _git.RequireAsync(["add", "--", file], ct).ConfigureAwait(false);
            }

            foreach (var folder in conflicted.Where(f => f != "README.md").Select(_profile.ItemFolder).Distinct())
            {
                _log.LogInformation("Rebuilding {Folder} to resolve a conflict in its generated files.", folder);
                foreach (var file in conflicted.Where(f => f.StartsWith(folder + "/", StringComparison.Ordinal)))
                {
                    // Any side will do; the rebuild below overwrites it from the merged inputs.
                    await _git.RequireAsync(["checkout", "--theirs", "--", file], ct).ConfigureAwait(false);
                }

                await _rebuilder.RebuildAsync(folder, ct).ConfigureAwait(false);
                await _git.RequireAsync(["add", "-A", "--", folder], ct).ConfigureAwait(false);
            }

            result = await _git.RunAsync(["rebase", "--continue"], ct).ConfigureAwait(false);
        }

        if (!result.Succeeded && _git.RebaseInProgress())
        {
            // Stopped with no file in conflict: not someone else's change, so nothing to set aside.
            _log.LogWarning("Rebase stopped with nothing in conflict: {Error}", result.ErrorText.Trim());
            var kept = await AbortRebaseAsync(ct).ConfigureAwait(false);
            return (null, "Bringing in the latest changes stopped partway, so nothing was shared; your work is as it was. "
                + $"Try Sync again. ({Friendly(result.ErrorText)})" + (kept is null ? "" : " " + kept));
        }

        if (!result.Succeeded)
        {
            throw new GitException(result.ErrorText);
        }

        return (null, null);
    }

    /// <summary>Git says the commit it stopped on has nothing left to apply.</summary>
    internal static bool BecameEmpty(string output) =>
        output.Contains("is now empty", StringComparison.OrdinalIgnoreCase)
        || output.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase)
        || output.Contains("No changes - did you forget", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A file in .git saying the rebase in progress is LabOps's own, so a later sync may undo it
    /// when it was left partway. A rebase without it was started by someone else and is left alone.
    /// </summary>
    private async Task<string> RebaseMarkerAsync(CancellationToken ct)
    {
        var path = (await _git.RequireAsync(["rev-parse", "--git-path", "labops-rebase"], ct).ConfigureAwait(false)).Trim();
        return Path.Combine(_git.RepositoryPath ?? Environment.CurrentDirectory, path);
    }

    /// <summary>Git stopped because a file in the working folder was in the way, not because anything conflicts.</summary>
    internal static bool IsBlockedByWorkingTree(string error) =>
        error.Contains("unable to unlink", StringComparison.OrdinalIgnoreCase)
        || error.Contains("would be overwritten by", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Deletion of directory", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Ends a rebase that stopped and puts the copy back on the commit it started from. When git
    /// cannot abort (a file it must put back is in the way, as when Word held a statement of work
    /// open), the rebase is left (<c>--quit</c>, which keeps any autostash in the stash list) and the
    /// branch is reset to that commit, so nothing committed is lost and nothing half-done remains.
    /// Uncommitted changes the rebase set aside are put back.
    /// </summary>
    /// <returns>Null, or what to tell the person when their uncommitted changes could not be put back.</returns>
    private async Task<string?> AbortRebaseAsync(CancellationToken ct)
    {
        var marker = await RebaseMarkerAsync(ct).ConfigureAwait(false);
        try
        {
            var started = await RebaseStartAsync(ct).ConfigureAwait(false);
            var aborted = await _git.RunAsync(["rebase", "--abort"], ct).ConfigureAwait(false);
            if (aborted.Succeeded && !_git.RebaseInProgress())
            {
                return null;
            }

            _log.LogWarning("git rebase --abort did not finish ({Error}); leaving the rebase and resetting to {Commit}.",
                aborted.ErrorText.Trim(), started);
            var stashes = await StashCountAsync(ct).ConfigureAwait(false);
            await _git.RunAsync(["rebase", "--quit"], ct).ConfigureAwait(false);

            // --quit leaves HEAD detached where the rebase stopped; the branch itself never moved.
            // --force puts its files back over whatever the stopped rebase left in the way.
            await _git.RequireAsync(["checkout", "--force", Branch], ct).ConfigureAwait(false);
            if (started is not null)
            {
                await _git.RequireAsync(["reset", "--hard", started], ct).ConfigureAwait(false);
            }

            // --quit saved the autostash (uncommitted changes) in the stash list: put it back.
            if (await StashCountAsync(ct).ConfigureAwait(false) <= stashes)
            {
                return null;
            }

            var popped = await _git.RunAsync(["stash", "pop"], ct).ConfigureAwait(false);
            if (popped.Succeeded)
            {
                return null;
            }

            _log.LogWarning("Could not put back the uncommitted changes: {Error}", popped.ErrorText.Trim());
            return "Your changes that were not yet saved are kept in git's stash on this computer; ask Claude (or run "
                + "git stash pop) to put them back.";
        }
        finally
        {
            File.Delete(marker);
        }
    }

    private async Task<int> StashCountAsync(CancellationToken ct) =>
        Lines(await _git.RequireAsync(["stash", "list"], ct).ConfigureAwait(false)).Count;

    /// <summary>The commit a rebase in progress started from.</summary>
    private async Task<string?> RebaseStartAsync(CancellationToken ct)
    {
        foreach (var folder in new[] { "rebase-merge", "rebase-apply" })
        {
            var path = await _git.RunAsync(["rev-parse", "--git-path", $"{folder}/orig-head"], ct).ConfigureAwait(false);
            var file = path.Succeeded && _git.RepositoryPath is { } root ? Path.Combine(root, path.StandardOutput.Trim()) : null;
            if (file is not null && File.Exists(file))
            {
                return (await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Trim();
            }
        }

        var orig = await _git.RunAsync(["rev-parse", "--verify", "--quiet", "ORIG_HEAD"], ct).ConfigureAwait(false);
        return orig.Succeeded ? orig.StandardOutput.Trim() : null;
    }

    /// <summary>
    /// The files a rebase onto GitHub's main would have to replace that another program has open:
    /// a statement of work in Word, a spreadsheet in Excel, a PDF in a viewer. Git cannot replace
    /// an open file, and stops partway with nothing in conflict, unable even to abort cleanly, so
    /// the sync does not start one. Nothing to bring in from GitHub means nothing to replace.
    /// </summary>
    private async Task<IReadOnlyList<string>> FilesInUseAsync(CancellationToken ct)
    {
        if (_git.RepositoryPath is not { } root)
        {
            return [];
        }

        var upstream = $"{Remote}/{Branch}";
        var mergeBase = await _git.RunAsync(["merge-base", "HEAD", upstream], ct).ConfigureAwait(false);
        var tip = await _git.RunAsync(["rev-parse", upstream], ct).ConfigureAwait(false);
        if (!mergeBase.Succeeded || !tip.Succeeded || mergeBase.StandardOutput.Trim() == tip.StandardOutput.Trim())
        {
            return [];
        }

        var start = mergeBase.StandardOutput.Trim();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Both sides' changes are rewritten, and so are uncommitted ones (set aside and put back).
        string[][] ranges = [[start, "HEAD"], [start, upstream], ["HEAD"]];
        foreach (var range in ranges)
        {
            paths.UnionWith(Lines(await _git.RequireAsync(["-c", "core.quotePath=false", "diff", "--name-only", "--no-renames", .. range], ct)
                .ConfigureAwait(false)));
        }

        return [.. paths.Where(p => IsOpenElsewhere(Path.Combine(root, p))).Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>True when another program has the file open in a way that stops it being replaced.</summary>
    internal static bool IsOpenElsewhere(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // Gone, or read-only: nothing holds it open.
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>What to tell the person when files are open elsewhere.</summary>
    internal static string InUseMessage(IReadOnlyList<string> files)
    {
        var names = string.Join(", ", files.Select(Path.GetFileName));
        return $"{names} {(files.Count == 1 ? "is" : "are")} open in another program (Word, Excel or a PDF viewer, perhaps), "
            + $"so LabOps cannot bring in the latest changes yet. Close {(files.Count == 1 ? "it" : "them")}; nothing is lost, "
            + "and your work is shared at the next sync.";
    }

    private async Task<SyncConflict> AbortWithConflictAsync(IReadOnlyList<string> files, CancellationToken ct)
    {
        var personal = files.Where(f => !IsGenerated(f)).ToList();
        if (await AbortRebaseAsync(ct).ConfigureAwait(false) is { } kept)
        {
            _log.LogWarning("{Note}", kept);
        }

        string? author = null;
        if (personal.Count > 0)
        {
            var log = await _git.RunAsync(["log", "-1", "--format=%an", $"{Remote}/{Branch}", "--", personal[0]], ct).ConfigureAwait(false);
            author = log.Succeeded ? log.StandardOutput.Trim() : null;
        }

        var items = personal.Where(_profile.IsItemPath)
            .Select(f => _profile.ItemFolder(f).Split('/').Last()).Distinct().ToList();
        _log.LogWarning("Sync stopped on a conflict in {Files}.", string.Join(", ", files));
        return new SyncConflict(personal.Count > 0 ? personal : files, items, author);
    }

    private async Task<bool> BroughtInCommitsAsync(string before, CancellationToken ct)
    {
        // True when origin/main has commits that the pre-rebase HEAD did not.
        var result = await _git.RunAsync(["rev-list", "--count", $"{before}..{Remote}/{Branch}"], ct).ConfigureAwait(false);
        return result.Succeeded && int.TryParse(result.StandardOutput.Trim(), out var n) && n > 0;
    }

    private async Task<SyncStatus> ReadStatusAsync(CancellationToken ct)
    {
        var output = await _git.RequireAsync(["status", "--porcelain=v1", "--branch"], ct).ConfigureAwait(false);
        var status = ParseStatus(output);
        return status with { LastSynced = Status.LastSynced };
    }

    /// <summary>Parses <c>git status --porcelain=v1 --branch</c>.</summary>
    internal static SyncStatus ParseStatus(string porcelain)
    {
        var lines = Lines(porcelain);
        int ahead = 0, behind = 0;
        if (lines.Count > 0 && lines[0].StartsWith("## ", StringComparison.Ordinal))
        {
            var header = lines[0];
            var a = AheadPattern().Match(header);
            var b = BehindPattern().Match(header);
            ahead = a.Success ? int.Parse(a.Groups[1].Value) : 0;
            behind = b.Success ? int.Parse(b.Groups[1].Value) : 0;
            lines = lines.Skip(1).ToList();
        }

        var changes = lines.Where(l => l.Length > 3).Select(l => l[3..].Trim('"')).ToList();
        var state = (ahead, behind) switch
        {
            (0, 0) => SyncState.UpToDate,
            (> 0, 0) => SyncState.Ahead,
            (0, > 0) => SyncState.Behind,
            _ => SyncState.Diverged,
        };

        var message = state switch
        {
            SyncState.UpToDate => changes.Count == 0 ? "Up to date" : $"{changes.Count} unsaved change(s)",
            SyncState.Ahead => $"{ahead} change(s) not yet shared",
            SyncState.Behind => $"{behind} new change(s) on GitHub",
            _ => $"{ahead} to share, {behind} to bring in",
        };

        return new SyncStatus(state, ahead, behind, changes, message);
    }

    private bool IsGenerated(string path) => _profile.IsGenerated(path);

    internal static bool IsRejectedBecauseBehind(string error) =>
        error.Contains("rejected", StringComparison.OrdinalIgnoreCase)
        && (error.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
            || error.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether git failed because GitHub wanted a sign-in it did not get. With prompts turned off,
    /// git with no usable credential says it could not read a user name.
    /// </summary>
    internal static bool IsSignInRejected(string error) =>
        error.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
        || error.Contains("could not read Username", StringComparison.OrdinalIgnoreCase)
        || error.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase);

    private static SyncState OfflineOrError(string error) =>
        error.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase)
        || error.Contains("unable to access", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase)
            ? SyncState.Offline
            : SyncState.Error;

    /// <summary>Turns git's wording into something a non-expert can act on.</summary>
    internal static string Friendly(string error)
    {
        if (error.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase))
        {
            return "GitHub cannot be reached. Your work is saved on this computer and will be shared when you are back online.";
        }

        if (IsSignInRejected(error))
        {
            return "GitHub did not accept your sign-in. Open Setup and complete the GitHub step it shows as not done.";
        }

        if (error.Contains("Please tell me who you are", StringComparison.OrdinalIgnoreCase))
        {
            return "Git does not know your name yet. Open Setup and complete the Git identity step.";
        }

        return error.Trim();
    }

    private SyncStatus Publish(SyncStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
        return status;
    }

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    [GeneratedRegex(@"ahead (\d+)")]
    private static partial Regex AheadPattern();

    [GeneratedRegex(@"behind (\d+)")]
    private static partial Regex BehindPattern();
}
