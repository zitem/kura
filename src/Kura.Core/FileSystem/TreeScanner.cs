namespace Kura.FileSystem;

public sealed class TreeScan
{
    public long Files { get; set; }
    public long Directories { get; set; }
    public long Bytes { get; set; }
    public long FileSymlinks { get; set; }
    public long DirectorySymlinks { get; set; }
    public long Junctions { get; set; }
    public long ReadOnlyFiles { get; set; }
    public long SparseFiles { get; set; }

    /// <summary>Problems that make the tree unsafe to move (the operation is refused).</summary>
    public List<string> Blockers { get; } = [];
    public List<string> Warnings { get; } = [];

    public long Symlinks => FileSymlinks + DirectorySymlinks;
}

/// <summary>Walks a tree without following links and reports what a move would have to deal with.</summary>
public static class TreeScanner
{
    const int MaxSamples = 10;

    public static TreeScan Scan(string root, Action<TreeScan>? progress = null, CancellationToken ct = default)
    {
        var scan = new TreeScan();
        int cloud = 0, encrypted = 0, otherReparse = 0, unreadable = 0;
        var stack = new Stack<string>();
        stack.Push(Fs.Extended(root));
        long lastReport = 0;

        void Sample(ref int counter, string text, List<string> into)
        {
            counter++;
            if (counter <= MaxSamples) into.Add(text);
        }

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            List<Item> items;
            try { items = Fs.List(dir).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Sample(ref unreadable, Msg.T($"cannot read {Fs.Display(dir)}: {e.Message}", $"読めません {Fs.Display(dir)}: {e.Message}"), scan.Blockers);
                continue;
            }

            foreach (var it in items)
            {
                string full = Path.Join(dir, it.Name);
                if ((it.Attributes & (Fs.RecallOnOpen | Fs.RecallOnDataAccess | FileAttributes.Offline)) != 0)
                {
                    Sample(ref cloud, Msg.T($"cloud/offline file (contents not on this disk): {Fs.Display(full)}",
                                            $"クラウド/オフラインのファイル（中身がこのディスクにない）: {Fs.Display(full)}"), scan.Blockers);
                    continue;
                }
                if ((it.Attributes & FileAttributes.Encrypted) != 0)
                {
                    Sample(ref encrypted, Msg.T($"EFS-encrypted: {Fs.Display(full)}", $"EFS 暗号化ファイル: {Fs.Display(full)}"), scan.Blockers);
                    continue;
                }

                if (it.IsReparse)
                {
                    ReparseKind kind;
                    try { kind = Fs.Classify(Fs.GetReparseTag(full)); }
                    catch (IOException e)
                    {
                        Sample(ref unreadable, Msg.T($"cannot read link {Fs.Display(full)}: {e.Message}", $"リンクを読めません {Fs.Display(full)}: {e.Message}"), scan.Blockers);
                        continue;
                    }
                    switch (kind)
                    {
                        case ReparseKind.Junction: scan.Junctions++; continue;
                        case ReparseKind.Symlink:
                            if (it.IsDirectory) scan.DirectorySymlinks++; else scan.FileSymlinks++;
                            continue;
                        case ReparseKind.Dedup: break; // a normal file for readers; copied as data
                        case ReparseKind.Cloud:
                            Sample(ref cloud, Msg.T($"cloud file: {Fs.Display(full)}", $"クラウドのファイル: {Fs.Display(full)}"), scan.Blockers);
                            continue;
                        default:
                            Sample(ref otherReparse, Msg.T($"unsupported reparse point: {Fs.Display(full)}", $"対応していない再解析ポイント: {Fs.Display(full)}"), scan.Blockers);
                            continue;
                    }
                }

                if (it.IsDirectory)
                {
                    scan.Directories++;
                    stack.Push(full);
                    continue;
                }

                scan.Files++;
                scan.Bytes += it.Length;
                if ((it.Attributes & FileAttributes.ReadOnly) != 0) scan.ReadOnlyFiles++;
                if ((it.Attributes & FileAttributes.SparseFile) != 0) scan.SparseFiles++;
            }

            if (progress is not null && scan.Files - lastReport >= 5000)
            {
                lastReport = scan.Files;
                progress(scan);
            }
        }

        void More(int count, List<string> into)
        {
            if (count > MaxSamples)
                into.Add(Msg.T($"... and {count - MaxSamples} more", $"…ほか {count - MaxSamples} 件"));
        }
        More(cloud, scan.Blockers);
        More(encrypted, scan.Blockers);
        More(otherReparse, scan.Blockers);
        More(unreadable, scan.Blockers);
        if (scan.SparseFiles > 0)
            scan.Warnings.Add(Msg.T($"{scan.SparseFiles} sparse file(s) will be copied at full size.",
                                    $"スパースファイル {scan.SparseFiles} 個は実サイズに展開されてコピーされます。"));
        return scan;
    }
}
