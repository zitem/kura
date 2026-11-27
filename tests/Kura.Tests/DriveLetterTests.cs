using Kura.FileSystem;
using Kura.Store;

namespace Kura.Tests;

/// <summary>
/// Drive letters change (Disk Management, another USB port, a new disk). Volumes are found by id, so kura's
/// records must follow. A letter change is simulated by rewriting the record as if the sandbox's volume had been
/// recorded under a drive letter that is not in use now.
/// </summary>
public class DriveLetterTests
{
    static string UnusedDrive() => "QRSTUVWXYZ".Select(c => $"{c}:\\").First(d => !Directory.Exists(d));

    static Entry Raw(Sandbox sb) => Assert.Single(sb.Store.LoadActive());

    /// <summary>Makes the record say the folder was at <paramref name="drive"/> (same path otherwise).</summary>
    static string PretendFolderWasOn(Sandbox sb, string drive, bool oldRecord = false)
    {
        var e = Raw(sb);
        string real = e.HomePath, fake = drive + real[3..];
        e.OldStagingPath = fake + e.OldStagingPath[real.Length..];
        e.NewStagingPath = fake + e.NewStagingPath[real.Length..];
        e.HomePath = fake;
        if (oldRecord) e.HomeRelativePath = null; // written before kura kept it
        sb.Store.Save(e, "test: pretend another drive letter");
        return fake;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_drive_letter_of_the_folder_is_followed(bool oldRecord)
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        string fake = PretendFolderWasOn(sb, UnusedDrive(), oldRecord);

        var status = Assert.Single(sb.Engine().List());
        Assert.Equal(Fs.Normalize(sb.Home), status.HomePath, ignoreCase: true);
        Assert.True(status.Healthy, string.Join("; ", status.Problems));

        var e = Raw(sb); // saved
        Assert.Equal(Fs.Normalize(sb.Home), e.HomePath, ignoreCase: true);
        Assert.Equal(Fs.Normalize(sb.Home)[3..], e.HomeRelativePath, ignoreCase: true);
        Assert.StartsWith(e.HomePath + ".kura-", e.OldStagingPath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(e.HomePath + ".kura-", e.NewStagingPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(fake, e.History[^1].Event, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(Outcome.Done, sb.Engine().Out(sb.Home));
        Assert.Empty(sb.Store.LoadActive());
        Assert.Equal(before, Sandbox.Snapshot(sb.Home));
    }

    [Fact]
    public void An_unfinished_in_resumes_after_the_folder_got_another_letter()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        var before = Sandbox.Snapshot(sb.Home);
        // The original is renamed to its ".old" name at this point: that path must follow the letter too.
        Assert.Throws<SimulatedCrash>(() => sb.Engine(Sandbox.CrashAt("in.aside")).In(sb.Home, sb.ArchiveParent));
        PretendFolderWasOn(sb, UnusedDrive());

        Assert.Equal(Outcome.Done, sb.Engine().In(sb.Home, null));
        var e = Raw(sb);
        Assert.Equal(EntryState.Archived, e.State);
        Assert.Equal(before, Sandbox.Snapshot(sb.Home));
        Assert.False(Fs.Exists(e.OldStagingPath));
    }

    [Fact]
    public void Ls_shows_the_new_letter_but_saves_it_only_when_no_operation_is_running()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        string fake = PretendFolderWasOn(sb, UnusedDrive());

        using (sb.Store.AcquireLock()) // another kura operation is running
        {
            Assert.Equal(Fs.Normalize(sb.Home), Assert.Single(sb.Engine().List()).HomePath, ignoreCase: true);
            Assert.Equal(fake, Raw(sb).HomePath); // not written behind the running operation's back
        }
        Assert.Single(sb.Engine().CheckAll(full: false));
        Assert.Equal(Fs.Normalize(sb.Home), Raw(sb).HomePath, ignoreCase: true);
    }

    [Fact]
    public void A_record_without_the_relative_path_gets_it_when_nothing_moved()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        var e = Raw(sb);
        e.HomeRelativePath = null;
        sb.Store.Save(e);

        Assert.True(sb.Engine().Check(sb.Home, full: false).Healthy);
        Assert.Equal(Fs.Normalize(sb.Home)[3..], Raw(sb).HomeRelativePath, ignoreCase: true);
        Assert.Equal(Fs.Normalize(sb.Home), Raw(sb).HomePath, ignoreCase: true);
    }

    [Fact]
    public void The_archive_drive_letter_is_recorded_when_it_changed()
    {
        using var sb = new Sandbox();
        sb.BuildTree();
        sb.Engine().In(sb.Home, sb.ArchiveParent);
        var e = Raw(sb);
        string actual = e.ArchiveVolume.LastMountPoint;
        e.ArchiveVolume.LastMountPoint = UnusedDrive(); // as if it had been there when last seen
        sb.Store.Save(e);

        Assert.True(Assert.Single(sb.Engine().List()).Healthy);
        Assert.Equal(actual, Raw(sb).ArchiveVolume.LastMountPoint, ignoreCase: true);
    }
}
