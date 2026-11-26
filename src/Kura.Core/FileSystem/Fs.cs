using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Text;

namespace Kura.FileSystem;

/// <summary>One directory entry as returned by FindFirstFile, without following links.</summary>
internal readonly record struct Item(string Name, FileAttributes Attributes, long Length, DateTime LastWriteUtc, bool IsDirectory)
{
    public bool IsReparse => (Attributes & FileAttributes.ReparsePoint) != 0;
}

public enum ReparseKind { None, Junction, Symlink, Dedup, Cloud, Other }

internal readonly record struct ReparseInfo(uint Tag, string? Target)
{
    public ReparseKind Kind => Fs.Classify(Tag);
}

internal static unsafe class Fs
{
    internal const uint TAG_MOUNT_POINT = 0xA0000003;
    internal const uint TAG_SYMLINK = 0xA000000C;
    internal const uint TAG_DEDUP = 0x80000013;

    // Not in the FileAttributes enum: set on cloud placeholders whose data is not local.
    internal const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    internal const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    static readonly EnumerationOptions ListOptions = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Win32,
    };

    /// <summary>Lists the direct children of a directory. Never follows links.</summary>
    internal static IEnumerable<Item> List(string dir) =>
        new FileSystemEnumerable<Item>(dir,
            (ref FileSystemEntry e) => new Item(e.FileName.ToString(), e.Attributes, e.Length, e.LastWriteTimeUtc.UtcDateTime, e.IsDirectory),
            ListOptions);

    /// <summary>Full path without trailing separator (except for a bare root).</summary>
    internal static string Normalize(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }

    internal static bool IsSameOrUnder(string path, string ancestor)
    {
        path = Normalize(path);
        ancestor = Normalize(ancestor);
        if (path.Equals(ancestor, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = ancestor.EndsWith('\\') ? ancestor : ancestor + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsVolumeRoot(string path)
    {
        string n = Normalize(path);
        return string.Equals(n, Path.GetPathRoot(n), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Win32 "\\?\" path form: bypasses MAX_PATH and, just as important, path normalization, so names
    /// ending in "." or " " are reached as themselves instead of as their trimmed twin.
    /// Every walk over a tree starts from an extended root so that all child paths inherit it.
    /// </summary>
    internal static string Extended(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        // GetFullPath would trim trailing dots and spaces, so an already absolute path is only prefixed.
        return @"\\?\" + (Path.IsPathFullyQualified(path) ? path.Replace('/', '\\') : Path.GetFullPath(path));
    }

    /// <summary>Path for messages: drops the "\\?\" prefix of drive-letter paths.</summary>
    internal static string Display(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length > 6 && path[5] == ':' ? path[4..] : path;

    /// <summary>
    /// Makes everything already written to the volume durable before the other copy is deleted.
    /// As administrator the whole volume is flushed. Otherwise a small file is written through and flushed:
    /// on NTFS that commits the log (every earlier metadata change) and flushes the disk's write cache;
    /// file data from the final pass was written unbuffered (robocopy /J), earlier data long since by the lazy writer.
    /// </summary>
    internal static void FlushVolume(VolumeInfo volume, string writableDirOnVolume)
    {
        if (Environment.IsPrivilegedProcess)
        {
            using var h = Win32.CreateFile(volume.Name.TrimEnd('\\'), Win32.GENERIC_READ | Win32.GENERIC_WRITE, 0x3, 0, Win32.OPEN_EXISTING, 0, 0);
            if (!h.IsInvalid && Win32.FlushFileBuffers(h)) return;
        }
        string marker = Path.Join(writableDirOnVolume, $".kura-flush-{Guid.NewGuid():N}.tmp");
        using (var fs = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
        {
            fs.WriteByte(0);
            fs.Flush(flushToDisk: true);
        }
        File.Delete(marker);
    }

    internal static bool Exists(string path) => Directory.Exists(path) || File.Exists(path) || IsReparse(path);

    internal static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool IsEmptyDirectory(string path) =>
        Directory.Exists(path) && !IsReparse(path) && !List(path).Any();

    /// <summary>Creates a directory, failing if anything already exists at the path.</summary>
    internal static void CreateDirectoryExclusive(string path)
    {
        if (!Win32.CreateDirectory(Extended(path), 0))
            throw new IOException($"{path}: {Win32.LastErrorMessage()}");
    }

    internal static void RemoveEmptyDirectoryOrLink(string path)
    {
        if (!Win32.RemoveDirectory(Extended(path)))
            throw new IOException($"{path}: {Win32.LastErrorMessage()}");
    }

    /// <summary>
    /// Stable identity of a file or directory (volume serial + 128-bit file id). It survives renames on
    /// the same volume, so it tells "the folder kura created" apart from anything else at the same path.
    /// </summary>
    internal static string? FileId(string path, bool followLinks = false)
    {
        uint flags = Win32.FILE_FLAG_BACKUP_SEMANTICS | (followLinks ? 0 : Win32.FILE_FLAG_OPEN_REPARSE_POINT);
        using var h = Win32.CreateFile(Extended(path), Win32.FILE_READ_ATTRIBUTES, Win32.FILE_SHARE_ALL, 0, Win32.OPEN_EXISTING, flags, 0);
        if (h.IsInvalid) return null;
        byte* buf = stackalloc byte[24];
        if (!Win32.GetFileInformationByHandleEx(h, Win32.FileIdInfo, buf, 24)) return null;
        ulong serial = *(ulong*)buf;
        return $"{serial:x16}-{Convert.ToHexString(new ReadOnlySpan<byte>(buf + 8, 16))}";
    }

    internal static uint GetReparseTag(string path)
    {
        using var h = Win32.CreateFile(Extended(path), Win32.FILE_READ_ATTRIBUTES, Win32.FILE_SHARE_ALL, 0, Win32.OPEN_EXISTING,
            Win32.FILE_FLAG_BACKUP_SEMANTICS | Win32.FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (h.IsInvalid) throw new IOException($"{path}: {Win32.LastErrorMessage()}");
        uint* info = stackalloc uint[2]; // FILE_ATTRIBUTE_TAG_INFO { FileAttributes, ReparseTag }
        if (!Win32.GetFileInformationByHandleEx(h, Win32.FileAttributeTagInfo, info, 8))
            throw new IOException($"{path}: {Win32.LastErrorMessage()}");
        return (info[0] & (uint)FileAttributes.ReparsePoint) != 0 ? info[1] : 0;
    }

    internal static ReparseKind Classify(uint tag) => tag switch
    {
        0 => ReparseKind.None,
        TAG_MOUNT_POINT => ReparseKind.Junction,
        TAG_SYMLINK => ReparseKind.Symlink,
        TAG_DEDUP => ReparseKind.Dedup,
        _ when (tag & 0xFFFF0FFF) == 0x9000001A => ReparseKind.Cloud, // IO_REPARSE_TAG_CLOUD_*
        _ => ReparseKind.Other,
    };

    /// <summary>Reads a reparse point. Target is the substitute name for junctions and symlinks.</summary>
    internal static ReparseInfo ReadReparse(string path)
    {
        using var h = Win32.CreateFile(Extended(path), 0, Win32.FILE_SHARE_ALL, 0, Win32.OPEN_EXISTING,
            Win32.FILE_FLAG_BACKUP_SEMANTICS | Win32.FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (h.IsInvalid) throw new IOException($"{path}: {Win32.LastErrorMessage()}");
        const int size = 16 * 1024;
        byte[] buf = new byte[size];
        uint returned;
        fixed (byte* p = buf)
        {
            if (!Win32.DeviceIoControl(h, Win32.FSCTL_GET_REPARSE_POINT, null, 0, p, size, &returned, 0))
                throw new IOException($"{path}: {Win32.LastErrorMessage()}");
        }
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        int pathBufferStart = tag switch { TAG_MOUNT_POINT => 16, TAG_SYMLINK => 20, _ => -1 };
        if (pathBufferStart < 0) return new ReparseInfo(tag, null);
        int substOffset = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(8));
        int substLength = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(10));
        string subst = Encoding.Unicode.GetString(buf, pathBufferStart + substOffset, substLength);
        return new ReparseInfo(tag, subst);
    }

    /// <summary>"\??\F:\x" → "F:\x", "\??\Volume{..}\x" → "\\?\Volume{..}\x"; relative symlink targets unchanged.</summary>
    internal static string DisplayTarget(string substitute)
    {
        if (!substitute.StartsWith(@"\??\", StringComparison.Ordinal)) return substitute;
        string rest = substitute[4..];
        return rest.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase) ? @"\\?\" + rest : rest;
    }

    /// <summary>
    /// Creates a directory junction at <paramref name="link"/> pointing to <paramref name="target"/>
    /// ("F:\x" or "\\?\Volume{guid}\x"). Junctions need no admin rights and only point at local volumes.
    /// </summary>
    internal static void CreateJunction(string link, string target)
    {
        string core = target.StartsWith(@"\\?\", StringComparison.Ordinal) ? target[4..] : target;
        string subst = @"\??\" + core.TrimEnd('\\');
        string print = target.TrimEnd('\\');
        int substBytes = subst.Length * 2, printBytes = print.Length * 2;
        int dataLength = 8 + substBytes + 2 + printBytes + 2;
        byte[] buf = new byte[8 + dataLength];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), TAG_MOUNT_POINT);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), (ushort)dataLength);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10), (ushort)substBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12), (ushort)(substBytes + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14), (ushort)printBytes);
        Encoding.Unicode.GetBytes(subst, buf.AsSpan(16));
        Encoding.Unicode.GetBytes(print, buf.AsSpan(16 + substBytes + 2));

        CreateDirectoryExclusive(link);
        try
        {
            using var h = Win32.CreateFile(Extended(link), Win32.GENERIC_WRITE, 0, 0, Win32.OPEN_EXISTING,
                Win32.FILE_FLAG_BACKUP_SEMANTICS | Win32.FILE_FLAG_OPEN_REPARSE_POINT, 0);
            if (h.IsInvalid) throw new IOException($"{link}: {Win32.LastErrorMessage()}");
            uint returned;
            fixed (byte* p = buf)
            {
                if (!Win32.DeviceIoControl(h, Win32.FSCTL_SET_REPARSE_POINT, p, (uint)buf.Length, null, 0, &returned, 0))
                    throw new IOException($"{link}: {Win32.LastErrorMessage()}");
            }
        }
        catch
        {
            Win32.RemoveDirectory(Extended(link));
            throw;
        }
    }

    /// <summary>True if <paramref name="path"/> is a junction whose target is exactly <paramref name="expectedTarget"/>.</summary>
    internal static bool IsJunctionTo(string path, string expectedTarget)
    {
        if (!IsReparse(path)) return false;
        try
        {
            var info = ReadReparse(path);
            return info.Tag == TAG_MOUNT_POINT && info.Target is not null &&
                   DisplayTarget(info.Target).TrimEnd('\\').Equals(expectedTarget.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }
}
