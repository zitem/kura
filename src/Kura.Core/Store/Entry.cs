using System.Text.Json.Serialization;

namespace Kura.Store;

/// <summary>
/// Where an entry is in its life. Each step is saved before the next one starts, so a crash at any
/// point leaves enough information to either finish the operation or undo it.
/// </summary>
public enum EntryState
{
    // kura in
    InPlanned,   // recorded; nothing touched yet
    InCopying,   // archive folder created; copying home → archive
    InCopied,    // first copy done; home still in place and usable
    InAside,     // home renamed to the ".old" staging name (nothing at the home path)
    InSynced,    // final copy from staging done and verified
    InLinked,    // junction at the home path points to the archive; staging still to delete
    Archived,    // done

    // kura out
    OutPlanned,  // recorded; nothing touched yet
    OutCopying,  // ".new" staging folder created; copying archive → staging
    OutCopied,   // first copy done; junction still in place
    OutAside,    // archive folder renamed to its ".restoring" name (fails while anything has files open in it)
    OutUnlinked, // junction removed
    OutSynced,   // final copy done and verified
    OutPlaced,   // staging renamed to the home path; archive still to delete
    Restored,    // done (entry retired)

    Aborted,     // undone (entry retired)
}

public enum LinkStyle { VolumeGuid, DriveLetter }

public sealed class VolumeRecord
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public uint Serial { get; set; }
    public string FileSystem { get; set; } = "";
    public string LastMountPoint { get; set; } = "";
}

public sealed class Summary
{
    public long Files { get; set; }
    public long Directories { get; set; }
    public long Bytes { get; set; }
    public long Links { get; set; }
}

public sealed class HistoryItem
{
    public DateTimeOffset Time { get; set; }
    public string Event { get; set; } = "";
}

public sealed class Entry
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string Id { get; set; } = "";
    public EntryState State { get; set; }

    /// <summary>The original location; after archiving, a junction lives here.</summary>
    public string HomePath { get; set; } = "";
    public string HomeVolumeName { get; set; } = "";
    /// <summary>File id of the original home folder (kept through the rename to <see cref="OldStagingPath"/>).</summary>
    public string HomeId { get; set; } = "";
    public string OldStagingPath { get; set; } = "";
    public string NewStagingPath { get; set; } = "";
    public string? NewStagingId { get; set; }

    public VolumeRecord ArchiveVolume { get; set; } = new();
    /// <summary>Archive folder relative to the archive volume's root, so a changed drive letter does not matter.</summary>
    public string ArchiveRelativePath { get; set; } = "";
    /// <summary>Where 'kura out' renames the archive folder (relative to the archive volume) before the final copy.</summary>
    public string ArchiveAsideRelativePath { get; set; } = "";
    public string? ArchiveId { get; set; }
    /// <summary>Set once 'kura abort' starts changing things; from then on only 'kura abort' may continue.</summary>
    public bool Aborting { get; set; }

    public LinkStyle LinkStyle { get; set; }
    /// <summary>Exact junction target written at the home path.</summary>
    public string JunctionTarget { get; set; } = "";
    public bool KeepArchive { get; set; }

    public Summary? Summary { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? LastError { get; set; }
    public List<HistoryItem> History { get; set; } = [];

    [JsonIgnore]
    public bool IsArchiving => State is >= EntryState.InPlanned and < EntryState.Archived;

    [JsonIgnore]
    public bool IsRestoring => State is >= EntryState.OutPlanned and < EntryState.Restored;

    [JsonIgnore]
    public string ShortId => Id.Length >= 8 ? Id[..8] : Id;
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true,
                             PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Entry))]
[JsonSerializable(typeof(List<EntryStatus>))]
[JsonSerializable(typeof(EntryStatus))]
public sealed partial class KuraJsonContext : JsonSerializerContext;
