using Kura.FileSystem;
using Kura.Store;
using static Kura.Msg;
using S = Kura.Store.EntryState;

namespace Kura;

// ============================================================================ kura mv
//
// "kura mv <path> <new place>" works like mv: the first path names what moves.
//  - The folder's own path (the junction):  only the junction moves; the data stays where it is.
//  - The archive folder's path:             the data moves. On the same volume that is a rename; on another
//                                           volume it is the 'kura in' procedure with the old archive as the
//                                           source: copy, rename the old one aside, copy what changed, verify,
//                                           point the junction to the new copy, delete the old one.
// As with 'kura in', an existing folder as the new place means "inside it".

public sealed partial class KuraEngine
{
    public static readonly string[] LinkMoveFaultPoints = ["link.moving", "link.linked", "link.unlinked"];
    public static readonly string[] RenameFaultPoints = ["rename.planned", "rename.renamed", "rename.relinked"];
    public static readonly string[] MoveFaultPoints =
    [
        "mv.planned", "mv.copying", "mv.copying.unsaved", "mv.copied", "mv.copied.unsaved", "mv.aside", "mv.aside.unsaved",
        "mv.synced", "mv.synced.unsaved", "mv.linked",
    ];
    public static readonly string[] MoveAbortFaultPoints = ["abort.link.relinked", "abort.rename.back", "abort.mv.archive-back", "abort.mv.relinked"];

    public Outcome Mv(string fromArg, string? toArg, CancellationToken ct = default)
    {
        using var _ = _store.AcquireLock();
        string from = Fs.Normalize(fromArg);
        var e = FindEntry(from) ?? throw NotManaged(from);
        RequireNotAborting(e);
        if (e.IsMoving)
        {
            if (toArg is not null && MoveDestination(e) is { } recorded && !MatchesDestination(recorded, toArg, MoveSource(e)))
                throw new KuraException(T($"An unfinished 'kura mv' moves {MoveSource(e)} to {recorded}, not to {toArg}. Run '{MvCommand(e)}' to finish it, or 'kura abort {e.HomePath}'.",
                                          $"途中の 'kura mv' は {MoveSource(e)} を {recorded} へ移しています（{toArg} ではありません）。'{MvCommand(e)}' で完了させるか、'kura abort {e.HomePath}' で取り消してください。"));
            _ui.Info(T($"Resuming the unfinished 'kura mv' ({e.State}).", $"途中の 'kura mv' を再開します（{e.State}）。"));
            return e.State switch
            {
                S.LinkMoving => RunLinkMove(e, ct),
                S.ArchiveRenaming => RunArchiveRename(e, ct),
                _ => RunArchiveMove(e, ct),
            };
        }
        if (e.IsArchiving)
            throw new KuraException(T($"'kura in {e.HomePath}' is unfinished. Run it again to finish, or 'kura abort {e.HomePath}' to undo it.",
                                      $"'kura in {e.HomePath}' が途中です。もう一度実行して完了させるか、'kura abort {e.HomePath}' で取り消してください。"));
        if (e.IsRestoring)
            throw new KuraException(T($"'kura out {e.HomePath}' is unfinished. Run it again to finish, or 'kura abort {e.HomePath}'.",
                                      $"'kura out {e.HomePath}' が途中です。もう一度実行して完了させるか、'kura abort {e.HomePath}' で取り消してください。"));
        if (toArg is null)
            throw new KuraException(T("Specify the new place: kura mv <path> <new place>", "移動先を指定してください: kura mv <パス> <移動先>"), ExitCode.Usage);

        return from.Equals(e.HomePath, StringComparison.OrdinalIgnoreCase)
            ? PlanLinkMove(e, toArg, ct)
            : PlanArchiveMove(e, from, toArg, ct);
    }

    // ------------------------------------------------------------------------ the junction moves

    Outcome PlanLinkMove(Entry e, string toArg, CancellationToken ct)
    {
        string from = e.HomePath;
        string to = ResolveNewPlace(from, toArg);
        string archive = ArchivePath(e, ExitCode.Failed);
        if (Fs.FileId(archive) != e.ArchiveId)
            throw new KuraException(T($"{archive} is missing or is not the folder kura archived to.", $"{archive} が見つからないか、kura が退避したフォルダではありません。"));

        if (to.Equals(from, StringComparison.OrdinalIgnoreCase))
            throw new KuraException(T($"{from} is already there.", $"{from} はすでにそこにあります。"));
        // Already moved by hand (e.g. in Explorer): the junction is there, only the record is behind.
        bool adopt = Fs.IsJunctionTo(to, e.JunctionTarget);
        if (adopt) RequireNoLinkOnTheWay(to);
        else RequireNewPlace(from, to);
        if (PathRules.WhyForbidden(to) is { } why) throw new KuraException(why);
        if (Fs.IsSameOrUnder(to, archive))
            throw new KuraException(T("The new place is inside the archive folder itself.", "移動先が退避先フォルダ自身の中にあります。"));
        var volume = VolumeInfo.Of(Path.GetDirectoryName(to)!);
        if (!volume.SupportsReparsePoints)
            throw new KuraException(T($"{volume.Describe()} cannot hold junctions (NTFS or ReFS required).",
                                      $"{volume.Describe()} にはジャンクションを作れません（NTFS か ReFS が必要）。"));
        if (volume.Name == e.ArchiveVolume.Name && !_opt.AllowSameVolume)
            throw new KuraException(T($"{to} is on the archive drive itself. Use {archive} directly, or 'kura out {from}' to bring the folder back.",
                                      $"{to} は退避先と同じドライブです。{archive} を直接使うか、'kura out {from}' で戻してください。"));
        RequireNoOverlap(e.Id, to);
        foreach (string reserved in new[] { $"{to}.kura-{e.ShortId}.old", $"{to}.kura-{e.ShortId}.new" })
            if (Fs.Exists(reserved))
                throw new KuraException(T($"{reserved} already exists.", $"{reserved} はすでに存在します。"));

        _ui.Info("");
        _ui.Info(T($"  Move         {from} → {to}", $"  移動         {from} → {to}"));
        _ui.Info(T($"  Data         stays in {archive}; only the junction moves", $"  中身         {archive} のまま（ジャンクションだけを移します）"));
        _ui.Info(adopt
            ? T($"  {to} already is a junction to the archive; only kura's record is updated.",
                $"  {to} はすでに退避先を指すジャンクションなので、kura の記録を直すだけです。")
            : T($"  Steps: junction at {to} → check that it reaches the archive → remove the junction {from}",
                $"  手順: {to} にジャンクション作成 → 退避先に届くことを確認 → {from} のジャンクションを削除"));
        if (Fs.Exists(from) && !Fs.IsJunctionTo(from, e.JunctionTarget))
            _ui.Warn(T($"{from} is not kura's junction any more; it will be left as it is.", $"{from} は kura のジャンクションではなくなっているので、そのままにします。"));
        _ui.Info("");
        if (_opt.DryRun) return Outcome.DryRun;
        if (!_opt.Yes && !_ui.Confirm(T("Proceed?", "実行しますか？"))) return Outcome.Declined;

        e.NewHomePath = to;
        Advance(e, S.LinkMoving);
        return RunLinkMove(e, ct);
    }

    /// <summary>Every step looks at the disk first, so running it again after a crash simply continues.</summary>
    Outcome RunLinkMove(Entry e, CancellationToken ct)
    {
        string to = e.NewHomePath!;
        string from = e.HomePath;
        try
        {
            RequireArchive(e);
            ct.ThrowIfCancellationRequested();
            Fault("link.moving");
            if (!Fs.IsJunctionTo(to, e.JunctionTarget))
            {
                if (Fs.Exists(to))
                    throw new KuraException(T($"Something was created at {to} meanwhile. Move it away, then run '{MvCommand(e)}' again.",
                                              $"{to} に何かが作られています。どこかへ移してから、もう一度 '{MvCommand(e)}' を実行してください。"), ExitCode.Incomplete);
                _ui.Step(T($"Creating the junction {to} → {e.JunctionTarget}", $"ジャンクション作成 {to} → {e.JunctionTarget}"));
                Fs.CreateJunction(to, e.JunctionTarget);
            }
            if (Fs.FileId(to, followLinks: true) != e.ArchiveId)
            {
                Fs.RemoveEmptyDirectoryOrLink(to);
                throw new KuraException(T("The new junction does not lead to the archive folder; it was removed again.",
                                          "作ったジャンクションが退避先に届かないため、削除しました。"), ExitCode.Incomplete);
            }
            Fault("link.linked");

            if (Fs.IsJunctionTo(from, e.JunctionTarget))
            {
                _ui.Step(T($"Removing the junction {from}", $"ジャンクション {from} を削除"));
                Fs.RemoveEmptyDirectoryOrLink(from); // removes only the link
            }
            Fault("link.unlinked");

            var homeVolume = VolumeInfo.Of(Path.GetDirectoryName(to)!);
            e.HomePath = to;
            e.HomeVolumeName = homeVolume.Name;
            e.HomeRelativePath = Path.GetRelativePath(homeVolume.MountPoint, to);
            e.OldStagingPath = $"{to}.kura-{e.ShortId}.old";
            e.NewStagingPath = $"{to}.kura-{e.ShortId}.new";
            ClearMove(e);
            e.State = S.Archived;
            e.LastError = null;
            _store.Save(e, $"moved from {from}");
            _ui.Info(T($"Done. The folder is now at {to} (it points to {ArchiveDisplay(e)}).",
                       $"完了しました。フォルダは {to} に移りました（{ArchiveDisplay(e)} を指しています）。"));
            WarnMirror();
            return Outcome.Done;
        }
        catch (Exception x) { throw Interrupted(e, x, $"kura mv {from} {to}"); }
    }

    void AbortLinkMove(Entry e)
    {
        // 1. The junction back at the folder's path.
        if (!Fs.IsJunctionTo(e.HomePath, e.JunctionTarget))
        {
            if (Fs.Exists(e.HomePath)) throw InconsistentMove(e);
            _ui.Step(T($"Recreating the junction {e.HomePath}", $"ジャンクション {e.HomePath} を作り直します"));
            Fs.CreateJunction(e.HomePath, e.JunctionTarget);
        }
        Fault("abort.link.relinked");

        // 2. The new junction, if it is kura's.
        if (e.NewHomePath is { } to && Fs.IsJunctionTo(to, e.JunctionTarget))
        {
            _ui.Step(T($"Removing the junction {to}", $"ジャンクション {to} を削除"));
            Fs.RemoveEmptyDirectoryOrLink(to);
        }
        ClearMove(e);
        e.Aborting = false;
        Advance(e, S.Archived);
        _ui.Info(T($"Aborted. The folder stays at {e.HomePath}.", $"取り消しました。フォルダは {e.HomePath} のままです。"));
    }

    // ------------------------------------------------------------------------ the archive moves

    Outcome PlanArchiveMove(Entry e, string archive, string toArg, CancellationToken ct)
    {
        if (Fs.FileId(archive) != e.ArchiveId)
            throw new KuraException(T($"{archive} is not the folder kura archived to.", $"{archive} は kura が退避したフォルダではありません。"));
        if (Fs.Exists(e.HomePath) && !Fs.IsJunctionTo(e.HomePath, e.JunctionTarget))
            throw new KuraException(T($"{e.HomePath} is no longer kura's junction. Move it away first.", $"{e.HomePath} は kura のジャンクションではなくなっています。先にどこかへ移してください。"));

        string to = ResolveNewPlace(archive, toArg);
        RequireNewPlace(archive, to);
        if (Fs.IsSameOrUnder(to, archive))
            throw new KuraException(T("The new place is inside the archive folder itself.", "移動先が退避先フォルダ自身の中にあります。"));
        string parent = Path.GetDirectoryName(to)!;
        var volume = VolumeInfo.Of(parent);
        if (!volume.IsNtfsOrRefs)
            throw new KuraException(T($"The new place is on {volume.FileSystem}; NTFS or ReFS is required to keep attributes, timestamps and links.",
                                      $"移動先が {volume.FileSystem} です。属性・日時・リンクを保つには NTFS か ReFS が必要です。"));
        if (volume.Name == e.HomeVolumeName && !_opt.AllowSameVolume)
            throw new KuraException(T($"{to} is on the same drive as {e.HomePath}, which frees no space. To bring the folder back, use 'kura out {e.HomePath}'.",
                                      $"{to} は {e.HomePath} と同じドライブなので、空き容量が増えません。元に戻すなら 'kura out {e.HomePath}' を使ってください。"));
        RequireNoOverlap(e.Id, to);
        string aside = MovingAsidePath(e, archive);
        foreach (string reserved in new[] { aside, $"{to}.kura-{e.ShortId}.restoring" })
            if (Fs.Exists(reserved))
                throw new KuraException(T($"{reserved} already exists.", $"{reserved} はすでに存在します。"));

        string relative = Path.GetRelativePath(volume.MountPoint, to);
        string target = e.LinkStyle == LinkStyle.VolumeGuid ? Path.Join(volume.Name, relative) : Path.Join(volume.MountPoint, relative);
        bool rename = volume.Name == e.ArchiveVolume.Name && !_opt.CopyWithinVolume;

        TreeScan? scan = null;
        long free = VolumeInfo.FreeBytes(parent);
        _ui.Info("");
        if (rename)
        {
            _ui.Info(T($"  Move archive {archive} → {to}  (same drive: a rename)", $"  退避先を移動 {archive} → {to}（同じドライブ内なので改名だけ）"));
            _ui.Info(T($"  Steps: rename the archive folder → point the junction {e.HomePath} to it",
                       $"  手順: 退避先フォルダを改名 → ジャンクション {e.HomePath} を付け替え"));
            _ui.Info(T("  The rename fails while a program has files open inside; then nothing is changed.",
                       "  中のファイルを開いているプログラムがあると改名に失敗します。その場合は何も変えずに止まります。"));
        }
        else
        {
            _ui.Step(T($"Scanning {archive} ...", $"{archive} を調べています…"));
            scan = TreeScanner.Scan(archive, s => _ui.Progress(T("Scanning", "調査中"), s.Bytes, 0, s.Files, 0), ct);
            _ui.EndProgress();
            RequireScanOk(scan);
            long need = scan.Bytes + scan.Files * 4096 + (256L << 20);
            if (free < need)
                throw new KuraException(T($"Not enough space on {volume.MountPoint}: {Size(need)} needed, {Size(free)} free.",
                                          $"{volume.MountPoint} の空きが足りません（必要 {Size(need)}、空き {Size(free)}）。"));
            _ui.Info(T($"  Move archive {archive} → {to}  ({volume.Describe()}, {Size(free)} free)",
                       $"  退避先を移動 {archive} → {to}  （{volume.Describe()}、空き {Size(free)}）"));
            _ui.Info(T($"  Contents     {Count(scan.Files)} files, {Count(scan.Directories)} folders, {Size(scan.Bytes)}",
                       $"  内容         {Count(scan.Files)} ファイル、{Count(scan.Directories)} フォルダ、{Size(scan.Bytes)}"));
            foreach (string w in scan.Warnings) _ui.Warn(w);
            _ui.Info(T($"  Steps: copy → rename the old archive to {Path.GetFileName(aside)} → copy what changed meanwhile and verify",
                       $"  手順: コピー → 古い退避先を {Path.GetFileName(aside)} に改名 → その間の変更を再コピーして照合"));
            _ui.Info(T($"         → point the junction {e.HomePath} to {to} → delete the old archive",
                       $"        → ジャンクション {e.HomePath} を {to} に付け替え → 古い退避先を削除"));
            _ui.Info(T($"  {e.HomePath} cannot be used between the rename and the new junction (while the changes are copied and verified).",
                       $"  改名からジャンクションの付け替えまで（差分のコピーと照合の間）は、{e.HomePath} を使えません。"));
            _ui.Info(T("  Nothing is deleted before the copy has been verified. If anything fails, run the same command again to resume or 'kura abort' to undo.",
                       "  照合が済むまで何も削除しません。途中で失敗したら同じコマンドで再開、'kura abort' で取り消せます。"));
        }
        _ui.Info("");
        if (_opt.DryRun) return Outcome.DryRun;
        if (!_opt.Yes && !_ui.Confirm(T("Proceed?", "実行しますか？"))) return Outcome.Declined;

        e.NewArchiveVolume = new VolumeRecord
        {
            Name = volume.Name, Label = volume.Label, Serial = volume.Serial, FileSystem = volume.FileSystem, LastMountPoint = volume.MountPoint,
        };
        e.NewArchiveRelativePath = relative;
        e.NewJunctionTarget = target;
        if (rename)
        {
            e.NewArchiveId = e.ArchiveId; // the very same folder, renamed
            Advance(e, S.ArchiveRenaming);
            return RunArchiveRename(e, ct);
        }
        e.NewArchiveId = null;
        e.Summary = new Summary { Files = scan!.Files, Directories = scan.Directories, Bytes = scan.Bytes, Links = scan.Symlinks + scan.Junctions };
        Advance(e, S.MovePlanned);
        return RunArchiveMove(e, ct);
    }

    /// <summary>Same volume: rename the archive folder, then point the junction to the new path.</summary>
    Outcome RunArchiveRename(Entry e, CancellationToken ct)
    {
        try
        {
            string archive = ArchivePath(e, ExitCode.Incomplete);
            string target = NewArchivePath(e);
            ct.ThrowIfCancellationRequested();
            if (IsFolder(archive, e.ArchiveId))
            {
                if (Fs.Exists(target))
                    throw new KuraException(T($"Something was created at {target} meanwhile. Move it away, then run '{MvCommand(e)}' again.",
                                              $"{target} に何かが作られています。どこかへ移してから、もう一度 '{MvCommand(e)}' を実行してください。"), ExitCode.Incomplete);
                Fault("rename.planned");
                _ui.Step(T($"Renaming {archive} to {target}", $"{archive} を {target} に改名"));
                try { Directory.Move(archive, target); }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException)
                {
                    throw InUse(x, archive,
                        T($"Files in {archive} are in use (perhaps opened through {e.HomePath}) ({x.Message}).",
                          $"{archive} のファイルが使用中です（{e.HomePath} 経由で開かれているかもしれません）（{x.Message}）。"),
                        T($"Close the programs using them, then run '{MvCommand(e)}' again. Nothing was changed.",
                          $"使っているプログラムを閉じてから、もう一度 '{MvCommand(e)}' を実行してください。何も変更していません。"));
                }
            }
            else if (!IsFolder(target, e.ArchiveId)) throw InconsistentMove(e);
            Fault("rename.renamed");

            Relink(e, e.JunctionTarget, e.NewJunctionTarget!, e.ArchiveId, MvCommand(e));
            Fault("rename.relinked");

            FinishArchiveMove(e, archive);
            _ui.Info(T($"Done. {e.HomePath} now points to {ArchiveDisplay(e)}.", $"完了しました。{e.HomePath} は {ArchiveDisplay(e)} を指しています。"));
            WarnMirror();
            return Outcome.Done;
        }
        catch (Exception x) { throw Interrupted(e, x, MvCommand(e)); }
    }

    void AbortArchiveRename(Entry e)
    {
        string archive = ArchivePath(e, ExitCode.Incomplete);
        string target = NewArchivePath(e);
        if (!IsFolder(archive, e.ArchiveId))
        {
            if (!IsFolder(target, e.ArchiveId) || Fs.Exists(archive)) throw InconsistentMove(e);
            _ui.Step(T($"Renaming {target} back to {archive}", $"{target} を {archive} に戻します"));
            RenameBack(e, target, archive);
        }
        Fault("abort.rename.back");
        Relink(e, e.NewJunctionTarget!, e.JunctionTarget, e.ArchiveId, $"kura abort {e.HomePath}");
        ClearMove(e);
        e.Aborting = false;
        Advance(e, S.Archived);
        _ui.Info(T($"Aborted. {e.HomePath} still points to {ArchiveDisplay(e)}.", $"取り消しました。{e.HomePath} は引き続き {ArchiveDisplay(e)} を指しています。"));
    }

    /// <summary>Another volume: the 'kura in' procedure with the old archive as the source.</summary>
    Outcome RunArchiveMove(Entry e, CancellationToken ct)
    {
        try
        {
            ReconcileMove(e);
            // Before touching anything, make sure both folders are still the ones kura recorded.
            if (e.State is S.MovePlanned or S.MoveCopying or S.MoveCopied) RequireArchive(e);
            if (e.State is S.MoveAside or S.MoveSynced) RequireMovingAside(e);
            if (e.State is S.MoveCopying or S.MoveCopied or S.MoveAside or S.MoveSynced or S.MoveLinked) RequireNewArchive(e);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                switch (e.State)
                {
                    case S.MovePlanned:
                    {
                        string target = NewArchivePath(e);
                        Fault("mv.planned");
                        if (Fs.Exists(target))
                        {
                            // Only possible if a crash hit between creating the folder and saving its id.
                            if (!Fs.IsEmptyDirectory(target))
                                throw new KuraException(T($"{target} appeared meanwhile and is not empty.", $"{target} がいつの間にか作られていて、空ではありません。"));
                        }
                        else Fs.CreateDirectoryExclusive(target);
                        e.NewArchiveId = Fs.FileId(target) ?? throw new IOException(target);
                        Advance(e, S.MoveCopying);
                        break;
                    }
                    case S.MoveCopying:
                    {
                        string archive = RequireArchive(e), target = RequireNewArchive(e);
                        Fault("mv.copying");
                        _ui.Step(T($"Copying {archive} → {target}", $"コピー中 {archive} → {target}"));
                        Copy(e, archive, target, "mv-copy", e.Summary, finalPass: false, ct);
                        Fault("mv.copying.unsaved");
                        Advance(e, S.MoveCopied);
                        break;
                    }
                    case S.MoveCopied:
                    {
                        string archive = RequireArchive(e);
                        string aside = MovingAsidePath(e, archive);
                        Fault("mv.copied");
                        _ui.Step(T($"Renaming the old archive to {Path.GetFileName(aside)}", $"古い退避先を {Path.GetFileName(aside)} に改名"));
                        try { Directory.Move(archive, aside); }
                        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
                        {
                            throw InUse(x, archive,
                                T($"Files in {archive} are in use (perhaps opened through {e.HomePath}) ({x.Message}).",
                                  $"{archive} のファイルが使用中です（{e.HomePath} 経由で開かれているかもしれません）（{x.Message}）。"),
                                T($"Close the programs using them, then run '{MvCommand(e)}' again. Nothing was changed; the copy made so far is kept.",
                                  $"使っているプログラムを閉じてから、もう一度 '{MvCommand(e)}' を実行してください。何も変更していません。ここまでのコピーはそのまま使います。"));
                        }
                        Fault("mv.copied.unsaved");
                        Advance(e, S.MoveAside);
                        break;
                    }
                    case S.MoveAside:
                    {
                        string aside = RequireMovingAside(e), target = RequireNewArchive(e);
                        Fault("mv.aside");
                        _ui.Step(T("Copying changes made during the copy", "コピー中に変わった分を再コピー"));
                        Copy(e, aside, target, "mv-sync", null, finalPass: true, ct);
                        _ui.Step(T(_opt.Deep ? "Verifying (comparing contents)" : "Verifying", _opt.Deep ? "照合中（内容まで比較）" : "照合中"));
                        e.Summary = ToSummary(Verify(aside, target, e.Summary, ct));
                        Fault("mv.aside.unsaved");
                        Advance(e, S.MoveSynced);
                        break;
                    }
                    case S.MoveSynced:
                    {
                        RequireNewArchive(e);
                        Fault("mv.synced");
                        Relink(e, e.JunctionTarget, e.NewJunctionTarget!, e.NewArchiveId, MvCommand(e));
                        Fault("mv.synced.unsaved");
                        Advance(e, S.MoveLinked);
                        break;
                    }
                    case S.MoveLinked:
                    {
                        string target = RequireNewArchive(e); // never delete the old copy while the new one cannot be confirmed
                        string archive = TryArchivePath(e) ?? throw new KuraException(
                            T($"The old archive drive (\"{e.ArchiveVolume.Label}\", last seen as {e.ArchiveVolume.LastMountPoint}) is not connected. {e.HomePath} already uses {target}; connect the old drive and run '{MvCommand(e)}' again to delete the old copy.",
                              $"古い退避先のドライブ（\"{e.ArchiveVolume.Label}\"、前回は {e.ArchiveVolume.LastMountPoint}）が接続されていません。{e.HomePath} はすでに {target} を使っています。古いドライブを接続して、もう一度 '{MvCommand(e)}' を実行すると古いコピーを削除します。"),
                            ExitCode.Incomplete);
                        string aside = MovingAsidePath(e, archive);
                        Fault("mv.linked");
                        if (Fs.Exists(aside))
                        {
                            Flush(e.NewArchiveVolume!.Name, Path.GetDirectoryName(target)!);
                            _ui.Step(T($"Deleting the old archive {aside}", $"古い退避先 {aside} を削除"));
                            DeleteOwned(aside, e.ArchiveId, ct,
                                T($"Some files of {aside} could not be deleted. They are safe in {target}; close programs using them and run '{MvCommand(e)}' again to finish.",
                                  $"{aside} の一部を削除できませんでした。{target} に揃っているので失われてはいません。使用中のプログラムを閉じて、もう一度 '{MvCommand(e)}' を実行してください。"));
                        }
                        FinishArchiveMove(e, archive);
                        _ui.Info(T($"Done. {e.HomePath} now points to {ArchiveDisplay(e)} ({Size(e.Summary?.Bytes ?? 0)}).",
                                   $"完了しました。{e.HomePath} は {ArchiveDisplay(e)} を指しています（{Size(e.Summary?.Bytes ?? 0)}）。"));
                        WarnMirror();
                        return Outcome.Done;
                    }
                    default:
                        throw new InvalidOperationException(e.State.ToString());
                }
            }
        }
        catch (Exception x) { throw Interrupted(e, x, MvCommand(e)); }
    }

    void ReconcileMove(Entry e)
    {
        string? archive = TryArchivePath(e), target = TryNewArchivePath(e);
        if (archive is null || target is null) return; // the steps say which drive is missing
        string aside = MovingAsidePath(e, archive);
        bool oldHere = IsFolder(archive, e.ArchiveId);
        bool oldAside = IsFolder(aside, e.ArchiveId);
        bool newHere = IsFolder(target, e.NewArchiveId);
        bool linkedNew = e.NewJunctionTarget is not null && Fs.IsJunctionTo(e.HomePath, e.NewJunctionTarget);
        var before = e.State;
        e.State = e.State switch
        {
            S.MoveCopied when !oldHere && oldAside => S.MoveAside,   // crashed right after the rename
            S.MoveAside when oldHere && !oldAside => S.MoveCopied,   // renamed back by hand
            S.MoveSynced when linkedNew => S.MoveLinked,              // crashed right after relinking
            _ => e.State,
        };
        if (e.State != before) _store.Save(e, $"reconciled {before} -> {e.State}");

        bool consistent = e.State switch
        {
            S.MovePlanned => oldHere,
            S.MoveCopying or S.MoveCopied => oldHere && newHere,
            S.MoveAside or S.MoveSynced => oldAside && newHere && !linkedNew,
            S.MoveLinked => newHere && linkedNew,
            _ => true,
        };
        if (!consistent) throw InconsistentMove(e);
    }

    void AbortArchiveMove(Entry e, CancellationToken ct)
    {
        // 1. The old archive back under its own name (it was never modified, only renamed).
        string archive = ArchivePath(e, ExitCode.Incomplete);
        string aside = MovingAsidePath(e, archive);
        if (!IsFolder(archive, e.ArchiveId))
        {
            if (!IsFolder(aside, e.ArchiveId) || Fs.Exists(archive)) throw InconsistentMove(e);
            _ui.Step(T($"Renaming {Path.GetFileName(aside)} back to {archive}", $"{Path.GetFileName(aside)} を {archive} に戻します"));
            RenameBack(e, aside, archive);
        }
        Fault("abort.mv.archive-back");

        // 2. The junction back to it.
        Relink(e, e.NewJunctionTarget ?? e.JunctionTarget, e.JunctionTarget, e.ArchiveId, $"kura abort {e.HomePath}");
        Fault("abort.mv.relinked");

        // 3. The partial new copy, only if it is provably the folder kura created.
        string? target = TryNewArchivePath(e);
        if (target is null)
        {
            if (e.NewArchiveId is not null && e.NewArchiveVolume is { } v)
                _ui.Warn(T($"The drive being moved to (\"{v.Label}\") is not connected; delete {Path.Join(v.LastMountPoint, e.NewArchiveRelativePath)} there yourself later.",
                           $"移動先のドライブ（\"{v.Label}\"）が接続されていません。後で {Path.Join(v.LastMountPoint, e.NewArchiveRelativePath)} を手で削除してください。"));
        }
        else if (Fs.Exists(target))
        {
            if (e.NewArchiveId is null && Fs.IsEmptyDirectory(target))
                Fs.RemoveEmptyDirectoryOrLink(target);
            else
            {
                _ui.Step(T($"Deleting the partial copy {target}", $"途中までのコピー {target} を削除"));
                DeleteOwned(target, e.NewArchiveId, ct,
                    T($"Some files of {target} could not be deleted; the archive is back in place. Run 'kura abort {e.HomePath}' again, or delete the rest by hand.",
                      $"{target} の一部を削除できませんでした。退避先は元に戻っています。もう一度 'kura abort {e.HomePath}' を実行するか、残りを手で削除してください。"));
            }
        }
        ClearMove(e);
        e.Aborting = false;
        Advance(e, S.Archived);
        _ui.Info(T($"Aborted. {e.HomePath} still points to {ArchiveDisplay(e)}.", $"取り消しました。{e.HomePath} は引き続き {ArchiveDisplay(e)} を指しています。"));
    }

    // ------------------------------------------------------------------------ helpers

    /// <summary>The entry whose folder (junction) or archive folder is <paramref name="path"/>.</summary>
    Entry? FindEntry(string path) => Entries(save: true).FirstOrDefault(e =>
        e.HomePath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
        (TryArchivePath(e) is { } archive && archive.Equals(path, StringComparison.OrdinalIgnoreCase)));

    KuraException NotManaged(string path)
    {
        foreach (var e in Entries(save: false))
        {
            string? archive = TryArchivePath(e);
            if (archive is null && Path.Join(e.ArchiveVolume.LastMountPoint, e.ArchiveRelativePath).Equals(path, StringComparison.OrdinalIgnoreCase))
                return new(T($"The archive drive of {e.HomePath} is not connected (\"{e.ArchiveVolume.Label}\").",
                             $"{e.HomePath} の退避先ドライブが接続されていません（\"{e.ArchiveVolume.Label}\"）。"));
            if (Fs.IsSameOrUnder(path, e.HomePath) || (archive is not null && Fs.IsSameOrUnder(path, archive)))
                return new(T($"{path} is inside a folder kura manages. Only the whole folder moves: 'kura mv {e.HomePath} …' moves the junction, 'kura mv {archive ?? "<archive>"} …' the archive.",
                             $"{path} は kura が管理しているフォルダの中です。移せるのはフォルダ全体だけです: 'kura mv {e.HomePath} …' でジャンクションを、'kura mv {archive ?? "<退避先>"} …' で退避先を移します。"));
        }
        return new(T($"{path} is neither a folder kura manages nor one of their archives ('kura ls' lists them).",
                     $"{path} は kura が管理しているフォルダでも、その退避先でもありません（'kura ls' で一覧できます）。"));
    }

    /// <summary>Like mv: an existing folder (not a link) means "inside it", anything else is the exact new path.</summary>
    static string ResolveNewPlace(string from, string toArg)
    {
        string to = Fs.Normalize(toArg);
        return Directory.Exists(to) && !Fs.IsReparse(to) ? Path.Join(to, Path.GetFileName(from)) : to;
    }

    static void RequireNewPlace(string from, string to)
    {
        if (to.Equals(from, StringComparison.OrdinalIgnoreCase))
            throw new KuraException(T($"{from} is already there.", $"{from} はすでにそこにあります。"));
        if (Fs.Exists(to))
            throw new KuraException(T($"{to} already exists.", $"{to} はすでに存在します。"));
        string parent = Path.GetDirectoryName(to) ?? throw new KuraException(T($"Invalid new place: {to}", $"移動先が正しくありません: {to}"));
        if (!Directory.Exists(parent))
            throw new KuraException(T($"{parent} does not exist.", $"{parent} がありません。"));
        RequireNoLinkOnTheWay(to);
    }

    /// <summary>Refuses paths that are, contain or lie inside anything another entry uses.</summary>
    void RequireNoOverlap(string? selfId, params string[] paths)
    {
        foreach (var other in Entries(save: false))
        {
            if (other.Id == selfId) continue;
            foreach (string used in UsedPaths(other))
                foreach (string path in paths)
                    if (Fs.IsSameOrUnder(path, used) || Fs.IsSameOrUnder(used, path))
                        throw new KuraException(T($"{path} overlaps {used}, which kura uses for {other.HomePath}.",
                                                  $"{path} は、kura が {other.HomePath} のために使っている {used} と重なっています。"));
        }
    }

    static IEnumerable<string> UsedPaths(Entry e)
    {
        yield return e.HomePath;
        if (TryArchivePath(e) is { } archive) yield return archive;
        if (e.NewHomePath is { } newHome) yield return newHome;
        if (TryNewArchivePath(e) is { } newArchive) yield return newArchive;
    }

    static string MovingAsidePath(Entry e, string archivePath) => $"{archivePath}.kura-{e.ShortId}.moving";

    static string? TryNewArchivePath(Entry e) =>
        e.NewArchiveVolume is { } v && e.NewArchiveRelativePath is { } relative && VolumeInfo.FromName(v.Name) is { } volume
            ? Path.Join(volume.MountPoint, relative)
            : null;

    static string NewArchivePath(Entry e) => TryNewArchivePath(e) ?? throw new KuraException(
        T($"The drive being moved to is not connected: \"{e.NewArchiveVolume?.Label}\" (last seen as {e.NewArchiveVolume?.LastMountPoint}).",
          $"移動先のドライブが接続されていません: \"{e.NewArchiveVolume?.Label}\"（前回は {e.NewArchiveVolume?.LastMountPoint}）。"), ExitCode.Incomplete);

    /// <summary>The old archive under its ".moving" name, checked by file id.</summary>
    string RequireMovingAside(Entry e)
    {
        string path = MovingAsidePath(e, ArchivePath(e, ExitCode.Incomplete));
        if (Fs.FileId(path) != e.ArchiveId)
            throw new KuraException(T($"{path} is missing or is not the folder kura archived to. Stopped without changing anything.",
                                      $"{path} が無いか、kura が退避したフォルダではありません。何も変更せずに止めました。"), ExitCode.Incomplete);
        return path;
    }

    /// <summary>The new archive folder, checked to be the one kura created.</summary>
    static string RequireNewArchive(Entry e)
    {
        string path = NewArchivePath(e);
        if (e.NewArchiveId is null || Fs.FileId(path) != e.NewArchiveId)
            throw new KuraException(T($"{path} is missing or is not the folder kura created. Stopped without changing anything.",
                                      $"{path} が無いか、kura が作ったフォルダではありません。何も変更せずに止めました。"), ExitCode.Incomplete);
        return path;
    }

    /// <summary>
    /// Points the junction at the folder's path from <paramref name="current"/> to <paramref name="target"/> and checks
    /// that it reaches the folder with file id <paramref name="id"/>. Safe to run again: a missing junction is created.
    /// </summary>
    void Relink(Entry e, string current, string target, string? id, string rerun)
    {
        if (!Fs.IsJunctionTo(e.HomePath, target))
        {
            _ui.Step(T($"Pointing the junction {e.HomePath} to {target}", $"ジャンクション {e.HomePath} を {target} に付け替え"));
            if (Fs.IsJunctionTo(e.HomePath, current)) Fs.RemoveEmptyDirectoryOrLink(e.HomePath); // removes only the link
            else if (Fs.Exists(e.HomePath))
                throw new KuraException(T($"{e.HomePath} is no longer kura's junction. Move it away, then run '{rerun}' again.",
                                          $"{e.HomePath} が kura のジャンクションではなくなっています。どこかへ移してから、もう一度 '{rerun}' を実行してください。"), ExitCode.Incomplete);
            Fs.CreateJunction(e.HomePath, target);
        }
        if (Fs.FileId(e.HomePath, followLinks: true) != id)
        {
            Fs.RemoveEmptyDirectoryOrLink(e.HomePath);
            throw new KuraException(T("The new junction does not lead to the archive folder; it was removed again.",
                                      "作ったジャンクションが退避先に届かないため、削除しました。"), ExitCode.Incomplete);
        }
    }

    void RenameBack(Entry e, string from, string to)
    {
        try { Directory.Move(from, to); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            throw InUse(x, from,
                T($"{from} is in use and cannot be renamed back ({x.Message}).", $"{from} が使用中のため元の名前に戻せません（{x.Message}）。"),
                T($"Close the programs using it, then run 'kura abort {e.HomePath}' again.", $"使っているプログラムを閉じてから、もう一度 'kura abort {e.HomePath}' を実行してください。"));
        }
    }

    /// <summary>The archive is now the new folder: one save switches the record over.</summary>
    void FinishArchiveMove(Entry e, string from)
    {
        string oldVolume = e.ArchiveVolume.Name;
        var volume = e.NewArchiveVolume!;
        if (VolumeInfo.FromName(volume.Name) is { } mounted) volume.LastMountPoint = mounted.MountPoint;
        e.ArchiveVolume = volume;
        e.ArchiveRelativePath = e.NewArchiveRelativePath!;
        e.ArchiveAsideRelativePath = $"{e.ArchiveRelativePath}.kura-{e.ShortId}.restoring";
        e.ArchiveId = e.NewArchiveId;
        e.JunctionTarget = e.NewJunctionTarget!;
        ClearMove(e);
        e.State = S.Archived;
        e.LastError = null;
        _store.Save(e, $"archive moved from {from}");
        if (oldVolume != e.ArchiveVolume.Name) _store.ForgetMirror(e, oldVolume);
    }

    static void ClearMove(Entry e)
    {
        e.NewHomePath = null;
        e.NewArchiveVolume = null;
        e.NewArchiveRelativePath = null;
        e.NewJunctionTarget = null;
        e.NewArchiveId = null;
    }

    static string MoveSource(Entry e) =>
        e.State == S.LinkMoving ? e.HomePath : TryArchivePath(e) ?? Path.Join(e.ArchiveVolume.LastMountPoint, e.ArchiveRelativePath);

    static string? MoveDestination(Entry e) =>
        e.State == S.LinkMoving ? e.NewHomePath
        : TryNewArchivePath(e) ?? (e.NewArchiveVolume is { } v && e.NewArchiveRelativePath is { } r ? Path.Join(v.LastMountPoint, r) : null);

    /// <summary>The command that resumes an unfinished 'kura mv'.</summary>
    static string MvCommand(Entry e) => $"kura mv {MoveSource(e)} {MoveDestination(e)}";

    KuraException InconsistentMove(Entry e) => new(
        T($"What is on disk does not match kura's record for {e.HomePath} (state {e.State}). Nothing was changed.\n" +
          $"  junction: {e.HomePath}{(e.NewHomePath is null ? "" : " → " + e.NewHomePath)}\n" +
          $"  archive:  {ArchiveDisplay(e)}{(MoveDestination(e) is { } d && e.State != S.LinkMoving ? " → " + d : "")}\n" +
          $"  record:   {Path.Join(_store.EntriesDir, e.Id + ".json")}",
          $"{e.HomePath} のディスク上の状態が kura の記録（{e.State}）と一致しません。何も変更していません。\n" +
          $"  ジャンクション: {e.HomePath}{(e.NewHomePath is null ? "" : " → " + e.NewHomePath)}\n" +
          $"  退避先:         {ArchiveDisplay(e)}{(MoveDestination(e) is { } d2 && e.State != S.LinkMoving ? " → " + d2 : "")}\n" +
          $"  記録:           {Path.Join(_store.EntriesDir, e.Id + ".json")}"),
        ExitCode.Incomplete);
}
