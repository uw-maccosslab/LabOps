using LabOps.App.ViewModels;
using LabOps.Core.Repositories;
using LabOps.Core.Sync;

namespace LabOps.Tests.Sync;

public sealed class SyncParsingTests
{
    [Theory]
    [InlineData("## main...origin/main\n", SyncState.UpToDate, 0, 0)]
    [InlineData("## main...origin/main [ahead 2]\n", SyncState.Ahead, 2, 0)]
    [InlineData("## main...origin/main [behind 3]\n", SyncState.Behind, 0, 3)]
    [InlineData("## main...origin/main [ahead 1, behind 4]\n", SyncState.Diverged, 1, 4)]
    public void Status_header_gives_ahead_and_behind(string porcelain, SyncState state, int ahead, int behind)
    {
        var status = SyncService.ParseStatus(porcelain);

        status.State.ShouldBe(state);
        status.Ahead.ShouldBe(ahead);
        status.Behind.ShouldBe(behind);
    }

    [Fact]
    public void Local_changes_are_listed_by_path()
    {
        var status = SyncService.ParseStatus("## main...origin/main\n M quotes/G/2026/A/quote.yaml\n?? quotes/G/2026/C/\n");

        status.Changes.ShouldBe(["quotes/G/2026/A/quote.yaml", "quotes/G/2026/C/"]);
        status.Message.ShouldBe("2 unsaved change(s)");
    }

    [Theory]
    [InlineData("quotes/G/2026/A/calculation.md", true)]
    [InlineData("quotes/G/2026/A/quote.md", true)]
    [InlineData("quotes/G/2026/A/A-SOW.md", true)]
    [InlineData("quotes/G/2026/A/A-SOW.docx", false)]
    [InlineData("templates/A-SOW.md", false)]
    [InlineData("README.md", true)]
    [InlineData("quotes/G/2026/A/quote.yaml", false)]
    [InlineData("quotes/G/2026/A/rates.lock.yaml", false)]
    [InlineData("rates/rates.yaml", false)]
    [InlineData("templates/quote.md", false)]
    public void Only_regenerable_files_count_as_generated(string path, bool generated) =>
        RepositoryProfile.Quotes.IsGenerated(path).ShouldBe(generated);

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("projects/Lab/Pilot/project.yaml", false)]
    [InlineData("projects/Lab/Pilot/2026-10-Pilot-DIA/experiment.yaml", false)]
    [InlineData("projects/Lab/Pilot/metadata/samples.csv", false)]
    [InlineData("projects/Lab/Pilot/calculation.md", false)]
    public void Projects_have_no_generated_files_but_the_index(string path, bool generated) =>
        RepositoryProfile.Projects.IsGenerated(path).ShouldBe(generated);

    [Fact]
    public void Quote_folder_is_the_first_four_path_segments() =>
        RepositoryProfile.Quotes.ItemFolder("quotes/UW-Alder/2026/MacCoss-2026-UW-ALDER-GCF15/calculation.md")
            .ShouldBe("quotes/UW-Alder/2026/MacCoss-2026-UW-ALDER-GCF15");

    [Fact]
    public void Project_folder_is_the_first_three_path_segments_and_holds_its_experiments()
    {
        RepositoryProfile.Projects.ItemFolder("projects/Lab/Pilot/metadata/received/manifest.csv")
            .ShouldBe("projects/Lab/Pilot");
        RepositoryProfile.Projects.ItemFolder("projects/Lab/Pilot/2026-10-Pilot-DIA/experiment.yaml")
            .ShouldBe("projects/Lab/Pilot");
        RepositoryProfile.Projects.IsItemPath("projects/Lab/Pilot/project.yaml").ShouldBeTrue();
        RepositoryProfile.Projects.IsItemPath("projects/Lab/lab.yaml").ShouldBeFalse();
        RepositoryProfile.Projects.IsItemPath("config/people.yaml").ShouldBeFalse();
    }

    [Fact]
    public void A_rejected_push_because_github_moved_is_recognized()
    {
        const string error = " ! [rejected]        HEAD -> main (fetch first)\nerror: failed to push some refs";
        SyncService.IsRejectedBecauseBehind(error).ShouldBeTrue();
        SyncService.IsRejectedBecauseBehind("fatal: Authentication failed").ShouldBeFalse();
    }

    [Fact]
    public void Git_errors_are_reworded_for_a_non_expert()
    {
        SyncService.Friendly("fatal: unable to access 'https://github.com/x/': Could not resolve host: github.com")
            .ShouldStartWith("GitHub cannot be reached.");
        SyncService.Friendly("fatal: Authentication failed for 'https://github.com/x'")
            .ShouldContain("Open Setup and complete the GitHub step");
        SyncService.Friendly("fatal: could not read Username for 'https://github.com': terminal prompts disabled")
            .ShouldStartWith("GitHub did not accept your sign-in.");
    }

    [Theory]
    [InlineData("projects/Lab/lab.yaml", "Lab")]
    [InlineData("projects/Lab/Pilot/project.yaml", "Pilot")]
    [InlineData("projects/Lab/Pilot/wiki.yaml", "Pilot")]
    [InlineData("projects/Lab/Pilot/metadata/received/manifest.xlsx", "Pilot")]
    [InlineData("projects/Lab/Pilot/layout/layout.json", "Pilot")]
    [InlineData("projects/Lab/Pilot/2026-12-Pilot-DIA/experiment.yaml", "2026-12-Pilot-DIA")]
    [InlineData("projects/notes.md", null)]
    [InlineData("CLAUDE.md", null)]
    [InlineData(".claude/skills/organize-metadata/SKILL.md", null)]
    [InlineData("templates/project.example.yaml", null)]
    public void An_unsaved_file_is_named_by_its_lab_project_or_experiment(string path, string? item) =>
        UnsavedChanges.ItemOf(RepositoryProfile.Projects, path).ShouldBe(item);

    [Fact]
    public void Unsaved_files_are_parsed_exactly_with_rule_files_apart()
    {
        // As git status --porcelain=v1 -z --untracked-files=all writes it: a rename gives its new
        // path, then its old one; spaces and accents are not quoted.
        var z = " M projects/Lab/Pilot/2026-12-Pilot-DIA/experiment.yaml\0?? projects/Lab/Pilot/metadata/received/Sample list é.xlsx\0"
            + " M .gitignore\0R  projects/Lab/Pilot/layout/new.json\0projects/Lab/Pilot/layout/old.json\0 D templates/old.yaml\0";

        var changes = UnsavedChanges.Parse(z, RepositoryProfile.Projects);

        changes.Records.Select(f => (f.Path, f.Change, f.Item)).ShouldBe([
            ("projects/Lab/Pilot/2026-12-Pilot-DIA/experiment.yaml", "changed", "2026-12-Pilot-DIA"),
            ("projects/Lab/Pilot/layout/new.json", "renamed", "Pilot"),
            ("projects/Lab/Pilot/metadata/received/Sample list é.xlsx", "new", "Pilot"),
        ]);
        changes.Records[1].Paths.ShouldBe(["projects/Lab/Pilot/layout/new.json", "projects/Lab/Pilot/layout/old.json"]);
        changes.RuleFiles.Select(f => (f.Path, f.Change)).ShouldBe([(".gitignore", "changed"), ("templates/old.yaml", "deleted")]);
        UnsavedChanges.Parse("", RepositoryProfile.Projects).IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void The_commit_message_names_what_was_saved_in_the_style_of_the_apps_own()
    {
        static UnsavedFile Record(string item) => new($"projects/Lab/{item}/project.yaml", "changed", item, IsRecord: true);
        static UnsavedFile Rule(string path) => new(path, "changed", null, IsRecord: false);

        UnsavedChanges.CommitMessage([Record("UTD-TG-Dura"), Record("UTD-TG-Dura")])
            .ShouldBe("UTD-TG-Dura: changes made outside LabOps");
        UnsavedChanges.CommitMessage([Record("UTD-TG-Dura"), Rule("CLAUDE.md")])
            .ShouldBe("UTD-TG-Dura, CLAUDE.md: changes made outside LabOps");
        UnsavedChanges.CommitMessage([Record("A"), Record("B"), Record("C"), Record("D"), Record("E")])
            .ShouldBe("A, B, C and 2 more: changes made outside LabOps");
    }

    [Fact]
    public void The_status_bar_offers_to_save_only_while_the_projects_have_unsaved_changes()
    {
        Dictionary<RepositoryKind, SyncStatus> With(SyncStatus projects) => new()
        {
            [RepositoryKind.Projects] = projects,
            [RepositoryKind.Quotes] = new(SyncState.UpToDate, LocalChanges: ["quotes/G/2026/A/quote.yaml"]),
        };

        MainViewModel.UnsavedLink(With(new(SyncState.UpToDate, LocalChanges: ["projects/Lab/Pilot/wiki.yaml"])))
            .ShouldBe("Review and save unsaved changes...");
        MainViewModel.UnsavedLink(With(new(SyncState.Ahead, Ahead: 1, LocalChanges: ["CLAUDE.md"]))).ShouldNotBeNull();
        MainViewModel.UnsavedLink(With(new(SyncState.UpToDate))).ShouldBeNull();
        // While the app is saving, the files are its own, about to be committed.
        MainViewModel.UnsavedLink(With(new(SyncState.Syncing, LocalChanges: ["projects/Lab/Pilot/wiki.yaml"]))).ShouldBeNull();
        MainViewModel.UnsavedLink(new Dictionary<RepositoryKind, SyncStatus>()).ShouldBeNull();
    }
}
