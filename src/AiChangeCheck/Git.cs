using System.Diagnostics;
using System.Text;

namespace AiChangeCheck;

/// <summary>Reads the changes by calling the git command line. Never modifies the repository.</summary>
class Git
{
    public string Root { get; }

    public Git(string startFolder)
    {
        if (!Directory.Exists(startFolder)) throw new UserError($"Folder not found: {startFolder}");
        Root = startFolder;
        var (code, output, error) = Run("rev-parse", "--show-toplevel");
        if (code != 0)
            throw new UserError(error.Contains("dubious ownership")
                ? $"Git refuses to read this repository because another user owns it: {startFolder}"
                : $"Not a git repository: {startFolder}");
        Root = output.TrimEnd('\r', '\n');
    }

    /// <summary>
    /// Finds the commit to compare with. For a branch such as main this is the point where the current
    /// branch split off, so newer commits on main are not mistaken for changes made here.
    /// </summary>
    public string ResolveBase(string reference)
    {
        var (code, output, _) = Run("rev-parse", "--verify", "--quiet", "--end-of-options", reference + "^{commit}");
        if (code != 0)
            throw new UserError(reference == "HEAD"
                ? "This repository has no commits yet, so there is nothing to compare with."
                : $"Unknown commit or branch: {reference}");
        var commit = output.Trim();
        var (found, split, _) = Run("merge-base", commit, "HEAD");
        return found == 0 ? split.Split('\n')[0].Trim() : commit; // no common commit, for example in a shallow clone
    }

    /// <summary>Compares the working folder (staged, unstaged and untracked files) with a commit.</summary>
    public List<ChangedFile> Changes(string commit)
    {
        var parts = Must("diff", "--name-status", "-z", "-M", "--no-relative", commit, "--").Split('\0');
        var modified = new List<(string Old, string New)>();
        var deleted = new List<string>();
        var added = new List<string>();

        for (var i = 0; i + 1 < parts.Length;)
        {
            var status = parts[i++];
            if (status.Length == 0) break;
            var path = parts[i++];
            switch (status[0])
            {
                case 'R': modified.Add((path, parts[i++])); break;
                case 'C': added.Add(parts[i++]); break;
                case 'A': added.Add(path); break;
                case 'D': deleted.Add(path); break;
                default: modified.Add((path, path)); break;
            }
        }
        added.AddRange(List("ls-files", "--others", "--exclude-standard", "-z"));

        // Agents often move a file without telling git: treat "deleted + new file with the same name" as a move.
        foreach (var gone in deleted.ToList())
        {
            var matches = added.Where(a => Path.GetFileName(a) == Path.GetFileName(gone)).ToList();
            if (matches.Count != 1) continue;
            modified.Add((gone, matches[0]));
            deleted.Remove(gone);
            added.Remove(matches[0]);
        }

        return modified.Select(m => Load(commit, m.Old, m.New))
            .Concat(added.Select(path => Load(commit, null, path)))
            .Concat(deleted.Select(path => Load(commit, path, null)))
            .OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    /// <summary>All files that are tracked or new, but not ignored.</summary>
    public IReadOnlyList<string> AllFiles => allFiles ??=
        List("ls-files", "--cached", "--others", "--exclude-standard", "-z").Distinct().ToList();
    IReadOnlyList<string>? allFiles;

    public string? ReadCurrent(string path)
    {
        var full = Path.Combine(Root, path);
        return File.Exists(full) ? File.ReadAllText(full) : null;
    }

    /// <summary>The file as it was in a commit, or null if it did not exist there.</summary>
    public string? ReadCommitted(string commit, string path)
    {
        // cat-file returns the stored bytes, without the conversions that a repository can configure.
        var (code, output, _) = Run("cat-file", "blob", $"{commit}:{path}");
        return code == 0 ? output.TrimStart('\uFEFF') : null;
    }

    ChangedFile Load(string commit, string? old, string? now)
    {
        var path = now ?? old!;
        var interesting = ChangedFile.IsCSharpPath(path) || Checks.PackageCheck.IsProjectFile(path);
        return interesting
            ? new(path, old is null ? null : ReadCommitted(commit, old), now is null ? null : ReadCurrent(now))
            : new(path, null, null); // counted, but its content is never read
    }

    string[] List(params string[] args) => Must(args).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    string Must(params string[] args)
    {
        var (code, output, error) = Run(args);
        return code == 0 ? output : throw new UserError($"git {args[0]} failed: {error.Trim()}");
    }

    (int Code, string Output, string Error) Run(params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0"; // do not disturb a git command running at the same time
        info.Environment["LC_ALL"] = "C";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output, error.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new UserError("git was not found. Install it and make sure it is on your PATH.");
        }
    }
}
