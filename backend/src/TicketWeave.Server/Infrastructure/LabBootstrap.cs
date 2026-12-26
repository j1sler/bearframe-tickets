using System.Security.Cryptography;
using System.Text;

namespace TicketWeave.Server.Infrastructure;

/// <summary>Generates every lab secret locally. Nothing has a default value.</summary>
public static class LabBootstrap
{
    /// <summary>
    /// Makes what is missing and never replaces a file. The hash of the first administrator's password is written last, after
    /// the password was shown, so its file says that setup came to its end. Without it, setup was interrupted or the file was
    /// lost, which looks the same from here. The next one goes on: a database that was started meanwhile already uses the
    /// passwords that are there. Only the hash is written to disk.
    /// </summary>
    /// <param name="show">Gets the password, and the names of the files that were there already.</param>
    public static string Run(LabFiles files, Action<string, IReadOnlyList<string>>? show = null)
    {
        // Docker puts empty folders in the place of files that are missing, if the server was started before this. They hold nothing.
        foreach (var folder in files.All.Where(Directory.Exists)) Directory.Delete(folder);
        // The files are made in the order owner, app, hash. Any other gap is not from an interruption.
        if (File.Exists(files.AdminHash) || (File.Exists(files.AppPassword) && !File.Exists(files.OwnerPassword)))
        {
            var missing = files.All.Where(f => !File.Exists(f)).Select(Path.GetFileName).ToList();
            throw new InvalidOperationException(missing.Count == 0
                ? $"{files.Directory} already holds lab files. Setup is complete, and nothing was changed. To begin again, follow \"Stop and reset\" in backend/README.md."
                : $"Setup was complete before, but {files.Directory} has no {string.Join(" and no ", missing)} any more. Nothing was changed, because a database may need it. Put it back from a copy. Without a copy, follow \"Stop and reset\" in backend/README.md. That deletes all tickets.");
        }
        var kept = files.All.Where(File.Exists).Select(f => Path.GetFileName(f)!).ToList();

        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(files.Directory);
        else Directory.CreateDirectory(files.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        foreach (var path in new[] { files.OwnerPassword, files.AppPassword }) if (!File.Exists(path)) WriteSecret(path, NewSecret());
        var password = NewSecret(18);
        var hash = Passwords.Hash(password);
        show?.Invoke(password, kept);
        WriteSecret(files.AdminHash, hash);
        return password;
    }

    /// <summary>What setup says about files that were there already. Null: there were none.</summary>
    public static string? Explain(LabFiles files, IReadOnlyList<string> kept)
    {
        if (kept.Count == 0) return null;
        var made = new[] { files.OwnerPassword, files.AppPassword }.Select(f => Path.GetFileName(f)!).Except(kept).ToList();
        return $"Either an earlier setup did not come to its end, or {Path.GetFileName(files.AdminHash)} was lost. These files stay as they are: {string.Join(", ", kept)}."
            + (made.Count == 0 ? "" : $" New: {string.Join(", ", made)}. If this installation was in use before, its database does not know the new password, and the next start fails. Then put the old file back from a copy.");
    }

    /// <summary>Adds the database password of the connector to an existing lab.</summary>
    public static void PrepareDirectory(LabFiles files)
    {
        if (!files.All.All(File.Exists)) throw new InvalidOperationException("Run bootstrap first.");
        if (!File.Exists(files.DirectoryDbPassword)) WriteSecret(files.DirectoryDbPassword, NewSecret());
    }

    public static string NewSecret(int bytes = 32) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The file gets its name only when it is complete, so an interruption leaves no half of one.</summary>
    private static void WriteSecret(string path, string content)
    {
        var draft = path + ".new";
        File.Delete(draft); // From an interrupted setup.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(draft, options))
        {
            stream.Write(new UTF8Encoding(false).GetBytes(content));
            stream.Flush(flushToDisk: true);
        }
        File.Move(draft, path, overwrite: false);
    }
}
