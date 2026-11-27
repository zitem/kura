using Kura.Cli;
using Kura.FileSystem;

namespace Kura.Tests;

public class UnitTests
{
    [Theory]
    [InlineData("\t  \t\t       9\tC:\\x\\a.txt", true, 9)]
    [InlineData("\t  \t\t 1048576\tC:\\x\\\u00a5\u00b5.bin", true, 1048576)]
    [InlineData("2026/11/26 10:00:00 ERROR 5 (0x00000005) Copying File C:\\x", false, 0)]
    [InlineData("   ROBOCOPY     ::     Robust File Copy for Windows", false, 0)]
    [InlineData("", false, 0)]
    public void Robocopy_file_lines_are_parsed_by_the_size_column_only(string line, bool ok, long size)
    {
        Assert.Equal(ok, Robocopy.TryParseFileLine(line, out long parsed));
        Assert.Equal(size, parsed);
    }

    [Fact]
    public void Robocopy_never_follows_links_and_never_purges()
    {
        var args = Robocopy.Arguments(@"C:\a", @"D:\b", @"C:\log.txt", unbuffered: false).ToList();
        Assert.Contains("/SL", args);
        Assert.Contains("/SJ", args);
        Assert.Contains("/E", args);
        Assert.Contains("/DCOPY:DAT", args);
        Assert.DoesNotContain("/MIR", args);   // robocopy's purge deletes through junctions in the destination
        Assert.DoesNotContain("/PURGE", args);
        Assert.DoesNotContain("/J", args);
        Assert.Contains("/J", Robocopy.Arguments(@"C:\a", @"D:\b", @"C:\log.txt", unbuffered: true));
        Assert.Contains(@"/UNILOG:C:\log.txt", args); // /UNILOG+ writes the OEM code page, not UTF-16
    }

    [Fact]
    public void Robocopy_log_is_utf8_and_keeps_names_outside_the_oem_code_page()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        string src = Path.Join(root, "src"), dst = Path.Join(root, "dst"), log = Path.Join(root, "logs", "copy.log");
        string[] names = ["한글.txt", "😀.txt", "äöü.txt", "日本語.txt", "中文.txt"];
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        foreach (string name in names) File.WriteAllText(Path.Join(src, name), name);
        try
        {
            var result = Robocopy.Sync(src, dst, log, unbuffered: false);
            Assert.True(result.Succeeded, $"exit code {result.ExitCode}");
            Assert.Equal(names.Length, result.FilesCopied);
            Assert.False(File.Exists(Robocopy.RawLogPath(log)), "the UTF-16 log must have been converted");
            byte[] bytes = File.ReadAllBytes(log);
            string text = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); // throws if not UTF-8
            foreach (string name in names) Assert.Contains(name, text);
        }
        finally { SafeDelete.DeleteTree(root); }
    }

    [Fact]
    public void Open_handle_search_names_the_programs_holding_a_folder()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        string held = Path.Join(root, "held"), sub = Path.Join(held, "sub"), other = Path.Join(root, "other");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(other);
        // Another process whose current directory is inside (it keeps a handle to it), and a file of our own.
        var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = sub })!;
        try
        {
            using var mine = new FileStream(Path.Join(held, "open.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var elsewhere = new FileStream(Path.Join(other, "x.txt"), FileMode.Create);
            var report = OpenHandles.Under(held, TimeSpan.FromSeconds(60));

            Assert.True(report.Complete);
            var ping = Assert.Single(report.Holders, h => h.ProcessId == child.Id);
            Assert.Equal("PING", ping.ProcessName.ToUpperInvariant());
            Assert.Contains(sub, ping.Paths, StringComparer.OrdinalIgnoreCase);
            var self = Assert.Single(report.Holders, h => h.ProcessId == Environment.ProcessId);
            Assert.Contains(Path.Join(held, "open.txt"), self.Paths, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(self.Paths, p => p.StartsWith(other, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
            SafeDelete.DeleteTree(root);
        }
    }

    [Fact]
    public void Processes_in_the_job_die_when_the_job_is_closed()
    {
        // Stands in for robocopy outliving a kura that was killed or whose window was closed.
        var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var job = new KillOnCloseJob();
            job.Add(child);
            Assert.False(child.HasExited);
            job.Dispose();
            Assert.True(child.WaitForExit(5000), "the child must be killed with the job");
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    [Fact]
    public void Saving_a_record_waits_out_a_scanner_that_has_it_open()
    {
        // Seen on CI: a virus scanner opened the freshly written record, and replacing it failed with a
        // sharing violation in the middle of an operation.
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        var store = new Kura.Store.EntryStore(root) { MirrorToArchiveVolume = false };
        var entry = new Kura.Store.Entry { Id = Guid.NewGuid().ToString("N") };
        try
        {
            store.Save(entry, "first");
            string path = Path.Join(store.EntriesDir, entry.Id + ".json");
            var scanner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); // no FILE_SHARE_DELETE
            var release = Task.Run(async () => { await Task.Delay(400); scanner.Dispose(); });

            store.Save(entry, "second");

            release.Wait();
            Assert.Equal("second", Assert.Single(store.LoadActive()).History[^1].Event);
        }
        finally { SafeDelete.DeleteTree(root); }
    }

    [Fact]
    public void Prune_removes_links_and_extras_without_following_links()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        string src = Path.Join(root, "src"), dst = Path.Join(root, "dst"), outside = Path.Join(root, "outside");
        Directory.CreateDirectory(Path.Join(src, "kept"));
        Directory.CreateDirectory(Path.Join(dst, "kept"));
        Directory.CreateDirectory(Path.Join(dst, "extra-dir", "deep"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Join(outside, "precious.txt"), "not ours");
        File.WriteAllText(Path.Join(src, "kept", "same.txt"), "1");
        File.WriteAllText(Path.Join(dst, "kept", "same.txt"), "1");
        File.WriteAllText(Path.Join(dst, "kept", "gone.txt"), "x");
        File.WriteAllText(Path.Join(dst, "extra-dir", "deep", "ro.txt"), "x");
        File.SetAttributes(Path.Join(dst, "extra-dir", "deep", "ro.txt"), FileAttributes.ReadOnly);
        Fs.CreateJunction(Path.Join(dst, "kept", "stale-link"), outside); // the source no longer has it
        Fs.CreateJunction(Path.Join(dst, "extra-dir", "deep", "j"), outside);
        try
        {
            Robocopy.Prune(src, dst);
            Assert.True(File.Exists(Path.Join(dst, "kept", "same.txt")));
            Assert.False(File.Exists(Path.Join(dst, "kept", "gone.txt")));
            Assert.False(Fs.Exists(Path.Join(dst, "kept", "stale-link")));
            Assert.False(Directory.Exists(Path.Join(dst, "extra-dir")));
            Assert.Equal("not ours", File.ReadAllText(Path.Join(outside, "precious.txt")));
        }
        finally { SafeDelete.DeleteTree(root); }
    }

    [Fact]
    public void Trailing_dot_names_are_reached_as_themselves()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path.Join(root, "x"));
        File.WriteAllText(Path.Join(root, "x", "plain.txt"), "plain");
        Directory.CreateDirectory(Fs.Extended(Path.Join(root, "x.")));
        File.WriteAllText(Fs.Extended(Path.Join(root, "x.", "dotted.txt")), "dotted");
        try
        {
            var scan = TreeScanner.Scan(root);
            Assert.Equal(2, scan.Files);
            Assert.Equal(2, scan.Directories);
        }
        finally { Assert.Empty(SafeDelete.DeleteTree(root)); }
    }

    [Theory]
    [InlineData(@"\??\F:\f", @"F:\f")]
    [InlineData(@"\??\Volume{1234}\f", @"\\?\Volume{1234}\f")]
    [InlineData(@"..\relative", @"..\relative")]
    public void Junction_targets_are_displayed_as_win32_paths(string substitute, string expected) =>
        Assert.Equal(expected, Fs.DisplayTarget(substitute));

    [Fact]
    public void Junction_to_a_volume_guid_path_resolves_and_is_recognized()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        string target = Path.Join(root, "target");
        string link = Path.Join(root, "link");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Join(target, "x.txt"), "x");
        try
        {
            var volume = VolumeInfo.Of(target);
            string viaGuid = Path.Join(volume.Name, Path.GetRelativePath(volume.MountPoint, target));
            Fs.CreateJunction(link, viaGuid);
            Assert.Equal("x", File.ReadAllText(Path.Join(link, "x.txt")));
            Assert.True(Fs.IsJunctionTo(link, viaGuid));
            Assert.False(Fs.IsJunctionTo(link, target)); // exact target text is what is recorded
            Assert.Equal(Fs.FileId(target), Fs.FileId(link, followLinks: true));
            Fs.RemoveEmptyDirectoryOrLink(link);
            Assert.True(File.Exists(Path.Join(target, "x.txt")));
        }
        finally { SafeDelete.DeleteTree(root); }
    }

    [Fact]
    public void Comparer_reports_each_kind_of_difference()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        string a = Path.Join(root, "a"), b = Path.Join(root, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        try
        {
            File.WriteAllText(Path.Join(a, "same.txt"), "1");
            File.Copy(Path.Join(a, "same.txt"), Path.Join(b, "same.txt"));
            File.WriteAllText(Path.Join(a, "size.txt"), "12");
            File.WriteAllText(Path.Join(b, "size.txt"), "123");
            File.WriteAllText(Path.Join(a, "only-a.txt"), "");
            File.WriteAllText(Path.Join(b, "only-b.txt"), "");
            File.WriteAllText(Path.Join(a, "content.txt"), "ab");
            File.Copy(Path.Join(a, "content.txt"), Path.Join(b, "content.txt"));
            File.WriteAllText(Path.Join(b, "content.txt"), "ba");
            File.SetLastWriteTimeUtc(Path.Join(b, "content.txt"), File.GetLastWriteTimeUtc(Path.Join(a, "content.txt")));

            var shallow = TreeComparer.Compare(a, b, deep: false);
            Assert.Equal(3, shallow.Differences.Count); // size, missing, extra
            var deep = TreeComparer.Compare(a, b, deep: true);
            Assert.Equal(4, deep.Differences.Count);    // + contents
        }
        finally { SafeDelete.DeleteTree(root); }
    }

    [Fact]
    public void Safe_delete_removes_read_only_files_and_never_enters_junctions()
    {
        string root = Path.Join(Path.GetTempPath(), "kura-tests", Guid.NewGuid().ToString("N")[..12]);
        string outside = Path.Join(root, "outside");
        string tree = Path.Join(root, "tree");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Join(tree, "sub"));
        File.WriteAllText(Path.Join(outside, "keep.txt"), "keep");
        string ro = Path.Join(tree, "sub", "ro.txt");
        File.WriteAllText(ro, "ro");
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        Fs.CreateJunction(Path.Join(tree, "sub", "j"), outside);
        try
        {
            Assert.Empty(SafeDelete.DeleteTree(tree));
            Assert.False(Directory.Exists(tree));
            Assert.Equal("keep", File.ReadAllText(Path.Join(outside, "keep.txt")));
        }
        finally { SafeDelete.DeleteTree(root); }
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\drivers")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Users")]
    [InlineData(@"D:\System Volume Information")]
    public void System_folders_are_forbidden(string path) => Assert.NotNull(PathRules.WhyForbidden(path));

    [Theory]
    [InlineData(@"C:\Program Files\SomeBigGame")]
    [InlineData(@"D:\f")]
    [InlineData(@"D:\work\old-projects")]
    public void Ordinary_folders_are_allowed(string path) => Assert.Null(PathRules.WhyForbidden(path));

    [Fact]
    public void Cli_parses_commands_paths_and_flags()
    {
        var a = CliArgs.Parse(["in", @"D:\f", @"F:\", "-y", "--deep", "--by-letter"]);
        Assert.Equal("in", a.Command);
        Assert.Equal([@"D:\f", @"F:\"], a.Paths);
        Assert.True(a.Yes && a.Deep && a.ByLetter && !a.DryRun);
        Assert.Throws<KuraException>(() => CliArgs.Parse(["in", "--bogus"]));
    }
}
