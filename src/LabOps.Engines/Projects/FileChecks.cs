using System.Diagnostics;
using System.Text;
using LabOps.Engines.Yaml;

namespace LabOps.Engines.Projects;

/// <summary>
/// What may be committed under projects/, file by file, and the pre-commit check that runs this on
/// every staged file (check --staged). Sample details are not checked: everyone with access to
/// LabOps-Projects may see all of them, and human samples come under an IRB-approved protocol
/// (Mike's decision of 2026-12-01, which replaced the identifier rules ported from project.py).
/// What is left keeps the records readable and the repository fit to clone.
/// </summary>
public static class FileChecks
{
    // GitHub refuses a file over 100 MB and warns over 50 MB, and every clone carries every version
    // of every file forever. A collaborator's manifest or sample sheet is far smaller; anything this
    // large is data that belongs on Panorama.
    public const int MaxFileBytes = 25 * 1024 * 1024;

    // The records, each at its place; a file of the same name anywhere else is data.
    private static readonly Dictionary<string, int> RecordDepths = new(StringComparer.Ordinal)
    {
        ["lab.yaml"] = 3, ["project.yaml"] = 4, ["experiment.yaml"] = 5,
    };

    /// <summary>What a file under projects/ is: "record", "wiki" (a project's wiki.yaml) or "data".</summary>
    public static string Role(string name)
    {
        var parts = name.Split('/');
        if (RecordDepths.TryGetValue(parts[^1], out var depth) && depth == parts.Length)
        {
            return "record";
        }

        return parts[^1] == Validation.WikiFile && parts.Length == 4 ? "wiki" : "data";
    }

    /// <summary>
    /// check_file: the problems with one file under projects/, from its repository path and what it
    /// holds, each as "path: message". `parseErrors` false leaves a record that does not parse to
    /// the structure check, which reports it.
    /// </summary>
    public static List<string> CheckFile(string name, byte[] data, bool parseErrors = true)
    {
        var fileName = name[(name.LastIndexOf('/') + 1)..];
        if (data.Length > MaxFileBytes)
        {
            return [$"{name}: is larger than {MaxFileBytes / (1024 * 1024)} MB; keep data this large on Panorama and link the folder"];
        }

        var role = Role(name);
        if (role == "data")
        {
            return [];
        }

        string text;
        try
        {
            text = Sheets.DecodeText(data, name);
        }
        catch (EngineError ex)
        {
            return [$"{name}: could not be read: {ex.Message}"];
        }

        if (role == "record")
        {
            var (_, problem) = Records.Parse(text, fileName);
            return problem is not null && parseErrors ? [$"{name}: {problem}"] : [];
        }

        try
        {
            YamlLoader.Load(text);
            return [];
        }
        catch (YamlProblemException ex)
        {
            return [$"{name}: is not valid YAML ({ex.Problem} (line {ex.Line}))"];
        }
    }

    /// <summary>
    /// The structure rules a staged record or wiki.yaml must meet, from its text and path alone, so
    /// that a file the listing could not use never reaches the others.
    /// </summary>
    public static List<(string Level, string Message)> StagedRules(string name, string text, IReadOnlySet<string> knownPeople)
    {
        var parts = name.Split('/');
        var role = Role(name);
        if (role == "wiki")
        {
            try
            {
                return Validation.WikiRules(YamlLoader.Load(text), name);
            }
            catch (YamlProblemException)
            {
                return [];
            }
        }

        if (role != "record")
        {
            return [];
        }

        var (d, problem) = Records.Parse(text, parts[^1]);
        if (problem is not null)
        {
            return [];
        }

        return parts[^1] switch
        {
            "lab.yaml" => Validation.LabRules(d, parts[^2]),
            "project.yaml" => Validation.ProjectRules(d, parts[^2], knownPeople),
            _ => Validation.ExperimentRules(d, parts[^2], knownPeople),
        };
    }

    private static readonly string[] FileModes = ["100644", "100755"];   // a link is 120000 and a submodule 160000

    /// <summary>
    /// The pre-commit check: every file the commit adds or changes under projects/, as it is
    /// staged, and nothing from inbox/ (working files such as the Octopus input).
    /// </summary>
    public static List<(string Level, string Message)> CheckStaged(ProjectRepository repo)
    {
        var entries = StagedFiles(repo.Root);
        var underProjects = entries.Where(e => e.Path.StartsWith("projects/", StringComparison.OrdinalIgnoreCase) && FileModes.Contains(e.Mode)).ToList();
        var contents = ReadBlobs(repo.Root, [.. underProjects.Select(e => e.Blob)]);
        var known = repo.People();
        var found = new List<(string, string)>();
        foreach (var (mode, blob, name) in entries)
        {
            var lower = name.ToLowerInvariant();
            if (lower.StartsWith("inbox/", StringComparison.Ordinal))
            {
                found.Add(("ERROR", $"{name}: inbox/ holds working files and is never committed; unstage it (a collaborator's "
                                    + "original goes in the project's metadata/received/)"));
                continue;
            }

            if (!lower.StartsWith("projects/", StringComparison.Ordinal))
            {
                continue;
            }

            if (!FileModes.Contains(mode))
            {
                found.Add(("ERROR", $"{name}: only files are committed under projects/, not links or submodules"));
                continue;
            }

            var data = contents.GetValueOrDefault(blob, []);
            var problems = CheckFile(name, data);
            found.AddRange(problems.Select(p => ("ERROR", p)));
            if (problems.Count == 0 && Role(name) != "data")
            {
                found.AddRange(StagedRules(name, Sheets.DecodeText(data, name), known)
                    .Where(r => r.Level == "ERROR").Select(r => ("ERROR", $"{name}: {r.Message}")));
            }
        }

        return found;
    }

    /// <summary>(mode, blob, path) for every file the commit adds, copies, modifies, renames (at its new path) or changes in type.</summary>
    private static List<(string Mode, string Blob, string Path)> StagedFiles(string root)
    {
        var output = Encoding.UTF8.GetString(Git(root, ["diff", "--cached", "--raw", "-z", "--no-abbrev", "--diff-filter=ACMRT"], null)).Split('\0');
        var entries = new List<(string, string, string)>();
        var i = 0;
        while (i < output.Length && output[i].StartsWith(':'))
        {
            // ":old-mode new-mode old-blob new-blob STATUS", then the path(s)
            var fields = output[i][1..].Split(' ');
            var (mode, blob, status) = (fields[1], fields[3], fields[4]);
            var paths = status.Length > 0 && status[0] is 'R' or 'C' ? 2 : 1;
            entries.Add((mode, blob, output[i + paths]));
            i += 1 + paths;
        }

        return entries;
    }

    /// <summary>What each blob holds, read with one git process rather than one per file.</summary>
    private static Dictionary<string, byte[]> ReadBlobs(string root, IReadOnlyList<string> blobs)
    {
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (blobs.Count == 0)
        {
            return contents;
        }

        var output = Git(root, ["cat-file", "--batch"], Encoding.ASCII.GetBytes(string.Concat(blobs.Select(b => b + "\n"))));
        var pos = 0;
        foreach (var blob in blobs)
        {
            // each answer is "<blob> blob <size>\n<content>\n", or "<blob> missing\n"
            var end = Array.IndexOf(output, (byte)'\n', pos);
            var header = Encoding.ASCII.GetString(output, pos, end - pos).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            pos = end + 1;
            if (header[^1] != "missing")
            {
                var size = int.Parse(header[2], System.Globalization.CultureInfo.InvariantCulture);
                contents[blob] = output[pos..(pos + size)];
                pos += size + 1;
            }
        }

        return contents;
    }

    private static byte[] Git(string root, IReadOnlyList<string> args, byte[]? input)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            start.ArgumentList.Add(a);
        }

        using var process = Process.Start(start) ?? throw new EngineError("git could not be started");
        var stderr = process.StandardError.ReadToEndAsync();
        if (input is not null)
        {
            // Write on another thread: git answers as it reads, and a full pipe would stop both.
            var writer = Task.Run(() =>
            {
                process.StandardInput.BaseStream.Write(input);
                process.StandardInput.Close();
            });
            using var buffer = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(buffer);
            writer.Wait();
            process.WaitForExit();
            return process.ExitCode == 0 ? buffer.ToArray() : throw new EngineError($"git {args[0]} failed: {stderr.Result.Trim()}");
        }

        using (var buffer = new MemoryStream())
        {
            process.StandardOutput.BaseStream.CopyTo(buffer);
            process.WaitForExit();
            return process.ExitCode == 0 ? buffer.ToArray() : throw new EngineError($"git {args[0]} failed: {stderr.Result.Trim()}");
        }
    }
}
