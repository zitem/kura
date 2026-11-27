using Kura.FileSystem;
using Kura.Store;

namespace Kura;

// ============================================================================ drive letters
//
// Volumes are recorded by id ("\\?\Volume{guid}\"), paths relative to them. The archive path is always computed
// from that. The folder's path is what people type, so it is kept as a full path and brought up to date here:
// when the folder's volume now has another drive letter (or mount point), the path follows it.

public sealed partial class KuraEngine
{
    /// <summary>
    /// Active entries with their paths brought up to date. <paramref name="save"/> writes the changes back;
    /// only a caller holding the lock may do that, or it could overwrite a running operation's newer state.
    /// </summary>
    List<Entry> Entries(bool save)
    {
        var entries = _store.LoadActive();
        foreach (var e in entries) Follow(e, save);
        return entries;
    }

    Entry? FindByHome(string home) =>
        Entries(save: true).FirstOrDefault(e => e.HomePath.Equals(home, StringComparison.OrdinalIgnoreCase));

    /// <summary>For ls/check: saves what changed only if no other kura operation is running.</summary>
    List<Entry> EntriesForReading()
    {
        using var held = _store.TryAcquireLock();
        return Entries(save: held is not null);
    }

    void Follow(Entry e, bool save)
    {
        var events = new List<string>();

        if (!string.IsNullOrEmpty(e.HomeVolumeName) && VolumeInfo.FindMountPoint(e.HomeVolumeName) is { } mount)
        {
            // The folder's parent is a real folder on the folder's volume (the folder itself is a junction to another).
            var here = Path.GetDirectoryName(e.HomePath) is { } parent ? TryVolumeOf(parent) : null;
            if (here is not null && here.Name == e.HomeVolumeName)
            {
                if (e.HomeRelativePath is null)
                {
                    e.HomeRelativePath = Path.GetRelativePath(here.MountPoint, e.HomePath);
                    events.Add("recorded the folder's path within its volume");
                }
            }
            else if ((e.HomeRelativePath ?? RelativeToDriveRoot(e.HomePath)) is { } relative)
            {
                string old = e.HomePath, current = Path.Join(mount, relative);
                e.HomeRelativePath = relative;
                if (!current.Equals(old, StringComparison.OrdinalIgnoreCase))
                {
                    e.HomePath = current;
                    e.OldStagingPath = Rebase(e.OldStagingPath, old, current);
                    e.NewStagingPath = Rebase(e.NewStagingPath, old, current);
                    events.Add($"folder's volume now at {mount}: {old} -> {current}");
                }
            }
        }

        if (VolumeInfo.FindMountPoint(e.ArchiveVolume.Name) is { } archiveMount &&
            !archiveMount.Equals(e.ArchiveVolume.LastMountPoint, StringComparison.OrdinalIgnoreCase))
        {
            e.ArchiveVolume.LastMountPoint = archiveMount;
            events.Add($"archive volume now at {archiveMount}");
        }
        if (e.NewArchiveVolume is { } moving && VolumeInfo.FindMountPoint(moving.Name) is { } movingMount &&
            !movingMount.Equals(moving.LastMountPoint, StringComparison.OrdinalIgnoreCase))
        {
            moving.LastMountPoint = movingMount;
            events.Add($"new archive volume now at {movingMount}");
        }

        if (save && events.Count > 0) _store.Save(e, string.Join("; ", events));
    }

    /// <summary>
    /// For records written before kura kept <see cref="Entry.HomeRelativePath"/>: a path recorded under a drive
    /// letter sat directly on that drive. (A volume mounted in a folder has no letter that could change.)
    /// </summary>
    static string? RelativeToDriveRoot(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' ? path[3..] : null;

    static string Rebase(string path, string oldPrefix, string newPrefix) =>
        path.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase) ? newPrefix + path[oldPrefix.Length..] : path;

    static VolumeInfo? TryVolumeOf(string path)
    {
        try { return VolumeInfo.Of(path); }
        catch (KuraException) { return null; } // the drive letter is gone, or it is not a local volume
    }
}
