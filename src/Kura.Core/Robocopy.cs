using System.Diagnostics;
using System.Text;
using Kura.FileSystem;

namespace Kura;

public readonly record struct RobocopyResult(int ExitCode, long FilesCopied, long BytesCopied, string LogPath)
{
    /// <summary>Robocopy exit codes are bit flags; 8 (some copies failed) and 16 (fatal) mean failure.</summary>
    public bool Succeeded => ExitCode is >= 0 and < 8;
}

/// <summary>Uses the inbox robocopy.exe as the copy engine — but never lets it delete anything.</summary>
public static class Robocopy
{
    /// <summary>
    /// Makes <paramref name="destination"/> an exact copy of <paramref name="source"/>: data, attributes and
    /// timestamps of files and folders; links are copied as links, never followed.
    ///
    /// robocopy's own purge (/MIR, /PURGE) deletes *through* junctions and directory symlinks it finds in the
    /// destination, i.e. it can empty folders that live elsewhere. So kura prunes the destination itself first
    /// (removing every link and everything the source no longer has, without ever following a link) and then
    /// runs robocopy in copy-only mode (/E).
    /// </summary>
    public static RobocopyResult Sync(string source, string destination, string logPath, bool unbuffered,
                                      Action<long, long>? progress = null, CancellationToken ct = default)
    {
        Prune(source, destination, ct);

        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        string rawLog = RawLogPath(logPath);
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "Robocopy.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Console output is in the OEM code page even with /UNICODE (names outside it become '?'), so
            // stdout is only read for the ASCII size column. The log keeps every name; see RawLogPath.
            StandardOutputEncoding = Encoding.Latin1,
            StandardErrorEncoding = Encoding.Latin1,
        };
        foreach (string arg in Arguments(source, destination, rawLog, unbuffered)) psi.ArgumentList.Add(arg);

        try
        {
            // Created before robocopy starts and disposed only after it has exited: if kura dies in between
            // (crash, killed, console window closed), Windows closes the job handle and robocopy dies with it.
            using var job = new KillOnCloseJob();
            using var process = Process.Start(psi) ?? throw new KuraException("robocopy could not be started.");
            try { job.Add(process); }
            catch
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
            using var reg = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();

            long files = 0, bytes = 0;
            while (process.StandardOutput.ReadLine() is { } line)
            {
                if (TryParseFileLine(line, out long size))
                {
                    files++;
                    bytes += size;
                    progress?.Invoke(files, bytes);
                }
            }
            process.WaitForExit();
            ct.ThrowIfCancellationRequested();
            return new RobocopyResult(process.ExitCode, files, bytes, logPath);
        }
        finally { ConvertLog(rawLog, logPath); }
    }

    /// <summary>
    /// Where robocopy writes its own log. Only /UNILOG (overwrite) produces real UTF-16; /UNILOG+ (append) and
    /// /LOG write the OEM code page, which loses names outside it (Korean or emoji on a Chinese system, say).
    /// The UTF-16 file is turned into the UTF-8 log at <paramref name="logPath"/> when robocopy is done.
    /// </summary>
    internal static string RawLogPath(string logPath) => logPath + ".utf16";

    /// <summary>Appends the UTF-16 log to the UTF-8 one and deletes it; on failure the UTF-16 file is kept.</summary>
    internal static void ConvertLog(string rawLog, string logPath)
    {
        try
        {
            if (!File.Exists(rawLog)) return;
            using (var reader = new StreamReader(rawLog, Encoding.Unicode, detectEncodingFromByteOrderMarks: true))
            using (var writer = new StreamWriter(logPath, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                char[] buffer = new char[64 * 1024];
                int n;
                while ((n = reader.Read(buffer, 0, buffer.Length)) > 0) writer.Write(buffer, 0, n);
            }
            File.Delete(rawLog);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static IEnumerable<string> Arguments(string source, string destination, string logPath, bool unbuffered)
    {
        string[] args =
        [
            source, destination,
            "/E",              // all subfolders, including empty ones; copy only — kura does the pruning
            "/COPY:DAT",       // file data, attributes, timestamps
            "/DCOPY:DAT",      // folder data, attributes, timestamps
            "/SL", "/SJ",      // copy symlinks and junctions as links instead of following them
            "/IT",             // also re-copy files whose attributes changed
            "/R:2", "/W:5",    // a couple of retries instead of the default million
            "/BYTES", "/NC", "/NDL", "/NP", "/FP",
            "/TEE", $"/UNILOG:{logPath}", // not /UNILOG+: see RawLogPath
        ];
        // Unbuffered writes reach the disk before robocopy reports the file done (used for the final pass,
        // right before the other copy may be deleted).
        return unbuffered ? [.. args, "/J"] : args;
    }

    /// <summary>
    /// Removes from <paramref name="destination"/> every link (as a link), and every file or folder that the
    /// source does not have or has as a different kind. Never follows a link. Folders present on both sides
    /// are pruned recursively; files present on both sides are left for robocopy to update.
    /// </summary>
    internal static void Prune(string source, string destination, CancellationToken ct = default)
    {
        source = Fs.Extended(source);
        destination = Fs.Extended(destination);
        if (Fs.IsReparse(destination))
            throw new InvalidOperationException($"refusing to sync into a link: {destination}");
        var errors = new List<string>();
        PruneDirectory(source, destination, errors, ct);
        if (errors.Count > 0)
            throw new IOException(Msg.T("Could not remove outdated entries from the copy:", "コピー側の古い項目を削除できませんでした:") +
                                  "\n  " + string.Join("\n  ", errors.Take(10).Select(Fs.Display)));
    }

    static void PruneDirectory(string source, string destination, List<string> errors, CancellationToken ct)
    {
        var src = Fs.List(source).ToDictionary(i => i.Name, StringComparer.Ordinal);
        foreach (var d in Fs.List(destination).ToList())
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.Join(destination, d.Name);
            try
            {
                if (d.IsReparse)
                {
                    // Links are cheap to recreate; removing them all means robocopy never meets one in the destination.
                    if (d.IsDirectory) Fs.RemoveEmptyDirectoryOrLink(full);
                    else File.Delete(full);
                    continue;
                }
                bool keep = src.TryGetValue(d.Name, out var s) && !s.IsReparse && s.IsDirectory == d.IsDirectory;
                if (!keep)
                {
                    if (d.IsDirectory) errors.AddRange(SafeDelete.DeleteTree(full, null, ct));
                    else
                    {
                        if ((d.Attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, d.Attributes & ~FileAttributes.ReadOnly);
                        File.Delete(full);
                    }
                    continue;
                }
                if (d.IsDirectory) PruneDirectory(Path.Join(source, d.Name), full, errors, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{full}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// With /BYTES /NC /NDL /NP /FP a copied file is "\t  \t\t   &lt;size&gt;\t&lt;path&gt;".
    /// Only the size column is used: it is ASCII digits regardless of code page or display language.
    /// </summary>
    internal static bool TryParseFileLine(string line, out long size)
    {
        size = 0;
        string[] parts = line.Split('\t');
        if (parts.Length < 3 || parts[^1].Length == 0) return false;
        string field = parts[^2].Trim();
        return field.Length > 0 && field.All(char.IsAsciiDigit) && long.TryParse(field, out size);
    }
}
