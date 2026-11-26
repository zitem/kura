using System.Security.Cryptography;
using Kura.FileSystem;
using Kura.Store;

namespace Kura.Tests;

public sealed class SimulatedCrash(string point) : Exception($"simulated crash at {point}");

public sealed class TestUi : IKuraUi
{
    public List<string> Lines { get; } = [];
    public bool Answer { get; set; } = true;
    public void Info(string message) => Lines.Add(message);
    public void Warn(string message) => Lines.Add("warn: " + message);
    public void Step(string message) => Lines.Add("step: " + message);
    public void Progress(string label, long bytes, long totalBytes, long files, long totalFiles) { }
    public void EndProgress() { }
    public bool Confirm(string question) => Answer;
}

/// <summary>A sandbox with a "home" folder to archive, an archive parent folder and a private kura store.</summary>
public sealed class Sandbox : IDisposable
{
    public string Root { get; }
    public string Home { get; }
    public string ArchiveParent { get; }
    public string Archive => Path.Join(ArchiveParent, "data");
    public EntryStore Store { get; }
    public TestUi Ui { get; } = new();

    public Sandbox()
    {
        Root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        Home = Path.Join(Root, "home", "data");
        ArchiveParent = Path.Join(Root, "archive");
        Directory.CreateDirectory(Path.GetDirectoryName(Home)!);
        Directory.CreateDirectory(ArchiveParent);
        Store = new EntryStore(Path.Join(Root, "store")) { MirrorToArchiveVolume = false };
    }

    /// <param name="copyMoves">'kura mv' of the archive copies, as between volumes (everything here is on one volume).</param>
    public KuraEngine Engine(Action<string>? fault = null, bool keep = false, bool deep = false, bool copyMoves = false) =>
        new(Store, Ui, new KuraOptions
        {
            Yes = true, AllowSameVolume = true, Fault = fault, KeepArchive = keep, Deep = deep, CopyWithinVolume = copyMoves,
        });

    /// <summary>Creates (if needed) and returns a folder directly under the sandbox root.</summary>
    public string Dir(string name) => Directory.CreateDirectory(Path.Join(Root, name)).FullName;

    public static Action<string> CrashAt(string point) => p => { if (p == point) throw new SimulatedCrash(p); };

    /// <summary>Files of several kinds: read-only (like .git objects), hidden, empty folders, Unicode names, a junction.</summary>
    public void BuildTree()
    {
        Directory.CreateDirectory(Home);
        File.WriteAllText(Path.Join(Home, "readme.txt"), "hello");
        Directory.CreateDirectory(Path.Join(Home, "src", "deep", "deeper"));
        File.WriteAllText(Path.Join(Home, "src", "main.c"), "int main(){return 0;}");
        File.WriteAllBytes(Path.Join(Home, "src", "deep", "blob.bin"), RandomNumberGenerator.GetBytes(1 << 20));
        File.WriteAllText(Path.Join(Home, "src", "deep", "deeper", "日本語 ファイル😀.txt"), "ユニコード");
        Directory.CreateDirectory(Path.Join(Home, "empty"));

        string objects = Path.Join(Home, ".git", "objects", "ab");
        Directory.CreateDirectory(objects);
        for (int i = 0; i < 5; i++)
        {
            string f = Path.Join(objects, $"obj{i}");
            File.WriteAllText(f, $"object {i}");
            File.SetAttributes(f, FileAttributes.ReadOnly);
        }
        string hidden = Path.Join(Home, "hidden.cfg");
        File.WriteAllText(hidden, "secret");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        File.SetLastWriteTimeUtc(Path.Join(Home, "readme.txt"), new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));

        Directory.CreateDirectory(Path.Join(Home, "links"));
        Fs.CreateJunction(Path.Join(Home, "links", "to-src"), Path.Join(Home, "src"));
    }

    /// <summary>Everything that must survive a round trip, keyed by relative path. Links are not followed.</summary>
    public static SortedDictionary<string, string> Snapshot(string root)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        root = Fs.Extended(root);
        var stack = new Stack<string>();
        stack.Push("");
        const FileAttributes mask = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
        while (stack.Count > 0)
        {
            string rel = stack.Pop();
            foreach (var it in Fs.List(Path.Join(root, rel)))
            {
                string r = rel.Length == 0 ? it.Name : Path.Join(rel, it.Name);
                string full = Path.Join(root, r);
                if (it.IsReparse)
                {
                    var info = Fs.ReadReparse(full);
                    map[r] = $"L {info.Tag:X} {info.Target}";
                }
                else if (it.IsDirectory)
                {
                    map[r] = $"D {it.Attributes & mask}";
                    stack.Push(r);
                }
                else
                {
                    map[r] = $"F {it.Length} {it.LastWriteUtc.Ticks} {it.Attributes & mask} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full)))}";
                }
            }
        }
        return map;
    }

    public Entry? ActiveEntry() => Store.FindByHome(Fs.Normalize(Home));

    public void Dispose()
    {
        try
        {
            // Links first (so nothing is deleted through them), then everything else.
            if (Fs.IsReparse(Home)) Fs.RemoveEmptyDirectoryOrLink(Home);
            if (Directory.Exists(Root)) SafeDelete.DeleteTree(Root);
        }
        catch (Exception) { /* best effort */ }
    }
}
