namespace Kura.FileSystem;

public sealed class CompareResult
{
    public List<string> Differences { get; } = [];
    public long Files { get; set; }
    public long Directories { get; set; }
    public long Bytes { get; set; }
    public long Links { get; set; }
    public bool Equal => Differences.Count == 0;
}

/// <summary>
/// Compares two trees entry by entry: names, kinds, sizes, modification times, the attributes that matter
/// (read-only / hidden / system) and link targets. With <c>deep</c>, file contents are compared byte by byte.
/// </summary>
public static class TreeComparer
{
    const FileAttributes Compared = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

    public static CompareResult Compare(string left, string right, bool deep, Action<CompareResult>? progress = null,
                                        CancellationToken ct = default, int maxDifferences = 20)
    {
        var result = new CompareResult();
        left = Fs.Extended(left);
        right = Fs.Extended(right);
        var stack = new Stack<string>();
        stack.Push("");
        long lastReport = 0;
        byte[]? bufA = deep ? new byte[1 << 20] : null, bufB = deep ? new byte[1 << 20] : null;

        bool Diff(string text)
        {
            result.Differences.Add(text);
            return result.Differences.Count >= maxDifferences;
        }

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string rel = stack.Pop();
            Dictionary<string, Item> a, b;
            try
            {
                a = Fs.List(Path.Join(left, rel)).ToDictionary(i => i.Name, StringComparer.Ordinal);
                b = Fs.List(Path.Join(right, rel)).ToDictionary(i => i.Name, StringComparer.Ordinal);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (Diff(Msg.T($"cannot read {rel}: {e.Message}", $"読めません {rel}: {e.Message}"))) return result;
                continue;
            }

            foreach (var (name, x) in a)
            {
                string r = rel.Length == 0 ? name : Path.Join(rel, name);
                if (!b.Remove(name, out var y))
                {
                    if (Diff(Msg.T($"missing in copy: {r}", $"コピー側にない: {r}"))) return result;
                    continue;
                }
                if (x.IsReparse != y.IsReparse || x.IsDirectory != y.IsDirectory)
                {
                    if (Diff(Msg.T($"different kind: {r}", $"種類が違う: {r}"))) return result;
                    continue;
                }
                if (x.IsReparse)
                {
                    result.Links++;
                    var lx = Fs.ReadReparse(Path.Join(left, r));
                    var ly = Fs.ReadReparse(Path.Join(right, r));
                    if (lx.Tag != ly.Tag || !string.Equals(lx.Target, ly.Target, StringComparison.OrdinalIgnoreCase))
                        if (Diff(Msg.T($"different link: {r}", $"リンク先が違う: {r}"))) return result;
                    continue;
                }
                if (x.IsDirectory)
                {
                    result.Directories++;
                    stack.Push(r);
                    continue;
                }

                result.Files++;
                result.Bytes += x.Length;
                if (x.Length != y.Length)
                {
                    if (Diff(Msg.T($"different size: {r} ({x.Length} / {y.Length})", $"サイズが違う: {r} ({x.Length} / {y.Length})"))) return result;
                    continue;
                }
                if (x.LastWriteUtc != y.LastWriteUtc)
                {
                    if (Diff(Msg.T($"different modified time: {r}", $"更新日時が違う: {r}"))) return result;
                    continue;
                }
                if ((x.Attributes & Compared) != (y.Attributes & Compared))
                {
                    if (Diff(Msg.T($"different attributes: {r} ({x.Attributes & Compared} / {y.Attributes & Compared})",
                                   $"属性が違う: {r} ({x.Attributes & Compared} / {y.Attributes & Compared})"))) return result;
                    continue;
                }
                if (deep && !SameContent(Path.Join(left, r), Path.Join(right, r), bufA!, bufB!, ct))
                {
                    if (Diff(Msg.T($"different contents: {r}", $"内容が違う: {r}"))) return result;
                    continue;
                }

                if (progress is not null && result.Files - lastReport >= 2000)
                {
                    lastReport = result.Files;
                    progress(result);
                }
            }

            foreach (var name in b.Keys)
            {
                string r = rel.Length == 0 ? name : Path.Join(rel, name);
                if (Diff(Msg.T($"extra in copy: {r}", $"コピー側にだけある: {r}"))) return result;
            }
        }
        return result;
    }

    static bool SameContent(string a, string b, byte[] bufA, byte[] bufB, CancellationToken ct)
    {
        using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int na = fa.ReadAtLeast(bufA, bufA.Length, throwOnEndOfStream: false);
            int nb = fb.ReadAtLeast(bufB, bufB.Length, throwOnEndOfStream: false);
            if (na != nb || !bufA.AsSpan(0, na).SequenceEqual(bufB.AsSpan(0, nb))) return false;
            if (na == 0) return true;
        }
    }
}
