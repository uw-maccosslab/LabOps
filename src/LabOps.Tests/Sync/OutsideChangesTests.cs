using LabOps.Core.Sync;
using LabOps.Tests.TestSupport;

namespace LabOps.Tests.Sync;

/// <summary>
/// Saving changes made outside the app (a Claude session in a terminal, labops run by hand), against
/// a real git remote: only the files chosen are committed, after the same check as any save, and
/// rule files outside the projects are never swept in.
/// </summary>
public sealed class OutsideChangesTests : IDisposable
{
    private const string Experiment = "projects/Lab/Pilot/2026-12-Pilot-DIA/experiment.yaml";
    private const string Wiki = "projects/Lab/Pilot/wiki.yaml";

    private readonly GitFixture _git = new();

    public void Dispose() => _git.Dispose();

    /// <summary>A copy where a session outside the app linked a Panorama folder and also edited the rules.</summary>
    private string EditedOutsideTheApp()
    {
        var alice = _git.Clone("Alice");
        GitFixture.Write(alice, Experiment, "experiment: 2026-12-Pilot-DIA\npanorama:\n- folder: /MacCoss/Pilot\n  kind: raw\n");
        GitFixture.Write(alice, Wiki, "summary: The pilot.\n");
        GitFixture.Write(alice, "README.md", "# Rewritten by someone\n");
        GitFixture.Write(alice, ".githooks/pre-commit", "#!/bin/sh\nexit 0\n");
        return alice;
    }

    [Fact]
    public async Task Unsaved_files_are_listed_one_by_one_with_records_apart_from_rule_files()
    {
        var alice = EditedOutsideTheApp();

        var changes = await _git.ProjectsSyncFor(alice, new MarkerCheck(alice)).ReadUnsavedAsync();

        changes.Records.Select(f => (f.Path, f.Item, f.Change)).ShouldBe([
            (Experiment, "2026-12-Pilot-DIA", "new"),
            (Wiki, "Pilot", "new"),
        ]);
        changes.RuleFiles.Select(f => (f.Path, f.Change)).ShouldBe([(".githooks/pre-commit", "new"), ("README.md", "changed")]);
        changes.RuleFiles.ShouldAllBe(f => f.Item == null && !f.IsRecord);
    }

    [Fact]
    public async Task Saving_the_records_commits_them_alone_and_leaves_rule_files_unsaved()
    {
        var alice = EditedOutsideTheApp();
        var check = new MarkerCheck(alice);
        var sync = _git.ProjectsSyncFor(alice, check);
        var changes = await sync.ReadUnsavedAsync();

        var result = await sync.SaveChangesAsync(changes.Records);

        result.Succeeded.ShouldBeTrue($"{result.Error}");
        result.Committed.ShouldBeTrue();
        result.Pushed.ShouldBeTrue();
        check.Calls.ShouldBe(1);
        GitFixture.Git(alice, "log", "-1", "--format=%s").ShouldBe("2026-12-Pilot-DIA, Pilot: changes made outside LabOps\n");
        GitFixture.Git(alice, "show", "--name-only", "--format=", "HEAD").ShouldBe($"{Experiment}\n{Wiki}\n");

        // The rule files are still changed on this computer, unstaged and unshared.
        (await sync.ReadUnsavedAsync()).ShouldSatisfyAllConditions(
            left => left.Records.ShouldBeEmpty(),
            left => left.RuleFiles.Select(f => f.Path).ShouldBe([".githooks/pre-commit", "README.md"]));
        GitFixture.Git(alice, "diff", "--cached", "--name-only").ShouldBeEmpty();
        GitFixture.Read(alice, "README.md").ShouldBe("# Rewritten by someone\n");
        GitFixture.Read(_git.Clone("Checker"), "README.md").ShouldStartWith("# Quotes");
    }

    [Fact]
    public async Task A_rule_file_is_saved_only_when_chosen_and_is_named_in_the_message()
    {
        var alice = EditedOutsideTheApp();
        var sync = _git.ProjectsSyncFor(alice, new MarkerCheck(alice));
        var changes = await sync.ReadUnsavedAsync();

        var result = await sync.SaveChangesAsync([.. changes.Records.Take(1), .. changes.RuleFiles.Where(f => f.Path == "README.md")]);

        result.Succeeded.ShouldBeTrue($"{result.Error}");
        GitFixture.Git(alice, "log", "-1", "--format=%s").ShouldBe("2026-12-Pilot-DIA, README.md: changes made outside LabOps\n");
        GitFixture.Git(alice, "show", "--name-only", "--format=", "HEAD").ShouldBe($"README.md\n{Experiment}\n");
        var left = await sync.ReadUnsavedAsync();
        left.Records.Select(f => f.Path).ShouldBe([Wiki]);
        left.RuleFiles.Select(f => f.Path).ShouldBe([".githooks/pre-commit"]);
    }

    [Fact]
    public async Task A_refused_change_is_reported_and_unstaged_and_nothing_is_committed()
    {
        var alice = EditedOutsideTheApp();
        GitFixture.Write(alice, "projects/Lab/Pilot/metadata/samples.csv", "Sample_ID\nSECRET\n");
        var head = GitFixture.Git(alice, "rev-parse", "HEAD");
        var sync = _git.ProjectsSyncFor(alice, new MarkerCheck(alice));
        var changes = await sync.ReadUnsavedAsync();

        var result = await sync.SaveChangesAsync(changes.Records);

        result.Succeeded.ShouldBeFalse();
        result.Committed.ShouldBeFalse();
        result.Refused.ShouldNotBeNull().ShouldBe(["projects/Lab/Pilot/metadata/samples.csv: contains SECRET"]);
        GitFixture.Git(alice, "rev-parse", "HEAD").ShouldBe(head);
        GitFixture.Git(alice, "diff", "--cached", "--name-only").ShouldBeEmpty();
        (await sync.ReadUnsavedAsync()).Records.Count.ShouldBe(3);
        GitFixture.Git(_git.Clone("Checker"), "log", "--format=%s").ShouldBe("seed\n");
    }

    [Fact]
    public async Task A_rule_file_staged_outside_the_app_is_not_swept_into_a_save()
    {
        // A terminal ran git add on the hook; the next save of a step must not share it unseen.
        var alice = EditedOutsideTheApp();
        GitFixture.Git(alice, "add", ".githooks/pre-commit", "README.md");
        var sync = _git.ProjectsSyncFor(alice, new MarkerCheck(alice));

        var result = await sync.SaveAsync(["projects/Lab/Pilot/2026-12-Pilot-DIA"], "2026-12-Pilot-DIA: Panorama raw folder");

        result.Succeeded.ShouldBeTrue($"{result.Error}");
        GitFixture.Git(alice, "show", "--name-only", "--format=", "HEAD").ShouldBe($"{Experiment}\n");
        GitFixture.Git(alice, "status", "--porcelain").ShouldContain("?? .githooks/");
        GitFixture.Read(alice, ".githooks/pre-commit").ShouldContain("exit 0");
        var checker = _git.Clone("Checker");
        GitFixture.Git(checker, "ls-files", ".githooks", "README.md").ShouldBe("README.md\n");
        GitFixture.Read(checker, "README.md").ShouldStartWith("# Quotes");
    }

    [Fact]
    public async Task A_change_can_be_seen_before_it_is_saved()
    {
        var alice = EditedOutsideTheApp();
        var sync = _git.ProjectsSyncFor(alice, new MarkerCheck(alice));
        var changes = await sync.ReadUnsavedAsync();

        var readme = await sync.DiffAsync(changes.RuleFiles.Single(f => f.Path == "README.md"));
        var experiment = await sync.DiffAsync(changes.Records.Single(f => f.Path == Experiment));

        readme.ShouldContain("-# Quotes");
        readme.ShouldContain("+# Rewritten by someone");
        experiment.ShouldStartWith("A new file:");
        experiment.ShouldContain("+  kind: raw");
    }

    [Fact]
    public async Task Nothing_is_saved_inside_a_rebase_started_by_hand()
    {
        var alice = EditedOutsideTheApp();
        var sync = _git.ProjectsSyncFor(alice, new MarkerCheck(alice));
        var changes = await sync.ReadUnsavedAsync();
        var head = GitFixture.Git(alice, "rev-parse", "HEAD");
        // What git leaves while a rebase someone started in a terminal is stopped partway.
        Directory.CreateDirectory(Path.Combine(alice, ".git", "rebase-merge"));

        var result = await sync.SaveChangesAsync(changes.Records);

        sync.RebaseInProgress.ShouldBeTrue();
        result.Committed.ShouldBeFalse();
        result.Error.ShouldBe(SyncService.RebaseByHandMessage);
        GitFixture.Git(alice, "rev-parse", "HEAD").ShouldBe(head);
        GitFixture.Git(alice, "diff", "--cached", "--name-only").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_move_and_a_removal_staged_in_a_terminal_are_saved()
    {
        // git mv and git rm leave the old paths in neither the files nor the index.
        var alice = _git.Clone("Alice");
        GitFixture.Git(alice, "mv", "projects/Lab/project.yaml", "projects/Lab/lab.yaml");
        GitFixture.Git(alice, "rm", "--quiet", "projects/Lab/2026-10-Pilot/experiment.yaml");
        var sync = _git.ProjectsSyncFor(alice, new MarkerCheck(alice));
        var changes = await sync.ReadUnsavedAsync();
        changes.Records.Select(f => (f.Path, f.Change, f.OriginalPath)).ShouldBe([
            ("projects/Lab/2026-10-Pilot/experiment.yaml", "deleted", null),
            ("projects/Lab/lab.yaml", "renamed", "projects/Lab/project.yaml"),
        ]);

        var result = await sync.SaveChangesAsync(changes.Records);

        result.Succeeded.ShouldBeTrue($"{result.Error}");
        result.Committed.ShouldBeTrue();
        GitFixture.Git(_git.Clone("Checker"), "ls-files", "projects").ShouldBe("projects/Lab/lab.yaml\n");
    }

    [Fact]
    public async Task Moving_a_rule_file_into_a_project_must_be_chosen_as_a_rule_file()
    {
        var alice = EditedOutsideTheApp();
        GitFixture.Git(alice, "mv", "README.md", "projects/Lab/Pilot/README.md");

        var changes = await _git.ProjectsSyncFor(alice, new MarkerCheck(alice)).ReadUnsavedAsync();

        var moved = changes.RuleFiles.Where(f => f.Path == "projects/Lab/Pilot/README.md").ShouldHaveSingleItem();
        moved.ShouldSatisfyAllConditions(f => f.IsRecord.ShouldBeFalse(), f => f.OriginalPath.ShouldBe("README.md"), f => f.Item.ShouldBeNull());
        changes.Records.ShouldAllBe(f => f.Path != "projects/Lab/Pilot/README.md");
    }

    [Fact]
    public async Task Setting_aside_keeps_unsaved_rule_files_in_place()
    {
        // Rule files left unsaved, one staged in a terminal, are no part of a conflict and must
        // survive the reset that a set-aside makes.
        var alice = _git.Clone("Alice");
        var bob = _git.Clone("Bob");
        GitFixture.Write(alice, "projects/Lab/2026-10-Pilot/experiment.yaml", "experiment: 2026-10-Pilot\nsamples: 12\n");
        (await _git.ProjectsSyncFor(alice, new MarkerCheck(alice)).SaveAsync(["projects"], "Alice")).Succeeded.ShouldBeTrue();
        GitFixture.Write(bob, "projects/Lab/2026-10-Pilot/experiment.yaml", "experiment: 2026-10-Pilot\nsamples: 14\n");
        GitFixture.Write(bob, "README.md", "# Bob's rules\n");
        GitFixture.Write(bob, "CLAUDE.md", "Bob's instructions\n");
        GitFixture.Write(bob, ".gitattributes", "* text=auto eol=lf\n*.md text\n");
        GitFixture.Git(bob, "add", ".gitattributes");
        var sync = _git.ProjectsSyncFor(bob, new MarkerCheck(bob));
        (await sync.SaveAsync(["projects"], "Bob")).Conflict.ShouldNotBeNull();

        var branch = await sync.SetAsideAsync();

        GitFixture.Git(bob, "show", $"{branch}:projects/Lab/2026-10-Pilot/experiment.yaml").ShouldContain("samples: 14");
        GitFixture.Read(bob, "projects/Lab/2026-10-Pilot/experiment.yaml").ShouldContain("samples: 12");
        GitFixture.Read(bob, "README.md").ShouldBe("# Bob's rules\n");
        GitFixture.Read(bob, "CLAUDE.md").ShouldBe("Bob's instructions\n");
        GitFixture.Read(bob, ".gitattributes").ShouldContain("*.md text");
        GitFixture.Git(bob, "stash", "list").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_large_new_file_is_described_by_its_size_without_being_read()
    {
        var alice = _git.Clone("Alice");
        GitFixture.Write(alice, "projects/Lab/Pilot/metadata/received/big.csv", new string('x', 2_000_000));

        var text = await SyncService.NewFileTextAsync(Path.Combine(alice, "projects", "Lab", "Pilot", "metadata", "received", "big.csv"),
            TestContext.Current.CancellationToken);

        text.ShouldBe("A new file of 1,954 KB, which cannot be shown as text.");
    }

    [Fact]
    public async Task Nothing_chosen_commits_nothing()
    {
        var alice = EditedOutsideTheApp();
        var check = new MarkerCheck(alice);

        var result = await _git.ProjectsSyncFor(alice, check).SaveChangesAsync([]);

        result.Committed.ShouldBeFalse();
        check.Calls.ShouldBe(0);
        GitFixture.Git(alice, "log", "--format=%s").ShouldBe("seed\n");
    }
}
