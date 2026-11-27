using System.Text.Json;
using Kura.FileSystem;

namespace Kura.Store;

/// <summary>Health of one entry as reported by <c>kura ls</c> / <c>kura check</c>.</summary>
public sealed class EntryStatus
{
    public string Id { get; set; } = "";
    public EntryState State { get; set; }
    public string HomePath { get; set; } = "";
    public string? ArchivePath { get; set; }
    public string ArchiveVolumeLabel { get; set; } = "";
    public bool ArchiveOnline { get; set; }
    public bool Healthy { get; set; }
    public Summary? Summary { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<string> Problems { get; set; } = [];
}

/// <summary>
/// Saves entries as JSON under %LOCALAPPDATA%\kura (or KURA_HOME). A copy of each entry is also kept in
/// "\.kura" on the archive volume, so an archive drive describes its own contents.
/// </summary>
public sealed class EntryStore
{
    public string Root { get; }
    public string EntriesDir => Path.Join(Root, "entries");
    public string HistoryDir => Path.Join(Root, "history");
    public string LogsDir => Path.Join(Root, "logs");
    public bool MirrorToArchiveVolume { get; init; } = true;

    /// <summary>Set when the copy on the archive volume could not be written (not fatal).</summary>
    public string? MirrorError { get; private set; }

    public EntryStore(string root)
    {
        Root = root;
        Directory.CreateDirectory(EntriesDir);
    }

    public static string DefaultRoot()
    {
        string? env = Environment.GetEnvironmentVariable("KURA_HOME");
        return !string.IsNullOrWhiteSpace(env)
            ? Path.GetFullPath(env)
            : Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kura");
    }

    public IDisposable AcquireLock()
    {
        try
        {
            return new FileStream(Path.Join(Root, "kura.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new KuraException(Msg.T("Another kura operation is running. Wait for it to finish.",
                                          "別の kura の処理が実行中です。終わるまで待ってください。"));
        }
    }

    /// <summary>The lock, or null while another kura operation holds it.</summary>
    public IDisposable? TryAcquireLock()
    {
        try
        {
            return new FileStream(Path.Join(Root, "kura.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public List<Entry> LoadActive()
    {
        var list = new List<Entry>();
        foreach (string file in Directory.EnumerateFiles(EntriesDir, "*.json"))
        {
            var entry = Load(file);
            if (entry is not null) list.Add(entry);
        }
        return list.OrderBy(e => e.CreatedAt).ToList();
    }

    public Entry? FindByHome(string homePath) =>
        LoadActive().FirstOrDefault(e => e.HomePath.Equals(homePath, StringComparison.OrdinalIgnoreCase));

    static Entry? Load(string file)
    {
        using var stream = File.OpenRead(file);
        var entry = JsonSerializer.Deserialize(stream, KuraJsonContext.Default.Entry);
        if (entry is not null && entry.SchemaVersion > Entry.CurrentSchemaVersion)
            throw new KuraException(Msg.T($"{file} was written by a newer kura. Please update kura.",
                                          $"{file} は新しいバージョンの kura で作られています。kura を更新してください。"));
        return entry;
    }

    public void Save(Entry entry, string? @event = null)
    {
        entry.UpdatedAt = DateTimeOffset.Now;
        entry.History.Add(new HistoryItem { Time = entry.UpdatedAt, Event = @event ?? entry.State.ToString() });
        string path = Path.Join(EntriesDir, entry.Id + ".json");
        WriteAtomic(path, entry);
        Mirror(entry, "entries");
    }

    /// <summary>Moves a finished or aborted entry out of the active list.</summary>
    public void Retire(Entry entry)
    {
        Directory.CreateDirectory(HistoryDir);
        string from = Path.Join(EntriesDir, entry.Id + ".json");
        string to = Path.Join(HistoryDir, $"{entry.Id}-{DateTimeOffset.Now:yyyyMMddHHmmss}.json");
        WriteAtomic(to, entry);
        Retry(() => File.Delete(from));
        Mirror(entry, "history");
        TryDeleteMirror(entry, "entries");
    }

    static void WriteAtomic(string path, Entry entry)
    {
        string tmp = path + ".tmp";
        Retry(() =>
        {
            using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(fs, entry, KuraJsonContext.Default.Entry);
            fs.Flush(flushToDisk: true);
        });
        Retry(() => File.Move(tmp, path, overwrite: true));
    }

    /// <summary>
    /// Virus scanners and indexers open freshly written files for a moment, and replacing or deleting such a
    /// file fails with a sharing violation meanwhile. A record write must not stop an operation for that, so it
    /// is retried for a few seconds.
    /// </summary>
    static void Retry(Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (attempt < 10 &&
                                      e is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(Math.Min(50 << (attempt - 1), 1000)); // 50 ms … 1 s, about 5 s in all
            }
        }
    }

    /// <summary>Removes the copy of the record from a volume that no longer holds the archive (after 'kura mv').</summary>
    public void ForgetMirror(Entry entry, string volumeName) => TryDeleteMirror(entry, "entries", volumeName);

    string? MirrorDir(Entry entry, string kind, string? volumeName = null)
    {
        volumeName ??= entry.ArchiveVolume.Name;
        if (!MirrorToArchiveVolume || string.IsNullOrEmpty(volumeName)) return null;
        string? mount = VolumeInfo.FindMountPoint(volumeName);
        return mount is null ? null : Path.Join(mount, ".kura", kind);
    }

    void Mirror(Entry entry, string kind)
    {
        try
        {
            string? dir = MirrorDir(entry, kind);
            if (dir is null) return;
            var parent = Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            parent.Attributes |= FileAttributes.Hidden;
            Directory.CreateDirectory(dir);
            WriteAtomic(Path.Join(dir, entry.Id + ".json"), entry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MirrorError = e.Message;
        }
    }

    void TryDeleteMirror(Entry entry, string kind, string? volumeName = null)
    {
        try
        {
            string? dir = MirrorDir(entry, kind, volumeName);
            if (dir is not null) File.Delete(Path.Join(dir, entry.Id + ".json"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MirrorError = e.Message;
        }
    }
}
