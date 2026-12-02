using System.Text.RegularExpressions;
using LabOps.Core.Repositories;

namespace LabOps.Core.Sync;

/// <summary>One file changed in the copy and not yet committed.</summary>
/// <param name="Path">The file, relative to the repository, with forward slashes.</param>
/// <param name="Change">What happened to it, in words: changed, new, deleted or renamed.</param>
/// <param name="Item">
/// The lab, project, experiment, quote or protocol it belongs to, or null for a file outside every
/// item (CLAUDE.md, a skill, a template, the hook).
/// </param>
/// <param name="IsRecord">
/// True for a file in the repository's item folder (projects/, quotes/ or protocols/), which can be
/// saved like any change made in the app. Anything else changes the repository's rules for everyone.
/// </param>
/// <param name="OriginalPath">For a rename git already knows about, the file's old path, which goes with it.</param>
public sealed record UnsavedFile(string Path, string Change, string? Item, bool IsRecord, string? OriginalPath = null)
{
    /// <summary>The paths to stage to save this file: the file, and for a rename the old path too.</summary>
    public IEnumerable<string> Paths => OriginalPath is null ? [Path] : [Path, OriginalPath];
}

/// <summary>
/// What is changed in a copy and not yet committed, split into records and the files that set the
/// repository's rules. Changes made outside the app (a Claude session in a terminal, or someone
/// running <c>labops projects ...</c>) wait here until someone saves them.
/// </summary>
/// <param name="Records">Files in item folders: records, wiki.yaml, metadata and layouts.</param>
/// <param name="RuleFiles">
/// Files outside item folders: CLAUDE.md, skills, templates, the hook, the workflows, .gitignore and
/// the README. They change the rules for everyone, so they are saved only when someone chooses them.
/// </param>
public sealed partial record UnsavedChanges(IReadOnlyList<UnsavedFile> Records, IReadOnlyList<UnsavedFile> RuleFiles)
{
    public static UnsavedChanges None { get; } = new([], []);

    public bool IsEmpty => Records.Count == 0 && RuleFiles.Count == 0;

    /// <summary>
    /// Parses <c>git status --porcelain=v1 -z --untracked-files=all</c>. With -z every path is
    /// exactly as git has it (no quoting of spaces or accents), and a rename gives its new path,
    /// then its old one as the next field.
    /// </summary>
    internal static UnsavedChanges Parse(string porcelainZ, RepositoryProfile profile)
    {
        var fields = porcelainZ.Split('\0');
        var records = new List<UnsavedFile>();
        var rules = new List<UnsavedFile>();
        for (var i = 0; i < fields.Length; i++)
        {
            var entry = fields[i];
            if (entry.Length < 4 || entry.StartsWith("## ", StringComparison.Ordinal))
            {
                continue;
            }

            var code = entry[..2];
            var path = entry[3..];
            string? original = null;
            if (code.Contains('R') || code.Contains('C'))
            {
                original = i + 1 < fields.Length ? fields[++i] : null;
            }

            // A rename is a record only when both ends are: moving CLAUDE.md into a project removes
            // a rule file, and must be chosen like one.
            var isRecord = IsRecordPath(profile, path) && (original is null || IsRecordPath(profile, original));
            var file = new UnsavedFile(path, Describe(code), isRecord ? ItemOf(profile, path) : null, isRecord, original);
            (file.IsRecord ? records : rules).Add(file);
        }

        static IReadOnlyList<UnsavedFile> Ordered(List<UnsavedFile> files) =>
            [.. files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];

        return new UnsavedChanges(Ordered(records), Ordered(rules));
    }

    /// <summary>In the repository's item folder (projects/...), where the app's own saves go.</summary>
    internal static bool IsRecordPath(RepositoryProfile profile, string path) =>
        path.StartsWith(profile.RootFolder + "/", StringComparison.Ordinal);

    /// <summary>
    /// The item a file belongs to, by the name people use for it in commit messages: in the
    /// projects, the lab (<c>projects/Lab/lab.yaml</c>), the project, or, for a file in an
    /// experiment's folder, the experiment (<c>2026-12-GH-ASO-DIA</c>); elsewhere, the item folder's name.
    /// </summary>
    internal static string? ItemOf(RepositoryProfile profile, string path)
    {
        if (!IsRecordPath(profile, path))
        {
            return null;
        }

        var parts = path.Split('/');
        if (profile.Kind != RepositoryKind.Projects)
        {
            return profile.IsItemPath(path) ? parts[profile.ItemDepth - 1] : null;
        }

        // projects/<Lab>/<file>, projects/<Lab>/<Project>/..., projects/<Lab>/<Project>/<YYYY-MM-Topic>/...
        // A project's name starts with a letter and an experiment's with its year and month, so a
        // folder below a project named like a month is an experiment, not metadata/ or layout/.
        return parts.Length switch
        {
            < 3 => null,
            3 => parts[1],
            4 => parts[2],
            _ => ExperimentFolder().IsMatch(parts[3]) ? parts[3] : parts[2],
        };
    }

    /// <summary>
    /// The commit message for saving these files: the items (and rule files) it names, in the
    /// style of the app's own commits ("UTD-TG-Dura: ..."), and that the change was made outside LabOps.
    /// </summary>
    public static string CommitMessage(IReadOnlyList<UnsavedFile> files)
    {
        const int named = 4;
        var names = files.Where(f => f.IsRecord).Select(f => f.Item ?? f.Path)
            .Concat(files.Where(f => !f.IsRecord).Select(f => f.Path))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var subject = names.Count <= named
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(named - 1))} and {names.Count - (named - 1)} more";
        return $"{subject}: changes made outside LabOps";
    }

    private static string Describe(string code) => code switch
    {
        "??" => "new",
        _ when code.Contains('D') => "deleted",
        _ when code.Contains('R') => "renamed",
        _ when code.Contains('A') => "new",
        _ => "changed",
    };

    [GeneratedRegex(@"^\d{4}-\d{2}-")]
    private static partial Regex ExperimentFolder();
}
