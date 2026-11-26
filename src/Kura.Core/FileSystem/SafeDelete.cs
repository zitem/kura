namespace Kura.FileSystem;

/// <summary>
/// Deletes a directory tree without ever following a link: junctions and symlinks inside it are removed
/// as links, never entered. Read-only files are deleted too (Directory.Delete fails on them part-way,
/// which is exactly what made FreeMove's rollback dangerous).
/// Keeps going after an error and returns every path it could not delete.
/// </summary>
public static class SafeDelete
{
    public static List<string> DeleteTree(string root, Action<long>? progress = null, CancellationToken ct = default)
    {
        root = Fs.Extended(root);
        if (Fs.IsReparse(root))
            throw new InvalidOperationException($"refusing to delete through a link: {Fs.Display(root)}");
        var errors = new List<string>();
        long deleted = 0;
        DeleteDirectory(root, errors, ref deleted, progress, ct);
        return errors.Select(Fs.Display).ToList();
    }

    static void DeleteDirectory(string dir, List<string> errors, ref long deleted, Action<long>? progress, CancellationToken ct)
    {
        List<Item> items;
        try { items = Fs.List(dir).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{dir}: {e.Message}");
            return;
        }

        foreach (var it in items)
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.Join(dir, it.Name);
            try
            {
                if (it.IsDirectory && it.IsReparse)
                {
                    Fs.RemoveEmptyDirectoryOrLink(full); // removes the link itself, not its target
                }
                else if (it.IsDirectory)
                {
                    DeleteDirectory(full, errors, ref deleted, progress, ct);
                }
                else
                {
                    // Clearing attributes on a file symlink could touch its target, so links are deleted as-is.
                    if (!it.IsReparse && (it.Attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(full, it.Attributes & ~FileAttributes.ReadOnly);
                    File.Delete(full);
                    if (++deleted % 2000 == 0) progress?.Invoke(deleted);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{full}: {e.Message}");
            }
        }

        try
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
            Fs.RemoveEmptyDirectoryOrLink(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{dir}: {e.Message}");
        }
    }
}
