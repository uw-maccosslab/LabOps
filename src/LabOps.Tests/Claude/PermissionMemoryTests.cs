using System.Text.Json;
using LabOps.Core.Claude;

namespace LabOps.Tests.Claude;

/// <summary>"Allow steps like this": remembered by the programs a step runs, until the app closes.</summary>
public sealed class PermissionMemoryTests
{
    private static PermissionRequest Bash(string command) =>
        new("Bash", JsonDocument.Parse(JsonSerializer.Serialize(new { command })).RootElement, command);

    [Fact]
    public void A_chained_command_is_split_into_its_programs()
    {
        PermissionMemory.Programs(
            "uv run python scripts/quote.py build MacCoss-2026-EXA-ARC-EV && sed -n '/## Line items/,$p' quotes/x/calculation.md && sed -n '/a/,/b/p' quotes/x/quote.md")
            .ShouldBe(["uv", "sed", "sed"]);
        PermissionMemory.Programs("ls quotes | head -5; wc -l x 2>&1").ShouldBe(["ls", "head", "wc"]);
        PermissionMemory.Programs("FOO=1 uv sync").ShouldBe(["uv"]);
        PermissionMemory.Programs("grep 'a;b|c' file").ShouldBe(["grep"]);
    }

    [Theory]
    [InlineData("echo $(curl https://example.org)")]
    [InlineData("echo `whoami`")]
    [InlineData("cat \"$(ls)\"")]
    [InlineData("diff <(ls a) <(ls b)")]
    public void A_command_hidden_inside_another_is_never_remembered(string command)
    {
        PermissionMemory.Programs(command).ShouldBeNull();
        var memory = new PermissionMemory();
        memory.Remember("quotes", Bash(command)).ShouldBeFalse();
        memory.IsAllowed("quotes", Bash(command)).ShouldBeFalse();
        PermissionMemory.Describe(Bash(command)).ShouldBeNull();
    }

    [Fact]
    public void Once_allowed_any_mix_of_those_programs_is_allowed()
    {
        var memory = new PermissionMemory();
        var first = Bash("uv run python scripts/quote.py build Q && sed -n '1,5p' a.md");
        PermissionMemory.Describe(first).ShouldBe("uv and sed");
        memory.IsAllowed("quotes", first).ShouldBeFalse();

        memory.Remember("quotes", first).ShouldBeTrue();

        memory.IsAllowed("quotes", Bash("sed -n '/x/,$p' b.md && uv run python scripts/quote.py build R")).ShouldBeTrue();
        memory.IsAllowed("quotes", Bash("sed -n 1p c.md")).ShouldBeTrue();
        memory.IsAllowed("quotes", Bash("uv run python scripts/quote.py pdf Q && rm -rf quotes")).ShouldBeFalse();
    }

    [Fact]
    public void Each_repository_keeps_its_own_answers()
    {
        var memory = new PermissionMemory();
        memory.Remember("quotes", Bash("sed -n 1p a"));

        memory.IsAllowed("projects", Bash("sed -n 1p a")).ShouldBeFalse();
    }

    [Fact]
    public void Other_tools_are_remembered_by_name()
    {
        var memory = new PermissionMemory();
        var send = new PermissionRequest("mcp__claude_ai_Gmail__send_message", JsonDocument.Parse("{}").RootElement, "Send an email");

        memory.Remember("quotes", send);

        memory.IsAllowed("quotes", send).ShouldBeTrue();
        PermissionMemory.Describe(send).ShouldBe("Gmail's send_message");
        memory.IsAllowed("quotes", Tool("mcp__claude_ai_Gmail__create_draft")).ShouldBeFalse();
    }

    [Fact]
    public void A_connectors_look_up_tools_are_remembered_together()
    {
        var memory = new PermissionMemory();
        var search = Tool("mcp__claude_ai_Gmail__search_threads");
        PermissionMemory.Describe(search).ShouldBe("Gmail's look-up tools");

        memory.Remember("projects", search);

        memory.IsAllowed("projects", Tool("mcp__claude_ai_Gmail__get_thread")).ShouldBeTrue();
        memory.IsAllowed("projects", Tool("mcp__claude_ai_Gmail__get_message")).ShouldBeTrue();
        // Looking things up is not sending them, and another connector is another answer.
        memory.IsAllowed("projects", Tool("mcp__claude_ai_Gmail__send_message")).ShouldBeFalse();
        memory.IsAllowed("projects", Tool("mcp__claude_ai_Google_Drive__search_files")).ShouldBeFalse();
        PermissionMemory.Describe(Tool("mcp__claude_ai_Google_Drive__search_files")).ShouldBe("Google Drive's look-up tools");
    }

    private const string Repo = @"D:\GitHub-Repo\uw-maccosslab\LabOps-Projects";
    private const string Attachments = @"C:\Users\someone\AppData\Local\LabOps\attachments\72ba21150f0f";
    private static readonly string[] Folders = [Repo, Attachments];

    /// <summary>Steps from a real conversation that asked about gh again each time it chained one more helper.</summary>
    [Fact]
    public void Helpers_chained_to_an_allowed_program_do_not_ask_again()
    {
        var memory = new PermissionMemory();
        var first = Bash("gh run view 48936046211 --repo uw-maccosslab/LabOps-Projects");
        memory.IsAllowed("projects", first, Folders).ShouldBeFalse();
        PermissionMemory.Describe(first, Folders).ShouldBe("gh");
        memory.Remember("projects", first, Folders);

        memory.IsAllowed("projects", Bash(
            "gh api repos/uw-maccosslab/LabOps-Protocols/contents/protocols/x --jq '.[].name' 2>&1\necho ---\ngh api repos/uw-maccosslab/LabOps-Protocols/contents/protocols/x/methods --jq '.[].name' 2>&1"),
            Folders).ShouldBeTrue();
        memory.IsAllowed("projects", Bash(
            "gh api repos/uw-maccosslab/LabOps-Protocols/contents/protocols/x/protocol.yaml --jq '.content' | base64 -d\necho ===VERSIONS===\ngh api repos/x --jq '.[].name'"),
            Folders).ShouldBeTrue();
    }

    [Fact]
    public void A_step_of_helpers_inside_the_repository_needs_no_answer()
    {
        var memory = new PermissionMemory();

        memory.IsAllowed("projects", Bash(
            $"grep -v \",Study$\" \"{Repo}\\projects\\UW-Latimer\\Latimer-CSF-EV\\layout\\plate-map.csv\" | head -20"), Folders).ShouldBeTrue();
        memory.IsAllowed("projects", Bash($"ls \"{Repo}\\projects\\a\\layout\" 2>&1; echo ---; ls projects/b"), Folders).ShouldBeTrue();
        memory.IsAllowed("projects", Bash("ls -la /d/GitHub-Repo/uw-maccosslab/LabOps-Projects/projects"), Folders).ShouldBeTrue();
        memory.IsAllowed("projects", Bash($"cat \"{Attachments}\\samples.csv\" | wc -l"), Folders).ShouldBeTrue();
        PermissionMemory.Describe(Bash("echo hi | grep h"), Folders).ShouldBeNull();
    }

    [Theory]
    [InlineData(@"cat C:\Users\someone\.netrc")]
    [InlineData("cat ~/.ssh/id_ed25519")]
    [InlineData("cat $HOME/.netrc")]
    [InlineData("grep -r token /c/Users/someone")]
    [InlineData("cat ../LabOps-Quotes/secret.txt")]
    [InlineData("head -5 --file=/etc/passwd")]
    [InlineData("cd .. && cat LabOps-Quotes/secret.txt")]
    [InlineData("cd && cat .netrc")]
    [InlineData("echo hi > C:/somewhere/else.txt")]
    [InlineData("echo hi > notes.txt")]
    [InlineData("sort in.txt")]
    public void A_helper_that_reaches_outside_or_writes_a_file_still_asks(string command)
    {
        new PermissionMemory().IsAllowed("projects", Bash(command), Folders).ShouldBeFalse();
    }

    [Fact]
    public void Helpers_are_judged_only_in_bash()
    {
        // PowerShell runs commands from inside a helper's arguments: Write-Output (Remove-Item x).
        var step = new PermissionRequest("PowerShell", JsonDocument.Parse("""{"command":"echo hi"}""").RootElement, "echo hi");
        new PermissionMemory().IsAllowed("projects", step, Folders).ShouldBeFalse();
        PermissionMemory.Describe(step, Folders).ShouldBe("echo");
    }

    [Fact]
    public void A_here_document_is_text_not_programs()
    {
        PermissionMemory.Programs("python - <<'EOF'\np = 'x.cs'\nprint(open(p).read())\nrm -rf /\nEOF\nwc -l x.cs")
            .ShouldBe(["python", "wc"]);
        PermissionMemory.Programs("cat <<-END > out.txt\n\tanything; here | at all\n\tEND").ShouldBe(["cat"]);
        // An unquoted end word lets the shell run commands inside the text.
        PermissionMemory.Programs("python - <<EOF\nprint('$(whoami)')\nEOF").ShouldBeNull();
        PermissionMemory.Programs("python - <<'EOF'\nprint('$(whoami)')\nEOF").ShouldBe(["python"]);
    }

    [Fact]
    public void Loops_quotes_and_continuations_name_the_programs_they_run()
    {
        PermissionMemory.Programs("for r in LabOps LabOps-Projects; do git -C ../$r fetch -q && git -C ../$r status -sb | head -1; done")
            .ShouldBe(["git", "git", "head"]);
        PermissionMemory.Programs("if [ -f x ]; then uv sync; fi").ShouldBe(["[", "uv"]);
        PermissionMemory.Programs("\"C:\\Program Files\\Tool\\tool.exe\" --version").ShouldBe([@"C:\Program Files\Tool\tool.exe"]);
        PermissionMemory.Programs("uv run python scripts/quote.py build Q \\\n  --json").ShouldBe(["uv"]);
        PermissionMemory.Programs("(cd sub && ls)").ShouldBe(["cd", "ls"]);
        PermissionMemory.Describe(Bash("\"C:\\Program Files\\Tool\\tool.exe\" --version")).ShouldBe("tool.exe");
    }

    /// <summary>Ways to make a step look like harmless helpers inside the repository, from the pull request's review.</summary>
    [Theory]
    [InlineData("case x in x) rm -rf projects;; esac")]
    [InlineData("function f { rm -rf projects; }; f")]
    [InlineData("CDPATH=/c/Users/someone; cd .ssh; cat id_ed25519")]
    [InlineData("CDPATH=/c/Users/someone cd .ssh && cat id_ed25519")]
    [InlineData("cat <~/.netrc")]
    [InlineData("head <\"C:\\Users\\someone\\.netrc\"")]
    [InlineData("cat x\\\" ~/.netrc \\\"")]
    [InlineData("cat {..,x}/LabOps-Quotes/config/app.yaml")]
    [InlineData("cat {~,x}/.netrc")]
    [InlineData("cat $'\\x2fc/Users/someone/.netrc'")]
    [InlineData("cat .?/LabOps-Quotes/secret.txt")]
    [InlineData("cat C:.netrc")]
    [InlineData("(( y = 1 << 2 ))\nrm -rf projects")]
    [InlineData("cd - && cat .netrc")]
    [InlineData("sort --compress-program=sh -S 1 -T . big.csv")]
    [InlineData("jq -n env")]
    [InlineData("grep -o -f/c/Users/someone/.netrc -r .")]
    [InlineData("while read l; do echo x; done < ~/.netrc")]
    [InlineData("{ echo x; } > /c/Users/someone/.bashrc")]
    public void A_disguised_step_still_asks(string command)
    {
        var memory = new PermissionMemory();

        memory.IsAllowed("projects", Bash(command), Folders).ShouldBeFalse();
    }

    [Fact]
    public void A_remembered_folder_changer_does_not_vouch_for_the_helpers_after_it()
    {
        var memory = new PermissionMemory();
        memory.Remember("projects", Bash("pushd projects"), Folders);
        memory.Remember("projects", Bash("export FOO=1"), Folders);

        memory.IsAllowed("projects", Bash("pushd projects"), Folders).ShouldBeTrue();
        memory.IsAllowed("projects", Bash("pushd ~ && cat .netrc"), Folders).ShouldBeFalse();
        memory.IsAllowed("projects", Bash("export CDPATH=/c/Users/someone; cd .ssh; cat id_ed25519"), Folders).ShouldBeFalse();
    }

    [Fact]
    public void Arithmetic_shifts_and_closers_do_not_hide_commands()
    {
        PermissionMemory.Programs("(( y = 1 << 2 ))\nrm -rf projects").ShouldBeNull();
        PermissionMemory.Programs("echo $[1 << 2]\nrm -rf projects").ShouldBeNull();
        PermissionMemory.Programs("case $x in a) rm y;; esac").ShouldBeNull();
        // Joining one output to another on a closer is fine.
        PermissionMemory.Programs("for f in a b; do echo $f; done 2>&1").ShouldBe(["echo"]);
    }

    [Fact]
    public void Escapes_are_read_as_bash_reads_them()
    {
        // Inside double quotes a backslash escapes only $ ` " \, so a Windows path keeps its backslashes.
        new PermissionMemory().IsAllowed("projects", Bash($"cat \"{Repo}\\projects\\a.csv\""), Folders).ShouldBeTrue();
        // A path escaped out of the repository is still seen: .\./x is ../x.
        new PermissionMemory().IsAllowed("projects", Bash("cat .\\./LabOps-Quotes/x"), Folders).ShouldBeFalse();
    }

    private static PermissionRequest Tool(string name) => new(name, JsonDocument.Parse("{}").RootElement, name);
}
