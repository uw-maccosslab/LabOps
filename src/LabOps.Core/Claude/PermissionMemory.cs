using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LabOps.Core.Claude;

/// <summary>
/// Remembers "allow steps like this" answers until the app closes, separately for each repository.
/// </summary>
/// <remarks>
/// <para>
/// A shell step is remembered by the programs it runs, not by its exact text. Claude often chains
/// commands (<c>quote.py build ... &amp;&amp; sed -n ...</c>), and the next step chains them a little
/// differently, so remembering the whole text, or only its first program, asks again and again.
/// A step is allowed when every program in it has been allowed.
/// </para>
/// <para>
/// Small helpers that only print or read (<c>echo</c>, <c>head</c>, <c>grep</c>, <c>base64</c> and
/// the like) never need an answer in a Bash step, as long as everything they name is inside the
/// repository or the conversation's attachments and they write no file. Without this, each step
/// that added one more helper to an already allowed program (<c>gh api ... | base64 -d</c>, then
/// <c>gh api ...; echo ---</c>) asked again, which reads as being asked the same thing over and over.
/// Reading anywhere else on the computer still asks: Claude Code forwards such a step because it
/// reaches outside the folders it was given, and a collaborator's file must not be able to talk
/// Claude into reading the user's credentials unasked.
/// </para>
/// <para>
/// A step that runs a command inside another (<c>$(...)</c>, backticks) is never remembered: what
/// it runs is hidden inside an allowed program's arguments. Such a step is always asked about.
/// A connector's tools that only look things up (Gmail's search, get and list tools) are
/// remembered together; any other tool is remembered by name.
/// </para>
/// </remarks>
public sealed class PermissionMemory
{
    private const string LookUpTools = "*look-up";

    /// <summary>Programs that only print or read, allowed inside any Bash step (see the remarks).</summary>
    /// <remarks>
    /// Not sort, whose --compress-program runs another program, and not jq, whose <c>env</c>
    /// prints every environment variable, GitHub tokens included.
    /// </remarks>
    private static readonly HashSet<string> Helpers = new(StringComparer.Ordinal)
    {
        "echo", "printf", "cat", "head", "tail", "wc", "ls", "grep", "cut", "tr", "base64",
        "pwd", "cd", "true", "basename", "dirname", "nl", "column",
    };

    /// <summary>
    /// Commands that can change the folder or what later commands do (pushd ~, export CDPATH=...,
    /// source a file). After one, no later helper is trusted to stay inside the repository.
    /// </summary>
    private static readonly HashSet<string> StateChangers = new(StringComparer.Ordinal)
    {
        "pushd", "popd", "export", "declare", "typeset", "local", "readonly", "set", "shopt", "source", ".",
        "alias", "eval", "builtin", "command", "enable", "hash", "unset",
    };

    /// <summary>The first word of a connector tool's name that marks it as only looking things up.</summary>
    private static readonly HashSet<string> LookUpVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "list", "search", "read", "query", "fetch", "find", "lookup", "describe", "view", "show", "count",
    };

    private readonly HashSet<string> _allowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    /// <summary>True when every program (or the tool) in the step has been allowed in this repository.</summary>
    /// <param name="folders">The repository folder (where commands run) and any other folder the conversation may read.</param>
    public bool IsAllowed(string repository, PermissionRequest request, IReadOnlyList<string>? folders = null)
    {
        var keys = Keys(request, folders ?? []);
        lock (_gate)
        {
            return keys is not null && keys.All(k => _allowed.Contains($"{repository}|{k}"));
        }
    }

    /// <summary>Allows every program (or the tool) in the step from now on, in this repository.</summary>
    /// <returns>False when the step cannot be remembered (it hides a command inside another).</returns>
    public bool Remember(string repository, PermissionRequest request, IReadOnlyList<string>? folders = null)
    {
        var keys = Keys(request, folders ?? []);
        if (keys is null)
        {
            return false;
        }

        lock (_gate)
        {
            foreach (var key in keys)
            {
                _allowed.Add($"{repository}|{key}");
            }
        }

        return true;
    }

    /// <summary>What the checkbox would remember, for its label: "uv and sed", or "Gmail's look-up tools".</summary>
    public static string? Describe(PermissionRequest request, IReadOnlyList<string>? folders = null)
    {
        var names = (Keys(request, folders ?? []) ?? []).Select(Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count switch
        {
            0 => null,
            1 => names[0],
            _ => string.Join(", ", names[..^1]) + " and " + names[^1],
        };
    }

    private static string Label(string key)
    {
        if (key.Split(':', 2) is [_, var program])
        {
            // A program run by its full path is remembered by that path, but named by its file.
            var name = Path.GetFileName(program);
            return name.Length > 0 ? name : program;
        }

        if (McpTool(key) is (var server, var tool))
        {
            var connector = ConnectorName(server);
            return tool == LookUpTools ? $"{connector}'s look-up tools" : $"{connector}'s {tool}";
        }

        return key;
    }

    /// <summary>
    /// "Bash:uv", "Bash:sed" for a shell step; a connector's look-up tools as one key; the tool name
    /// otherwise. Empty when nothing in the step needs an answer; null when it cannot be remembered.
    /// </summary>
    internal static IReadOnlyList<string>? Keys(PermissionRequest request, IReadOnlyList<string> folders)
    {
        if (request.ToolName is not ("Bash" or "PowerShell"))
        {
            if (McpTool(request.ToolName) is (var server, var tool) && tool.Split('_', 2)[0] is var verb && LookUpVerbs.Contains(verb))
            {
                return [$"mcp__{server}__{LookUpTools}"];
            }

            return [request.ToolName];
        }

        if (request.Input.ValueKind != JsonValueKind.Object
            || !request.Input.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var posix = request.ToolName == "Bash";
        var commands = Commands(command.GetString() ?? "", posix);
        if (commands is null)
        {
            return null;
        }

        var keys = new List<string>();
        // Commands start in the repository folder; a cd elsewhere makes every relative path suspect.
        var inside = true;
        foreach (var c in commands)
        {
            // A variable can move what a later helper reads (CDPATH=/c/Users/x; cd .ssh; cat id).
            if (c.Assigns)
            {
                inside = false;
            }

            if (c.Program.Length == 0)
            {
                continue;
            }

            // PowerShell can run a command from a helper's arguments ((...), { ... }), so only Bash steps get helpers.
            var helper = posix && inside && !c.WritesFile && Helpers.Contains(c.Program)
                && c.Arguments.All(a => StaysInside(a, folders));

            if (c.Program == "cd")
            {
                // cd with no folder goes home, and cd - goes back to wherever the shell was before.
                inside = inside && c.Arguments.Count > 0 && !c.Arguments.Contains("-") && helper;
            }
            else if (StateChangers.Contains(c.Program))
            {
                inside = false;
            }

            if (!helper)
            {
                keys.Add($"{request.ToolName}:{c.Program}");
            }
        }

        return keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The program each part of a command line runs; null when a command is hidden inside another.</summary>
    internal static IReadOnlyList<string>? Programs(string commandLine, bool posix = true) =>
        Commands(commandLine, posix)?.Where(c => c.Program.Length > 0).Select(c => c.Program).ToList();

    /// <summary>One program a command line runs, with its arguments; an empty program for a line that only sets variables.</summary>
    internal sealed record Command(string Program, IReadOnlyList<string> Arguments, bool WritesFile, bool Assigns = false);

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal) { "if", "then", "else", "elif", "do", "while", "until", "!", "time", "{", "(" };
    // A loop's header runs nothing itself; its commands follow "do" in later segments.
    private static readonly HashSet<string> Headers = new(StringComparer.Ordinal) { "for", "select" };
    // A case arm or a function body runs commands in the same segment as its header, where they cannot be told apart.
    private static readonly HashSet<string> Unjudged = new(StringComparer.Ordinal) { "case", "function" };
    private static readonly HashSet<string> Closers = new(StringComparer.Ordinal) { "done", "fi", "esac", "}", ")", ";;" };
    private static readonly HashSet<string> NoFile = new(StringComparer.OrdinalIgnoreCase) { "/dev/null", "nul", "$null", "/dev/stdout", "/dev/stderr" };

    /// <summary>
    /// The commands in a command line, splitting on unquoted <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>,
    /// <c>|</c>, <c>&amp;</c> and line breaks, and skipping the text of a here-document (a script
    /// fed to <c>python - &lt;&lt;'EOF'</c> is not a list of programs). Null when a command is
    /// hidden inside another, so the step must be asked about.
    /// </summary>
    internal static IReadOnlyList<Command>? Commands(string commandLine, bool posix = true)
    {
        var segments = new List<(string Text, bool WritesFile)>();
        var current = new StringBuilder();
        var writes = false;
        var hereDocuments = new List<(string Word, bool Quoted, bool StripTabs)>();
        char? quote = null;
        var line = commandLine;

        char? At(int index) => index < line.Length ? line[index] : null;

        void EndSegment()
        {
            segments.Add((current.ToString(), writes));
            current.Clear();
            writes = false;
        }

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            var next = At(i + 1);
            if (quote is not null)
            {
                if (posix && quote == '"' && c == '\\' && next is not null)
                {
                    current.Append(c).Append(next.Value);
                    i++;
                    continue;
                }

                if (c == quote)
                {
                    quote = null;
                }
                else if (quote == '"' && (c == '`' || (c == '$' && next == '(')))
                {
                    return null;
                }

                current.Append(c);
                continue;
            }

            switch (c)
            {
                case '\\' when posix && next is '\n' or '\r':
                    // A line continuation, not a new command.
                    i += next == '\r' && At(i + 2) == '\n' ? 2 : 1;
                    break;
                case '\\' when posix && next is not null:
                    current.Append(c).Append(next.Value);
                    i++;
                    break;
                case '\'' or '"':
                    quote = c;
                    current.Append(c);
                    break;
                case '`':
                    return null;
                case '$' when next == '(':
                    return null;
                case '<' or '>' when next == '(':
                    return null;
                case '<' when posix && next == '<' && At(i + 2) == '<':
                    // A here-string (<<<), whose text is an ordinary word.
                    current.Append("<<<");
                    i += 2;
                    break;
                case '<' when posix && next == '<':
                {
                    // In arithmetic, << shifts bits; read as a here-document it would hide the lines after it.
                    var sofar = current.ToString();
                    if (sofar.Contains("((", StringComparison.Ordinal) || sofar.Contains("$[", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    var end = HereDocumentWord(line, i + 2, out var word, out var quoted, out var stripTabs);
                    if (word.Length == 0)
                    {
                        return null;
                    }

                    hereDocuments.Add((word, quoted, stripTabs));
                    current.Append(line, i, end - i);
                    i = end - 1;
                    break;
                }

                case '>':
                    writes |= RedirectsToFile(line, i + 1);
                    current.Append(c);
                    break;
                case '&' when (i > 0 && line[i - 1] == '>') || next == '>':
                    // A redirection (2>&1, &>file), not a separator; the > decides whether it writes a file.
                    current.Append(c);
                    break;
                case '\n' when hereDocuments.Count > 0:
                {
                    EndSegment();
                    var position = i + 1;
                    foreach (var (word, quoted, stripTabs) in hereDocuments)
                    {
                        while (position < line.Length)
                        {
                            var lineEnd = line.IndexOf('\n', position);
                            if (lineEnd < 0)
                            {
                                lineEnd = line.Length;
                            }

                            var text = line[position..lineEnd].TrimEnd('\r');
                            position = lineEnd + 1;
                            if ((stripTabs ? text.TrimStart('\t') : text) == word)
                            {
                                break;
                            }

                            // An unquoted word lets the shell run $(...) and backticks inside the text.
                            if (!quoted && (text.Contains("$(", StringComparison.Ordinal) || text.Contains('`', StringComparison.Ordinal)))
                            {
                                return null;
                            }
                        }
                    }

                    hereDocuments.Clear();
                    i = position - 1;
                    break;
                }

                case ';' or '|' or '&' or '\n' or '\r':
                    EndSegment();
                    break;
                default:
                    current.Append(c);
                    break;
            }
        }

        EndSegment();

        var commands = new List<Command>();
        foreach (var (text, writesFile) in segments)
        {
            var words = Words(text.Trim().TrimStart('(', '{'), posix);
            // Skip leading variable assignments (NAME=value command ...) and shell keywords (if, do, ...).
            var start = 0;
            var assigns = false;
            while (start < words.Count && (Assignment.IsMatch(words[start]) || Keywords.Contains(words[start])))
            {
                assigns |= Assignment.IsMatch(words[start]);
                start++;
            }

            if (start < words.Count && Unjudged.Contains(words[start]))
            {
                return null;
            }

            if (start < words.Count && Closers.Contains(words[start]))
            {
                // A redirection on a closer applies to the whole block: done < ~/.netrc, { cat x; } > file.
                if (writesFile || words.Skip(start + 1).Any(w => !JoinedOutput.IsMatch(w)))
                {
                    return null;
                }

                continue;
            }

            if (start == words.Count || Headers.Contains(words[start]))
            {
                if (assigns)
                {
                    commands.Add(new Command("", [], writesFile, Assigns: true));
                }

                continue;
            }

            var program = words[start].TrimEnd(')');
            if (program.Length > 0)
            {
                commands.Add(new Command(program, words[(start + 1)..], writesFile, assigns));
            }
        }

        return commands;
    }

    private static readonly Regex Assignment = new(@"^[A-Za-z_][A-Za-z0-9_]*\+?=", RegexOptions.CultureInvariant);
    private static readonly Regex JoinedOutput = new(@"^\d*>&\d$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The words of one command, split on unquoted spaces, with their quotes removed and, in Bash,
    /// backslash escapes read as Bash reads them. Reading them any other way lets an escaped quote
    /// (<c>x\"</c>) open a quote Bash never opened and hide the next words inside one argument.
    /// </summary>
    private static List<string> Words(string text, bool posix)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        char? quote = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : (char?)null;
            if (quote is not null)
            {
                if (posix && quote == '"' && c == '\\' && next is '$' or '`' or '"' or '\\')
                {
                    word.Append(next.Value);
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    word.Append(c);
                }

                continue;
            }

            if (posix && c == '\\' && next is not null)
            {
                inWord = true;
                word.Append(next.Value);
                i++;
                continue;
            }

            if (c is ' ' or '\t')
            {
                if (inWord)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    inWord = false;
                }

                continue;
            }

            inWord = true;
            if (c is '\'' or '"')
            {
                quote = c;
            }
            else
            {
                word.Append(c);
            }
        }

        if (inWord)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    /// <summary>Reads a here-document's end word after &lt;&lt;; returns where the word ends.</summary>
    private static int HereDocumentWord(string line, int start, out string word, out bool quoted, out bool stripTabs)
    {
        var i = start;
        stripTabs = i < line.Length && line[i] == '-';
        if (stripTabs)
        {
            i++;
        }

        while (i < line.Length && line[i] is ' ' or '\t')
        {
            i++;
        }

        var text = new StringBuilder();
        quoted = false;
        char? quote = null;
        for (; i < line.Length; i++)
        {
            var c = line[i];
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
                else
                {
                    text.Append(c);
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                quoted = true;
            }
            else if (c == '\\')
            {
                quoted = true;
            }
            else if (char.IsWhiteSpace(c) || c is ';' or '|' or '&' or '<' or '>' or '(' or ')')
            {
                break;
            }
            else
            {
                text.Append(c);
            }
        }

        word = text.ToString();
        return i;
    }

    /// <summary>True when the redirection that starts just before <paramref name="start"/> writes a file.</summary>
    private static bool RedirectsToFile(string line, int start)
    {
        var i = start;
        if (i < line.Length && line[i] is '>' or '|')
        {
            i++;
        }

        // >&2, >&- : one output joined to another.
        if (i < line.Length && line[i] == '&' && i + 1 < line.Length && (char.IsDigit(line[i + 1]) || line[i + 1] == '-'))
        {
            return false;
        }

        if (i < line.Length && line[i] == '&')
        {
            i++;
        }

        while (i < line.Length && line[i] is ' ' or '\t')
        {
            i++;
        }

        var end = i;
        while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not (';' or '|' or '&' or '<' or '>' or ')'))
        {
            end++;
        }

        var target = line[i..end].Trim('\'', '"');
        return !NoFile.Contains(target);
    }

    private static readonly Regex Redirection = new(@"^\d*(<<<|<<-?|<>|<&|>&|>>|>\||&>>|&>|<|>)", RegexOptions.CultureInvariant);
    private static readonly Regex WindowsVariable = new(@"%[A-Za-z_]+%", RegexOptions.CultureInvariant);
    private static readonly Regex DotGlob = new(@"^\.[*?\[]", RegexOptions.CultureInvariant);
    private static readonly Regex DriveRoot = new(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);
    private static readonly Regex DriveRelative = new(@"^[A-Za-z]:", RegexOptions.CultureInvariant);
    private static readonly Regex GitBashDrive = new(@"^/([A-Za-z])(/|$)", RegexOptions.CultureInvariant);

    /// <summary>
    /// True when an argument names nothing outside <paramref name="folders"/>: no absolute path
    /// elsewhere, no way up out of the repository, no home folder or variable that could be either.
    /// </summary>
    /// <remarks>
    /// The argument is the word before Bash expands it, so anything Bash would still expand
    /// ({..,x}, {~,x}, $'\x2f...', $HOME, .* that may match ..) is taken as reaching outside.
    /// </remarks>
    internal static bool StaysInside(string argument, IReadOnlyList<string> folders)
    {
        // A redirection joined to its target (<~/.netrc, 2>file) names that target; a bare one names the next word.
        var value = Redirection.Replace(argument, "", 1);
        if (value.Length == 0)
        {
            return true;
        }

        if (value.StartsWith('-'))
        {
            if (value.IndexOf('=', StringComparison.Ordinal) is var equals and > 0)
            {
                // --file=/path names a path after the equals sign.
                value = value[(equals + 1)..];
            }
            else if (!value.StartsWith("--", StringComparison.Ordinal) && AttachedPath(value) is { } attached)
            {
                // -f/path names a path after the option letter.
                value = attached;
            }
        }

        // A $ at the very end is a pattern's end of line (grep ",Study$"); anywhere else Bash may expand it.
        var dollar = value.IndexOf('$', StringComparison.Ordinal);
        if (value.StartsWith('~') || value.Contains('{', StringComparison.Ordinal) || value.Contains('}', StringComparison.Ordinal)
            || (dollar >= 0 && dollar < value.Length - 1) || WindowsVariable.IsMatch(value) || DotGlob.IsMatch(value))
        {
            return false;
        }

        if (NoFile.Contains(value))
        {
            return true;
        }

        // C:file is relative to whatever folder drive C: was last in, not to the repository.
        if (DriveRelative.IsMatch(value) && !DriveRoot.IsMatch(value))
        {
            return false;
        }

        string path;
        if (GitBashDrive.Match(value) is { Success: true } drive)
        {
            path = $"{drive.Groups[1].Value}:\\{value[drive.Length..]}";
        }
        else if (DriveRoot.IsMatch(value) || value.StartsWith('/') || value.StartsWith('\\'))
        {
            path = value;
        }
        else if (value == ".." || value.StartsWith("../", StringComparison.Ordinal) || value.StartsWith("..\\", StringComparison.Ordinal)
                 || value.Contains("/..", StringComparison.Ordinal) || value.Contains("\\..", StringComparison.Ordinal))
        {
            if (folders.Count == 0)
            {
                return false;
            }

            path = Path.Combine(folders[0], value);
        }
        else
        {
            // A relative path (or a pattern, or a word) stays in the folder the command runs in.
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return folders.Any(f => IsWithin(full, f));
    }

    /// <summary>The path joined to a short option (-f/c/Users/x), from where it starts; null when there is none.</summary>
    private static string? AttachedPath(string option)
    {
        for (var i = 2; i < option.Length; i++)
        {
            var c = option[i];
            if (c is '/' or '\\' or '~'
                || (char.IsAsciiLetter(c) && i + 1 < option.Length && option[i + 1] == ':')
                || option.AsSpan(i).StartsWith(".."))
            {
                return option[i..];
            }
        }

        return null;
    }

    private static bool IsWithin(string path, string folder)
    {
        var root = Path.GetFullPath(folder).TrimEnd('\\', '/');
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path[root.Length] is '\\' or '/');
    }

    /// <summary>The connector and tool of an MCP tool name (mcp__server__tool).</summary>
    private static (string Server, string Tool)? McpTool(string name)
    {
        if (!name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = name["mcp__".Length..];
        var split = rest.IndexOf("__", StringComparison.Ordinal);
        return split > 0 && split + 2 < rest.Length ? (rest[..split], rest[(split + 2)..]) : null;
    }

    /// <summary>"claude_ai_Gmail" reads as "Gmail", "claude_ai_Google_Drive" as "Google Drive".</summary>
    private static string ConnectorName(string server)
    {
        var name = server.StartsWith("claude_ai_", StringComparison.OrdinalIgnoreCase) ? server["claude_ai_".Length..] : server;
        return name.Replace('_', ' ');
    }
}
