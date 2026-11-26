using Kura.Cli;
using Kura.FileSystem;
using Kura.Store;

namespace Kura.Tests;

/// <summary>kura mv: moving the folder (its junction) and moving the archive (rename, or copy to another volume).</summary>
public class MoveTests
{
    // Everything in the sandbox is on one volume. "Another volume" is exercised with copyMoves: the same code
    // path kura takes between volumes (copy → rename aside → final copy and verify → relink → delete).

    static Sandbox Archived(out SortedDictionary<string, string> before)
    {
        var sb = new Sandbox();
        sb.BuildTree();
        before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        return sb;
    }

    static string NewHome(Sandbox sb) => Path.Join(sb.Root, "home2", "data");
    static string NewArchive(Sandbox sb) => Path.Join(sb.Root, "archive2", "data");

    static void AssertArchivedAt(Sandbox sb, string home, string archive, IDictionary<string, string> expected)
    {
        var e = Assert.Single(sb.Store.LoadActive());
        Assert.Equal(EntryState.Archived, e.State);
        Assert.Equal(Fs.Normalize(home), e.HomePath, ignoreCase: true);
        Assert.Null(e.NewHomePath);
        Assert.Null(e.NewArchiveVolume);
        Assert.Null(e.NewArchiveRelativePath);
        Assert.Null(e.NewJunctionTarget);
        Assert.Null(e.NewArchiveId);
        Assert.False(e.Aborting);
        Assert.Equal(Fs.Normalize(archive), Path.Join(e.ArchiveVolume.LastMountPoint, e.ArchiveRelativePath), ignoreCase: true);
        Assert.True(Fs.IsJunctionTo(home, e.JunctionTarget), "the folder must be kura's junction");
        Assert.Equal(e.ArchiveId, Fs.FileId(archive));
        Assert.Equal(e.ArchiveId, Fs.FileId(home, followLinks: true));
        Assert.Equal(expected, Sandbox.Snapshot(archive));
        Assert.Equal(expected, Sandbox.Snapshot(home)); // through the junction
        Assert.Equal($"{home}.kura-{e.ShortId}.old", e.OldStagingPath, ignoreCase: true);
        Assert.Equal($"{e.ArchiveRelativePath}.kura-{e.ShortId}.restoring", e.ArchiveAsideRelativePath);
        foreach (string dir in new[] { sb.ArchiveParent, Path.GetDirectoryName(archive)!, Path.GetDirectoryName(home)! })
            Assert.Empty(Directory.GetDirectories(dir, "*.kura-*"));
        Assert.Equal(EntryState.Archived, Assert.Single(sb.Engine().List()).State);
        Assert.True(sb.Engine().Check(home, full: true).Healthy);
    }

    // ------------------------------------------------------------ the folder (junction) moves

    [Fact]
    public void Moving_the_folder_moves_only_the_junction_and_out_restores_there()
    {
        using var sb = Archived(out var before);
        var archiveId = sb.ActiveEntry()!.ArchiveId;
        sb.Dir("home2");

        Assert.Equal(Outcome.Done, sb.Engine().Mv(sb.Home, Path.Join(sb.Root, "home2"))); // an existing folder: inside it
        AssertArchivedAt(sb, NewHome(sb), sb.Archive, before);
        Assert.False(Fs.Exists(sb.Home), "the old junction must be gone");
        Assert.Equal(archiveId, Fs.FileId(sb.Archive)); // the data did not move

        Assert.Equal(Outcome.Done, sb.Engine().Out(NewHome(sb)));
        Assert.Empty(sb.Store.LoadActive());
        Assert.False(Fs.IsReparse(NewHome(sb)));
        Assert.Equal(before, Sandbox.Snapshot(NewHome(sb)));
        Assert.False(Fs.Exists(sb.Archive));
    }

    [Fact]
    public void A_new_place_that_does_not_exist_is_the_exact_new_path()
    {
        using var sb = Archived(out var before);
        string renamed = Path.Join(Path.GetDirectoryName(sb.Home)!, "renamed");
        sb.Engine().Mv(sb.Home, renamed);
        AssertArchivedAt(sb, renamed, sb.Archive, before);
    }

    [Fact]
    public void A_junction_moved_by_hand_is_adopted()
    {
        using var sb = Archived(out var before);
        var e = sb.ActiveEntry()!;
        sb.Dir("home2");
        Fs.CreateJunction(NewHome(sb), e.JunctionTarget); // e.g. cut and paste in Explorer
        Fs.RemoveEmptyDirectoryOrLink(sb.Home);

        sb.Engine().Mv(sb.Home, NewHome(sb));
        AssertArchivedAt(sb, NewHome(sb), sb.Archive, before);
    }

    public static TheoryData<string> LinkPoints => [.. KuraEngine.LinkMoveFaultPoints];

    [Theory, MemberData(nameof(LinkPoints))]
    public void Crash_while_moving_the_folder_then_resume_completes(string point)
    {
        using var sb = Archived(out var before);
        sb.Dir("home2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Mv(sb.Home, NewHome(sb)));
        var status = Assert.Single(sb.Engine().List());
        Assert.Contains(status.Problems, p => p.Contains("kura mv", StringComparison.Ordinal));

        Assert.Equal(Outcome.Done, sb.Engine().Mv(sb.Home, null));
        AssertArchivedAt(sb, NewHome(sb), sb.Archive, before);
        Assert.False(Fs.Exists(sb.Home));
    }

    [Theory, MemberData(nameof(LinkPoints))]
    public void Crash_while_moving_the_folder_then_abort_keeps_it_in_place(string point)
    {
        using var sb = Archived(out var before);
        sb.Dir("home2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Mv(sb.Home, NewHome(sb)));

        Assert.Equal(Outcome.Done, sb.Engine().Abort(sb.Home));
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
        Assert.False(Fs.Exists(NewHome(sb)));
    }

    // ------------------------------------------------------------ the archive moves within its volume (rename)

    [Fact]
    public void Moving_the_archive_within_its_volume_renames_it()
    {
        using var sb = Archived(out var before);
        var archiveId = sb.ActiveEntry()!.ArchiveId;
        sb.Dir("archive2");

        Assert.Equal(Outcome.Done, sb.Engine().Mv(sb.Archive, Path.Join(sb.Root, "archive2")));
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
        Assert.Equal(archiveId, Fs.FileId(NewArchive(sb))); // the very same folder: nothing was copied
        Assert.False(Fs.Exists(sb.Archive));

        sb.Engine().Out(sb.Home);
        Assert.Equal(before, Sandbox.Snapshot(sb.Home));
        Assert.False(Fs.Exists(NewArchive(sb)));
    }

    public static TheoryData<string> RenamePoints => [.. KuraEngine.RenameFaultPoints];

    [Theory, MemberData(nameof(RenamePoints))]
    public void Crash_while_renaming_the_archive_then_resume_completes(string point)
    {
        using var sb = Archived(out var before);
        sb.Dir("archive2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Mv(sb.Archive, NewArchive(sb)));
        Assert.Throws<KuraException>(() => sb.Engine().Out(sb.Home)); // refused while 'mv' is unfinished

        Assert.Equal(Outcome.Done, sb.Engine().Mv(sb.Archive, NewArchive(sb)));
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
    }

    [Theory, MemberData(nameof(RenamePoints))]
    public void Crash_while_renaming_the_archive_then_abort_restores_it(string point)
    {
        using var sb = Archived(out var before);
        sb.Dir("archive2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point)).Mv(sb.Archive, NewArchive(sb)));

        Assert.Equal(Outcome.Done, sb.Engine().Abort(sb.Home));
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
        Assert.False(Fs.Exists(NewArchive(sb)));
    }

    [Fact]
    public void Renaming_the_archive_stops_while_a_file_is_open_and_changes_nothing()
    {
        using var sb = Archived(out var before);
        var e = sb.ActiveEntry()!;
        sb.Dir("archive2");
        KuraException ex;
        using (new FileStream(Path.Join(sb.Home, "readme.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            ex = Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Archive, NewArchive(sb)));

        Assert.Equal(ExitCode.Incomplete, ex.Code);
        Assert.Contains($"(PID {Environment.ProcessId})", ex.Message);
        Assert.Equal(EntryState.ArchiveRenaming, sb.ActiveEntry()!.State);
        Assert.Equal(e.ArchiveId, Fs.FileId(sb.Archive));
        Assert.True(Fs.IsJunctionTo(sb.Home, e.JunctionTarget));

        sb.Engine().Mv(sb.Archive, null);
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
    }

    // ------------------------------------------------------------ the archive moves to another volume (copy)

    [Fact]
    public void Moving_the_archive_to_another_volume_copies_verifies_and_deletes_the_old_copy()
    {
        using var sb = Archived(out var before);
        var oldId = sb.ActiveEntry()!.ArchiveId;
        sb.Dir("archive2");

        Assert.Equal(Outcome.Done, sb.Engine(copyMoves: true).Mv(sb.Archive, Path.Join(sb.Root, "archive2")));
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
        Assert.NotEqual(oldId, sb.ActiveEntry()!.ArchiveId); // a new folder
        Assert.False(Fs.Exists(sb.Archive), "the old archive must be deleted");

        sb.Engine().Out(sb.Home);
        Assert.Equal(before, Sandbox.Snapshot(sb.Home));
        Assert.False(Fs.Exists(NewArchive(sb)));
    }

    public static TheoryData<string> MovePoints => [.. KuraEngine.MoveFaultPoints];

    [Theory, MemberData(nameof(MovePoints))]
    public void Crash_while_moving_the_archive_then_resume_completes(string point)
    {
        using var sb = Archived(out var before);
        sb.Dir("archive2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point), copyMoves: true).Mv(sb.Archive, NewArchive(sb)));
        Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, null)); // refused while 'mv' is unfinished

        Assert.Equal(Outcome.Done, sb.Engine().Mv(sb.Archive, null));
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
        Assert.False(Fs.Exists(sb.Archive));
    }

    [Theory, MemberData(nameof(MovePoints))]
    public void Crash_while_moving_the_archive_then_abort_restores_it(string point)
    {
        using var sb = Archived(out var before);
        sb.Dir("archive2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(point), copyMoves: true).Mv(sb.Archive, NewArchive(sb)));
        var state = sb.ActiveEntry()!.State;
        if (point is "mv.synced.unsaved" || state is EntryState.MoveLinked)
        {
            // Once the junction leads to the new copy, undoing is refused: the only way is forward.
            var ex = Assert.Throws<KuraException>(() => sb.Engine().Abort(sb.Home));
            Assert.Equal(ExitCode.Failed, ex.Code);
            sb.Engine().Mv(sb.Archive, null);
            AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
            return;
        }
        Assert.Equal(Outcome.Done, sb.Engine().Abort(sb.Archive)); // the archive path works too
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
        Assert.False(Fs.Exists(NewArchive(sb)), "the partial copy must be gone");
    }

    [Fact]
    public void Moving_the_archive_stops_while_a_file_is_open_and_resume_finishes()
    {
        using var sb = Archived(out var before);
        var e = sb.ActiveEntry()!;
        sb.Dir("archive2");
        KuraException ex;
        using (new FileStream(Path.Join(sb.Home, "readme.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            ex = Assert.Throws<KuraException>(() => sb.Engine(copyMoves: true).Mv(sb.Archive, NewArchive(sb)));

        Assert.Equal(ExitCode.Incomplete, ex.Code);
        Assert.Contains($"(PID {Environment.ProcessId})", ex.Message);
        Assert.Equal(EntryState.MoveCopied, sb.ActiveEntry()!.State);
        Assert.True(Fs.IsJunctionTo(sb.Home, e.JunctionTarget), "the junction must still lead to the old archive");
        Assert.Equal(e.ArchiveId, Fs.FileId(sb.Archive));

        sb.Engine().Mv(sb.Archive, null);
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
    }

    [Fact]
    public void Changes_made_during_the_archive_copy_are_carried_over()
    {
        using var sb = Archived(out _);
        sb.Dir("archive2");
        sb.Engine(p =>
        {
            if (p != "mv.copied") return; // after the first copy, before the old archive is renamed
            File.WriteAllText(Path.Join(sb.Home, "readme.txt"), "edited during the move");
            File.WriteAllText(Path.Join(sb.Home, "new.txt"), "new");
            File.Delete(Path.Join(sb.Home, "hidden.cfg"));
        }, copyMoves: true).Mv(sb.Archive, NewArchive(sb));

        Assert.Equal("edited during the move", File.ReadAllText(Path.Join(NewArchive(sb), "readme.txt")));
        Assert.True(File.Exists(Path.Join(NewArchive(sb), "new.txt")));
        Assert.False(File.Exists(Path.Join(NewArchive(sb), "hidden.cfg")));
        Assert.Equal(EntryState.Archived, sb.ActiveEntry()!.State);
    }

    // ------------------------------------------------------------ crash during abort of a move

    [Theory]
    [InlineData("link.linked", "abort.link.relinked", false)]
    [InlineData("rename.relinked", "abort.rename.back", false)]
    [InlineData("mv.synced", "abort.mv.archive-back", true)]
    [InlineData("mv.synced", "abort.mv.relinked", true)]
    public void Abort_of_a_move_can_be_rerun_after_crashing_halfway(string movePoint, string abortPoint, bool copy)
    {
        using var sb = Archived(out var before);
        sb.Dir("home2");
        sb.Dir("archive2");
        Assert.Throws<SimulatedCrash>(() => movePoint.StartsWith("link", StringComparison.Ordinal)
            ? sb.Engine(Sandbox.CrashAt(movePoint)).Mv(sb.Home, NewHome(sb))
            : sb.Engine(Sandbox.CrashAt(movePoint), copyMoves: copy).Mv(sb.Archive, NewArchive(sb)));
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt(abortPoint)).Abort(sb.Home));
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Home, null)); // resuming is refused mid-abort

        sb.Engine().Abort(sb.Home);
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
        Assert.False(Fs.Exists(NewHome(sb)));
        Assert.False(Fs.Exists(NewArchive(sb)));
    }

    // ------------------------------------------------------------ refusals

    [Fact]
    public void Moves_into_the_archive_or_onto_existing_paths_are_refused()
    {
        using var sb = Archived(out var before);
        string archiveSub = Path.Join(sb.Archive, "sub");
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Home, archiveSub));                 // junction inside its own archive
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Archive, Path.Join(sb.Archive, "x"))); // archive into itself
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Archive, Path.Join(sb.Home, "x")));    // through the junction
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Archive, sb.Home));                    // onto the junction
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Home, sb.Home));                       // nowhere
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Archive, sb.ArchiveParent));           // already there
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Home, Path.Join(sb.Root, "missing", "x"))); // no parent
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
    }

    [Fact]
    public void Unknown_paths_subfolders_and_missing_destinations_are_refused()
    {
        using var sb = Archived(out var before);
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Dir("unrelated"), sb.Dir("x")));
        var inside = Assert.Throws<KuraException>(() => sb.Engine().Mv(Path.Join(sb.Archive, "src"), sb.Dir("x")));
        Assert.Contains("kura mv", inside.Message);
        Assert.Equal(ExitCode.Usage, Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Home, null)).Code);
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
    }

    [Fact]
    public void A_different_destination_does_not_hijack_an_unfinished_move()
    {
        using var sb = Archived(out var before);
        sb.Dir("archive2");
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("mv.copied"), copyMoves: true).Mv(sb.Archive, NewArchive(sb)));
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Archive, sb.Dir("elsewhere")));
        sb.Engine().Mv(sb.Archive, Path.Join(sb.Root, "archive2")); // the same destination, written as its parent
        AssertArchivedAt(sb, sb.Home, NewArchive(sb), before);
    }

    [Fact]
    public void Moving_is_refused_while_in_is_unfinished()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("in.copied")).In(sb.Home, sb.ArchiveParent));
        Assert.Throws<KuraException>(() => sb.Engine().Mv(sb.Home, sb.Dir("home2")));
        Assert.Equal(EntryState.InCopied, sb.ActiveEntry()!.State);
    }

    [Fact]
    public void Same_drive_moves_that_free_nothing_are_refused_by_default()
    {
        using var sb = Archived(out var before);
        var strict = new KuraEngine(sb.Store, sb.Ui, new KuraOptions { Yes = true });
        Assert.Throws<KuraException>(() => strict.Mv(sb.Home, sb.Dir("home2")));       // the junction onto the archive drive
        Assert.Throws<KuraException>(() => strict.Mv(sb.Archive, sb.Dir("archive2"))); // the archive onto the folder's drive
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
    }

    [Fact]
    public void Dry_run_moves_nothing()
    {
        using var sb = Archived(out var before);
        var dry = new KuraEngine(sb.Store, sb.Ui, new KuraOptions { DryRun = true, AllowSameVolume = true, CopyWithinVolume = true });
        Assert.Equal(Outcome.DryRun, dry.Mv(sb.Home, sb.Dir("home2")));
        Assert.Equal(Outcome.DryRun, dry.Mv(sb.Archive, sb.Dir("archive2")));
        AssertArchivedAt(sb, sb.Home, sb.Archive, before);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Join(sb.Root, "archive2")));
    }

    [Fact]
    public void In_to_another_destination_points_to_mv()
    {
        using var sb = Archived(out _);
        var ex = Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, sb.Dir("archive2")));
        Assert.Contains($"kura mv {Fs.Normalize(sb.Archive)}", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Archiving_a_folder_that_holds_another_archive_is_refused()
    {
        // Found while adding mv: the overlap check missed another entry's archive *inside* the folder being archived.
        using var sb = new Sandbox();
        sb.BuildTree();
        string other = Path.Join(sb.Dir("other"), "data2");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Join(other, "x.txt"), "x");
        sb.Engine().In(other, sb.Home); // its archive lands in home\data2
        Assert.True(File.Exists(Path.Join(sb.Home, "data2", "x.txt")));

        Assert.Throws<KuraException>(() => sb.Engine().In(sb.Home, sb.ArchiveParent));
        Assert.Null(sb.ActiveEntry());
    }

    [Fact]
    public void Cli_accepts_mv_and_move()
    {
        Assert.Equal("mv", CliArgs.Parse(["mv", @"D:\f", @"E:\"]).Command);
        Assert.Equal("move", CliArgs.Parse(["MOVE", @"F:\f", @"G:\"]).Command);
    }
}
