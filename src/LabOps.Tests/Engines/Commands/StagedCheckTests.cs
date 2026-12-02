using System.Text;
using System.Text.Json.Nodes;
using LabOps.Engines.CommandLine;
using LabOps.Engines.Projects;

namespace LabOps.Tests.Engines.Commands;

/// <summary>
/// check --staged: records and wiki.yaml must be readable, and nothing from inbox/, no link and
/// no file too large for GitHub is committed. Sample details are not checked: everyone with the
/// repository may see them all (Mike's decision of 2026-12-01). From LabOps-Projects'
/// tests/test_precommit.py; the tests of the pre-commit hook script itself stay there, with the hook.
/// </summary>
public sealed class StagedCheckTests
{
    private static List<string> Errors(List<(string Level, string Message)> problems) =>
        [.. problems.Where(p => p.Level == "ERROR").Select(p => p.Message)];

    /// <summary>Writes text into the repository's objects and returns its id.</summary>
    private static string Blob(TestRepo repo, string text)
    {
        var file = Path.Combine(Path.GetDirectoryName(repo.Root)!, "blob");
        File.WriteAllText(file, text, new UTF8Encoding(false));
        // --no-filters: the text as it is, as `git hash-object --stdin` takes it.
        return repo.Git("hash-object", "-w", "--no-filters", file).Stdout.Trim();
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    [Fact]
    public void Sample_details_and_originals_are_committed_as_they_are()
    {
        using var repo = TestRepo.Create();
        var folder = repo.NewProject("Cohort", "Test-Lab", "--human");
        var received = Path.Combine(folder, "metadata", "received");
        TestRepo.WriteCsv(Path.Combine(folder, "metadata", "samples.csv"),
            [["Sample_ID", "QC", "Patient Name", "MRN", "DOB", "Contact email", "Phone", "Notes"],
             ["S1", "FALSE", "Pat Doe", "12345678", "1950-01-02", "pat@example.org", "(206) 555-0100", "Call Pat after the draw"]]);
        Write(Path.Combine(received, "manifest.json"), """[{"Sample_ID": "S1", "First Name": "Pat", "Remark": "206-555-0100"}]""");
        Write(Path.Combine(received, "notes.md"), "Shipped by pat@example.org.\n\n| Sample_ID | Last Name |\n| --- | --- |\n| S1 | Doe |\n");
        Write(Path.Combine(received, "broken.json"), "{not json");
        File.WriteAllBytes(Path.Combine(received, "manifest.xlsx"), "PK\u0003\u0004 not really a workbook"u8.ToArray());
        File.WriteAllBytes(Path.Combine(received, "manifest.pdf"), "%PDF-1.7"u8.ToArray());
        File.WriteAllBytes(Path.Combine(repo.Root, "BioTRACK manifest.xlsx"), "PK\u0003\u0004"u8.ToArray());
        repo.Git("add", "-A");
        Errors(repo.Problems("--staged")).ShouldBeEmpty();
        Errors(repo.Problems()).ShouldBeEmpty();
    }

    [Fact]
    public void Contact_details_may_go_in_notes_labels_and_titles()
    {
        using var repo = TestRepo.Create();
        var experiment = repo.NewExperiment();
        var project = Path.GetDirectoryName(experiment)!;
        var name = Path.GetFileName(project);
        repo.Ok("stage", name, "samples_received", "done", "--note", "Call Pat at 206-555-0100");
        repo.Ok("add-step", name, "other", "--label", "Ask pat@example.org");
        TestRepo.WriteRaw(experiment, TestRepo.Raw(experiment).Replace("title: Test experiment", "title: DIA for pat@example.org", StringComparison.Ordinal));
        Write(Path.Combine(project, "wiki.yaml"), "summary: Questions go to pat@example.org or 206-555-0100\n");
        repo.Git("add", "-A");
        Errors(repo.Problems("--staged")).ShouldBeEmpty();
        Errors(repo.Problems()).ShouldBeEmpty();
    }

    [Fact]
    public void A_wiki_yaml_that_does_not_parse_is_refused()
    {
        using var repo = TestRepo.Create();
        var project = repo.NewProject();
        Write(Path.Combine(project, "wiki.yaml"), "summary: one\nplan: [one, two\n");
        repo.Git("add", "-A");
        Errors(repo.Problems("--staged")).ShouldContain(m => m.Contains("wiki.yaml: is not valid YAML", StringComparison.Ordinal));
    }

    [Fact]
    public void A_file_too_large_for_github_is_refused()
    {
        using var repo = TestRepo.Create();
        var folder = repo.NewProject();
        File.WriteAllBytes(Path.Combine(folder, "metadata", "received", "huge.raw"), new byte[FileChecks.MaxFileBytes + 1]);
        File.WriteAllBytes(Path.Combine(folder, "metadata", "received", "fits.xlsx"), new byte[1024]);
        repo.Git("add", "-A");
        var found = Errors(repo.Problems("--staged"));
        found.ShouldHaveSingleItem().ShouldContain("huge.raw: is larger than 25 MB", Case.Sensitive);
    }

    [Fact]
    public void A_link_under_projects_is_refused_and_the_file_that_replaces_it_is_not()
    {
        using var repo = TestRepo.Create();
        repo.NewProject();
        repo.Commit("project");
        const string Link = "projects/Test-Lab/Test-Project/metadata/received/manifest.csv";
        repo.Git("update-index", "--add", "--cacheinfo", $"120000,{Blob(repo, "../../../../inbox/manifest.csv")},{Link}");
        Errors(repo.Problems("--staged")).ShouldContain(m => m.Contains("only files are committed under projects/", StringComparison.Ordinal));
        repo.Git("commit", "-q", "--no-verify", "-m", "a link");
        // What `git add` does on macOS or Linux when the link is replaced by the file it pointed to.
        repo.Git("update-index", "--cacheinfo", $"100644,{Blob(repo, "Sample_ID,First Name\nS1,Pat\n")},{Link}");
        repo.Git("diff", "--cached", "--name-status").Stdout.ShouldStartWith("T\t", caseSensitivity: Case.Sensitive);
        Errors(repo.Problems("--staged")).ShouldBeEmpty();
    }

    [Fact]
    public void The_check_runs_in_a_git_worktree()
    {
        using var repo = TestRepo.Create();
        repo.NewProject();
        repo.Commit("project");
        var worktree = Path.Combine(Path.GetDirectoryName(repo.Root)!, "worktree");
        repo.Git("worktree", "add", "-q", "--detach", worktree);
        Write(Path.Combine(worktree, "projects", "Test-Lab", "Test-Project", "wiki.yaml"), "plan: [one, two\n");
        repo.RunGit(worktree, true, "add", "-A");
        var stdout = new StringWriter { NewLine = "\n" };
        var stderr = new StringWriter { NewLine = "\n" };
        var exitCode = LabopsCommandLine.Run(["projects", "--root", worktree, "--json", "check", "--staged"], stdout, stderr, worktree);
        var output = stdout.ToString();
        var messages = JsonNode.Parse(output)!["problems"]!.AsArray().Select(p => p!["message"]!.GetValue<string>()).ToList();
        exitCode.ShouldBe(1, output);
        messages.ShouldContain(m => m.Contains("wiki.yaml: is not valid YAML", StringComparison.Ordinal), output);
    }

    [Fact]
    public void A_record_the_listing_could_not_use_is_refused()
    {
        using var repo = TestRepo.Create();
        var experiment = repo.NewExperiment();
        var project = Path.GetDirectoryName(experiment)!;
        TestRepo.WriteRaw(project, TestRepo.Raw(project).Replace("title: Test project", "title: Test: project: {unclosed", StringComparison.Ordinal));
        TestRepo.WriteRaw(experiment, TestRepo.Raw(experiment).Replace(
            "  - {id: data_acquisition, kind: data_acquisition, status: pending}",
            "  - {id: data_acquisition, kind: data_acquisition, status: done, started: 2026-10-05, finished: 2026-09-01}",
            StringComparison.Ordinal));
        repo.Git("add", "-A");
        var found = Errors(repo.Problems("--staged"));
        found.ShouldContain(m => m.StartsWith("projects/Test-Lab/Test-Project/project.yaml: project.yaml is not valid YAML", StringComparison.Ordinal));
        found.ShouldContain(m => m.EndsWith("experiment.yaml: step data_acquisition: finished before it started", StringComparison.Ordinal));
    }

    [Fact]
    public void An_inbox_file_forced_into_the_index_is_refused()
    {
        using var repo = TestRepo.Create();
        var original = Path.Combine(repo.Root, "inbox", "2026-10-Test", "octopus.csv");
        TestRepo.WriteCsv(original, [["Sample_ID"], ["S1"]]);
        repo.Git("add", "-f", "inbox/2026-10-Test/octopus.csv");
        Errors(repo.Problems("--staged")).ShouldContain(m => m.Contains("inbox/ holds working files", StringComparison.Ordinal));
    }

    [Fact]
    public void The_staged_version_is_what_counts()
    {
        using var repo = TestRepo.Create();
        var folder = repo.NewProject();
        var wiki = Path.Combine(folder, "wiki.yaml");
        Write(wiki, "plan: [one, two\n");
        repo.Git("add", "-A");
        // Fixing the working copy without staging the fix does not help: the commit would still
        // contain the broken file.
        Write(wiki, "plan: [one, two]\n");
        Errors(repo.Problems("--staged")).ShouldContain(m => m.Contains("wiki.yaml", StringComparison.Ordinal));
        repo.Git("add", "-A");
        Errors(repo.Problems("--staged")).ShouldBeEmpty();
    }

    [Fact]
    public void Full_check_reads_the_working_copy_too()
    {
        using var repo = TestRepo.Create();
        var folder = repo.NewProject();
        Write(Path.Combine(folder, "wiki.yaml"), "plan: [one, two\n");
        Errors(repo.Problems()).ShouldContain(m => m.Contains("wiki.yaml: is not valid YAML", StringComparison.Ordinal));
    }
}
