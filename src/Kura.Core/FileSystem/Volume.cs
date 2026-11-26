namespace Kura.FileSystem;

/// <summary>A mounted volume. <see cref="Name"/> is the stable "\\?\Volume{guid}\" path.</summary>
public sealed record VolumeInfo(string Name, string MountPoint, string Label, uint Serial, string FileSystem, uint Flags)
{
    public bool SupportsReparsePoints => (Flags & Win32.FILE_SUPPORTS_REPARSE_POINTS) != 0;

    public bool IsNtfsOrRefs => FileSystem is "NTFS" or "ReFS";

    public string Describe() => string.IsNullOrEmpty(Label) ? $"{MountPoint} {FileSystem}" : $"{MountPoint} \"{Label}\" {FileSystem}";

    /// <summary>The volume that contains <paramref name="path"/> (the path itself need not exist).</summary>
    public static unsafe VolumeInfo Of(string path)
    {
        char* buf = stackalloc char[1024];
        if (!Win32.GetVolumePathName(path, buf, 1024))
            throw new KuraException(Msg.T($"Cannot determine the volume of {path}: {Win32.LastErrorMessage()}",
                                          $"{path} のボリュームを特定できません: {Win32.LastErrorMessage()}"));
        string mountPoint = new(buf);
        if (!Win32.GetVolumeNameForVolumeMountPoint(mountPoint, buf, 1024))
            throw new KuraException(Msg.T($"{path} is not on a local volume (network drives are not supported).",
                                          $"{path} はローカルのボリュームではありません（ネットワークドライブには対応していません）。"));
        string name = new(buf);
        return Read(name, mountPoint) ?? throw new KuraException(Msg.T($"Cannot read volume information of {mountPoint}.",
                                                                       $"{mountPoint} のボリューム情報を読めません。"));
    }

    /// <summary>Reads a volume by its GUID name; null if it is not currently mounted.</summary>
    public static VolumeInfo? FromName(string volumeName)
    {
        string? mount = FindMountPoint(volumeName);
        return Read(volumeName, mount ?? volumeName);
    }

    static unsafe VolumeInfo? Read(string volumeName, string mountPoint)
    {
        char* label = stackalloc char[261];
        char* fs = stackalloc char[261];
        uint serial, maxComponent, flags;
        if (!Win32.GetVolumeInformation(volumeName, label, 261, &serial, &maxComponent, &flags, fs, 261))
            return null;
        return new VolumeInfo(volumeName, mountPoint, new string(label), serial, new string(fs), flags);
    }

    /// <summary>Current mount point of a volume ("F:\" preferred), or null if it has none / is not mounted.</summary>
    public static unsafe string? FindMountPoint(string volumeName)
    {
        uint needed = 0;
        char* buf = stackalloc char[4096];
        if (!Win32.GetVolumePathNamesForVolumeName(volumeName, buf, 4096, &needed)) return null;
        var paths = new List<string>();
        int i = 0;
        while (i < 4096 && buf[i] != '\0')
        {
            string s = new(buf + i);
            paths.Add(s);
            i += s.Length + 1;
        }
        return paths.FirstOrDefault(p => p.Length == 3 && p[1] == ':') ?? paths.FirstOrDefault();
    }

    public static unsafe long FreeBytes(string directory)
    {
        ulong free, total, totalFree;
        if (!Win32.GetDiskFreeSpaceEx(directory, &free, &total, &totalFree))
            throw new KuraException(Msg.T($"Cannot read free space of {directory}.", $"{directory} の空き容量を読めません。"));
        return (long)Math.Min(free, long.MaxValue);
    }
}
