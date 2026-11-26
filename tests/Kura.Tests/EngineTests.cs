using Kura.FileSystem;
using Kura.Store;

namespace Kura.Tests;

public class EngineTests
{
    static void AssertArchived(Sandbox sb, IDictionary<string, string> expected)
    {
        var e = sb.ActiveEntry();
        Assert.NotNull(e);
        Assert.Equal(EntryState.Archived, e.State);
        Assert.True(Fs.IsJunctionTo(sb.Home, e.JunctionTarget), "home must be kura's junction");
        Assert.Equal(e.ArchiveId, Fs.FileId(sb.Archive));
        Assert.Equal(e.ArchiveId, Fs.FileId(sb.Home, followLinks: true));
        Assert.False(Fs.Exists(e.OldStagingPath), "the renamed original must be gone");
        Assert.Equal(expected, Sandbox.Snapshot(sb.Archive));
        Assert.Equal(expected, Sandbox.Snapshot(sb.Home)); // through the junction
        Assert.Empty(Directory.GetDirectories(sb.ArchiveParent, "*.kura-*"));
    }

    static void AssertRestored(Sandbox sb, IDictionary<string, string> expected, bool archiveKept = false)
    {
        Assert.Null(sb.ActiveEntry());
        Assert.True(Directory.Exists(sb.Home));
        Assert.False(Fs.IsReparse(sb.Home), "home must be a real folder again");
        Assert.Equal(expected, Sandbox.Snapshot(sb.Home));
        Assert.Equal(archiveKept, Directory.Exists(sb.Archive));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(sb.Home)!, "*.kura-*"));
        Assert.Empty(Directory.GetDirectories(sb.ArchiveParent, "*.kura-*"));
    }

    static void AssertUntouched(Sandbox sb, IDictionary<string, string> expected)
    {
        Assert.Null(sb.ActiveEntry());
        Assert.False(Fs.IsReparse(sb.Home));
        Assert.Equal(expected, Sandbox.Snapshot(sb.Home));
        Assert.False(Fs.Exists(sb.Archive), "the partial archive copy must be gone");
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(sb.Home)!, "*.kura-*"));
    }

    [Fact]
    public void In_then_out_round_trips_everything()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);

        Assert.Equal(Outcome.Done, sb.Engine().In(sb.Home, sb.ArchiveParent));
        AssertArchived(sb, before);

        Assert.Equal(Outcome.Done, sb.Engine().Out(sb.Home));
        AssertRestored(sb, before);
    }

    [Fact]
    public void Deep_verification_round_trips()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine(deep: true).In(sb.Home, sb.ArchiveParent);
        AssertArchived(sb, before);
        sb.Engine(deep: true).Out(sb.Home);
        AssertRestored(sb, before);
    }

    [Fact]
    public void Out_with_keep_leaves_the_archive_copy()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        sb.Engine(keep: true).Out(sb.Home);
        AssertRestored(sb, before, archiveKept: true);
        Assert.Equal(before, Sandbox.Snapshot(sb.Archive));
    }

    [Fact]
    public void Destination_that_does_not_exist_is_used_as_the_exact_archive_path()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        string exact = Path.Join(sb.ArchiveParent, "renamed");
        sb.Engine().In(sb.Home, exact);
        Assert.True(Fs.IsJunctionTo(sb.Home, sb.ActiveEntry()!.JunctionTarget));
        Assert.True(File.Exists(Path.Join(exact, "readme.txt")));
    }

    // ------------------------------------------------------------ crashes during kura in

    public static TheoryData<string> InPoints => [.. KuraEngine.InFaultPoints];
    public static TheoryData<string> OutPoints => [.. KuraEngine.OutFaultPoints];

    [Theory, MemberData(nameof(InPoints))]
    public void Crash_during_in_then_resume_completes(string point)
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);

        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).In(sb.Home, sb.ArchiveParent));
        Assert.Equal(Outcome.Done, sb.Engine().In(sb.Home, null));
        AssertArchived(sb, before);
    }

    [Theory, MemberData(nameof(InPoints))]
    public void Crash_during_in_then_abort_restores_the_original(string point)
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);

        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).In(sb.Home, sb.ArchiveParent));
        var state = sb.ActiveEntry()!.State;
        bool linked = point is "in.synced.unsaved" || state is EntryState.InLinked;
        if (linked)
        {
            // Once the junction exists, undoing is refused: the only way is forward, then 'out'.
            var ex = Assert.Throws<KuraException>(() => sb.Engine().Abort(sb.Home));
            Assert.Equal(ExitCode.Failed, ex.Code);
            sb.Engine().In(sb.Home, null);
            sb.Engine().Out(sb.Home);
            AssertRestored(sb, before);
            return;
        }
        Assert.Equal(Outcome.Done, sb.Engine().Abort(sb.Home));
        AssertUntouched(sb, before);
    }

    // ------------------------------------------------------------ crashes during kura out

    [Theory, MemberData(nameof(OutPoints))]
    public void Crash_during_out_then_resume_completes(string point)
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);

        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Out(sb.Home));
        Assert.Equal(Outcome.Done, sb.Engine().Out(sb.Home));
        AssertRestored(sb, before);
    }

    [Theory, MemberData(nameof(OutPoints))]
    public void Crash_during_out_then_abort_keeps_it_archived(string point)
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);

        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Out(sb.Home));
        var state = sb.ActiveEntry()!.State;
        if (point is "out.synced.unsaved" || state is EntryState.OutPlaced)
        {
            Assert.Throws<KuraException>(() => sb.Engine().Abort(sb.Home));
            sb.Engine().Out(sb.Home);
            AssertRestored(sb, before);
            return;
        }
        Assert.Equal(Outcome.Done, sb.Engine().Abort(sb.Home));
        AssertArchived(sb, before);
    }

    // ------------------------------------------------------------ real-world interference

    [Fact]
    public void A_file_in_use_stops_before_anything_is_deleted_and_resume_finishes()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        KuraException ex;
        using (new FileStream(Path.Join(sb.Home, "readme.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            ex = Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, sb.ArchiveParent));

        Assert.Equal(ExitCode.Incomplete, ex.Code);
        Assert.Contains($"(PID {Environment.ProcessId})", ex.Message); // names the program holding the file
        Assert.Contains("readme.txt", ex.Message);
        Assert.Equal(EntryState.InCopied, sb.ActiveEntry()!.State);
        Assert.Equal(before, Sandbox.Snapshot(sb.Home)); // untouched and usable

        sb.Engine().In(sb.Home, null);
        AssertArchived(sb, before);
    }

    [Fact]
    public void Changes_made_during_the_copy_are_carried_over()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        Action<string> meddle = p =>
        {
            if (p != "in.copied") return; // after the first copy, before the original is renamed
            File.WriteAllText(Path.Join(sb.Home, "src", "main.c"), "int main(){return 1;} // edited");
            File.WriteAllText(Path.Join(sb.Home, "new-file.txt"), "added during the copy");
            File.Delete(Path.Join(sb.Home, "hidden.cfg"));
        };
        sb.Engine(meddle).In(sb.Home, sb.ArchiveParent);

        Assert.Equal("int main(){return 1;} // edited", File.ReadAllText(Path.Join(sb.Archive, "src", "main.c")));
        Assert.True(File.Exists(Path.Join(sb.Archive, "new-file.txt")));
        Assert.False(File.Exists(Path.Join(sb.Archive, "hidden.cfg")));
        Assert.Equal(EntryState.Archived, sb.ActiveEntry()!.State);
    }

    [Fact]
    public void A_folder_that_replaced_the_archive_is_never_deleted()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("in.copied")).In(sb.Home, sb.ArchiveParent));

        // Someone swaps the archive folder for a different one with the same name.
        Directory.Move(sb.Archive, sb.Archive + "-moved");
        Directory.CreateDirectory(sb.Archive);
        File.WriteAllText(Path.Join(sb.Archive, "precious.txt"), "not kura's");

        Assert.Throws<KuraException>(() => sb.Engine().Abort(sb.Home));
        Assert.Equal("not kura's", File.ReadAllText(Path.Join(sb.Archive, "precious.txt")));
        Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, null));
        Assert.Equal("not kura's", File.ReadAllText(Path.Join(sb.Archive, "precious.txt")));
        Assert.Equal(before, Sandbox.Snapshot(sb.Home));
    }

    [Fact]
    public void Read_only_files_in_the_archive_do_not_break_restore()
    {
        // FreeMove's restore deleted data on both sides when the archive held read-only files.
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        string ro = Path.Join(sb.Archive, "made-read-only-later.txt");
        File.WriteAllText(ro, "x");
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        before = Sandbox.Snapshot(sb.Home);

        sb.Engine().Out(sb.Home);
        AssertRestored(sb, before);
    }

    // ------------------------------------------------------------ found by review: links removed mid-operation

    [Fact]
    public void Resume_after_a_link_inside_the_tree_was_removed_does_not_delete_through_it()
    {
        // links\to-src points at home\src. robocopy /MIR used to purge the stale copy of that junction by
        // deleting *through* it — emptying the live src folder, then mirroring the emptiness into the archive.
        using var sb = new Sandbox();
        sb.BuildTree();
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("in.copying.unsaved")).In(sb.Home, sb.ArchiveParent));
        Fs.RemoveEmptyDirectoryOrLink(Path.Join(sb.Home, "links", "to-src"));
        var expected = Sandbox.Snapshot(sb.Home);
        Assert.Contains(Path.Join("src", "main.c"), expected.Keys);

        sb.Engine().In(sb.Home, null);
        AssertArchived(sb, expected);
    }

    [Fact]
    public void A_link_to_an_outside_folder_removed_during_the_copy_leaves_that_folder_alone()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        string outside = Path.Join(sb.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Join(outside, "precious.txt"), "not kura's");
        string link = Path.Join(sb.Home, "ext");
        Fs.CreateJunction(link, outside);

        sb.Engine(p => { if (p == "in.copied") Fs.RemoveEmptyDirectoryOrLink(link); }).In(sb.Home, sb.ArchiveParent);

        Assert.Equal("not kura's", File.ReadAllText(Path.Join(outside, "precious.txt")));
        Assert.False(Fs.Exists(Path.Join(sb.Archive, "ext")));
        Assert.Equal(EntryState.Archived, sb.ActiveEntry()!.State);
    }

    [Fact]
    public void Out_resume_after_a_link_was_removed_does_not_delete_through_it()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("out.copying.unsaved")).Out(sb.Home));
        Fs.RemoveEmptyDirectoryOrLink(Path.Join(sb.Home, "links", "to-src")); // through kura's junction
        var expected = Sandbox.Snapshot(sb.Home);

        sb.Engine().Out(sb.Home);
        AssertRestored(sb, expected);
    }

    // ------------------------------------------------------------ found by review: programs writing during 'out'

    [Fact]
    public void Out_stops_while_a_program_has_a_file_open_through_the_junction()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        var entry = sb.ActiveEntry()!;
        KuraException ex;
        using (new FileStream(Path.Join(sb.Home, "readme.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            ex = Assert.Throws<KuraException>(() => sb.Engine().Out(sb.Home));

        Assert.Equal(ExitCode.Incomplete, ex.Code);
        Assert.Contains($"(PID {Environment.ProcessId})", ex.Message); // found through the junction, under the archive path
        Assert.Equal(EntryState.OutCopied, sb.ActiveEntry()!.State);
        Assert.True(Fs.IsJunctionTo(sb.Home, entry.JunctionTarget), "the junction must still be in place");
        Assert.Equal(entry.ArchiveId, Fs.FileId(sb.Archive));

        var expected = Sandbox.Snapshot(sb.Home);
        sb.Engine().Out(sb.Home);
        AssertRestored(sb, expected);
    }

    [Fact]
    public void Changes_made_through_the_junction_during_out_are_carried_over()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        sb.Engine(p =>
        {
            if (p != "out.copied") return; // after the first copy back, before the archive is renamed
            File.WriteAllText(Path.Join(sb.Home, "readme.txt"), "saved at exit");
            File.WriteAllText(Path.Join(sb.Home, "new.txt"), "new");
        }).Out(sb.Home);

        Assert.Equal("saved at exit", File.ReadAllText(Path.Join(sb.Home, "readme.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Join(sb.Home, "new.txt")));
        Assert.False(Directory.Exists(sb.Archive));
    }

    // ------------------------------------------------------------ found by review: crash during abort

    [Fact]
    public void Abort_of_in_can_be_rerun_after_crashing_halfway()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("in.synced")).In(sb.Home, sb.ArchiveParent));
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("abort.in.home-back")).Abort(sb.Home));
        Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, null)); // resuming is refused mid-abort
        sb.Engine().Abort(sb.Home);
        AssertUntouched(sb, before);
    }

    [Theory]
    [InlineData("abort.out.archive-back")]
    [InlineData("abort.out.relinked")]
    public void Abort_of_out_can_be_rerun_after_crashing_halfway(string point)
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("out.unlinked")).Out(sb.Home));
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Abort(sb.Home));
        Assert.Throws<KuraException>(() => sb.Engine().Out(sb.Home));
        sb.Engine().Abort(sb.Home);
        AssertArchived(sb, before);
    }

    [Fact]
    public void Names_ending_in_a_dot_round_trip()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        Directory.CreateDirectory(Fs.Extended(Path.Join(sb.Home, "x.")));
        File.WriteAllText(Fs.Extended(Path.Join(sb.Home, "x.", "dotted.txt")), "dotted");
        Directory.CreateDirectory(Path.Join(sb.Home, "x"));
        File.WriteAllText(Path.Join(sb.Home, "x", "plain.txt"), "plain");
        var before = Sandbox.Snapshot(sb.Home);
        Assert.Contains(Path.Join("x.", "dotted.txt"), before.Keys);
        Assert.Contains(Path.Join("x", "plain.txt"), before.Keys);

        sb.Engine().In(sb.Home, sb.ArchiveParent);
        AssertArchived(sb, before);
        sb.Engine().Out(sb.Home);
        AssertRestored(sb, before);
    }

    // ------------------------------------------------------------ refusals

    [Fact]
    public void Dry_run_changes_nothing()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        var engine = new KuraEngine(sb.Store, sb.Ui, new KuraOptions { DryRun = true, AllowSameVolume = true });
        Assert.Equal(Outcome.DryRun, engine.In(sb.Home, sb.ArchiveParent));
        AssertUntouched(sb, before);
    }

    [Fact]
    public void Declining_changes_nothing()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Ui.Answer = false;
        var engine = new KuraEngine(sb.Store, sb.Ui, new KuraOptions { AllowSameVolume = true });
        Assert.Equal(Outcome.Declined, engine.In(sb.Home, sb.ArchiveParent));
        AssertUntouched(sb, before);
    }

    [Fact]
    public void Same_volume_is_refused_by_default()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var engine = new KuraEngine(sb.Store, sb.Ui, new KuraOptions { Yes = true });
        Assert.Throws<KuraException>(() => engine.In(sb.Home, sb.ArchiveParent));
        Assert.Null(sb.ActiveEntry());
    }

    [Fact]
    public void Existing_destination_is_refused()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        Directory.CreateDirectory(sb.Archive);
        Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, sb.ArchiveParent));
        Assert.Null(sb.ActiveEntry());
    }

    [Fact]
    public void Nested_and_repeated_archiving_is_refused()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, sb.ArchiveParent));            // already archived
        Assert.Throws<KuraException>(() => sb.Engine().In(Path.Join(sb.Home, "src"), sb.Root)); // through kura's junction
    }

    [Fact]
    public void Out_and_abort_on_unknown_folders_are_refused()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        Assert.Throws<KuraException>(() => sb.Engine().Out(sb.Home));
        Assert.Throws<KuraException>(() => sb.Engine().Abort(sb.Home));
    }

    [Fact]
    public void Symlinks_need_admin_rights()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        try { File.CreateSymbolicLink(Path.Join(sb.Home, "link.txt"), "readme.txt"); }
        catch (IOException) { return; } // cannot create symlinks here (not admin, no developer mode)
        catch (UnauthorizedAccessException) { return; }

        if (Environment.IsPrivilegedProcess)
        {
            var before = Sandbox.Snapshot(sb.Home);
            sb.Engine().In(sb.Home, sb.ArchiveParent);
            AssertArchived(sb, before);
        }
        else
        {
            Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, sb.ArchiveParent));
            Assert.Null(sb.ActiveEntry());
        }
    }

    [Fact]
    public void Ls_and_check_report_health()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        var status = Assert.Single(sb.Engine().List());
        Assert.True(status.Healthy, string.Join("; ", status.Problems));
        Assert.Equal(Fs.Normalize(sb.Archive), status.ArchivePath, ignoreCase: true);

        Fs.RemoveEmptyDirectoryOrLink(sb.Home); // someone deletes the junction
        var broken = sb.Engine().Check(sb.Home, full: true);
        Assert.False(broken.Healthy);
        Fs.CreateJunction(sb.Home, sb.ActiveEntry()!.JunctionTarget);
        Assert.True(sb.Engine().Check(sb.Home, full: true).Healthy);
    }
}
