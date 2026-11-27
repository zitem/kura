using Kura.FileSystem;
using Kura.Store;
using static Kura.Msg;
using S = Kura.Store.EntryState;

namespace Kura;

/// <summary>
/// The archive / restore state machines.
///
/// The one rule everything here follows: at every moment at least one complete copy of the data exists,
/// and a folder is deleted only when (a) another copy was verified equal to it, (b) that copy was flushed
/// to disk, and (c) the folder's file id proves it is the very folder kura recorded. Nothing is rolled back
/// automatically; when a step fails the state is saved and the user either runs the same command again
/// (resume) or <c>kura abort</c> (undo). Before the final copy of each direction the source folder is
/// renamed, which Windows refuses while any program has a file open inside it — so no program can keep
/// writing into the copy that is about to be deleted.
/// </summary>
public sealed partial class KuraEngine
{
    readonly EntryStore _store;
    readonly IKuraUi _ui;
    readonly KuraOptions _opt;

    /// <summary>Points where <see cref="KuraOptions.Fault"/> is called (tests simulate crashes there).</summary>
    public static readonly string[] InFaultPoints =
    [
        "in.planned", "in.copying", "in.copying.unsaved", "in.copied", "in.copied.unsaved", "in.aside", "in.aside.unsaved",
        "in.synced", "in.synced.unsaved", "in.linked",
    ];

    public static readonly string[] OutFaultPoints =
    [
        "out.planned", "out.copying", "out.copying.unsaved", "out.copied", "out.copied.unsaved", "out.aside", "out.aside.unsaved",
        "out.unlinked", "out.unlinked.unsaved", "out.synced", "out.synced.unsaved", "out.placed",
    ];

    public static readonly string[] AbortFaultPoints = ["abort.in.home-back", "abort.out.archive-back", "abort.out.relinked"];

    public KuraEngine(EntryStore store, IKuraUi ui, KuraOptions? options = null)
    {
        _store = store;
        _ui = ui;
        _opt = options ?? new KuraOptions();
    }

    void Fault(string point) => _opt.Fault?.Invoke(point);

    // ======================================================================== kura in

    sealed record InPlan(string Home, VolumeInfo HomeVolume, string HomeId, string ArchivePath, VolumeInfo ArchiveVolume,
                         string ArchiveRelative, string Id, TreeScan Scan, long FreeBytes);

    public Outcome In(string homeArg, string? destArg, CancellationToken ct = default)
    {
        using var _ = _store.AcquireLock();
        string home = Fs.Normalize(homeArg);
        var existing = FindByHome(home);
        if (existing is not null)
        {
            RequireNotAborting(existing);
            RequireNotMoving(existing);
            if (existing.State == S.Archived)
            {
                string? archived = TryArchivePath(existing);
                string moveHint = destArg is not null && archived is not null && !MatchesDestination(archived, destArg, home)
                    ? "\n" + T($"To move the archive there instead: kura mv {archived} {destArg}", $"退避先をそこへ移すなら: kura mv {archived} {destArg}")
                    : "";
                throw new KuraException(T($"{home} is already archived ({ArchiveDisplay(existing)}). Use 'kura out' to bring it back.",
                                          $"{home} は退避済みです（{ArchiveDisplay(existing)}）。戻すには 'kura out' を使います。") + moveHint);
            }
            if (existing.IsRestoring)
                throw new KuraException(T($"'kura out {home}' is unfinished. Run it again to finish, or 'kura abort {home}'.",
                                          $"'kura out {home}' が途中です。もう一度実行して完了させるか、'kura abort {home}' で取り消してください。"));
            if (destArg is not null && TryArchivePath(existing) is { } current && !MatchesDestination(current, destArg, home))
                throw new KuraException(T($"An unfinished 'kura in' for {home} targets {current}, not {destArg}.",
                                          $"{home} の途中の 'kura in' の退避先は {current} です（{destArg} ではありません）。"));
            _ui.Info(T($"Resuming the unfinished 'kura in' ({existing.State}).", $"途中の 'kura in' を再開します（{existing.State}）。"));
            return RunIn(existing, ct);
        }

        if (destArg is null)
            throw new KuraException(T("Specify where to archive it: kura in <folder> <destination>",
                                      "退避先を指定してください: kura in <フォルダ> <退避先>"), ExitCode.Usage);

        var plan = PlanIn(home, destArg, ct);
        ShowInPlan(plan);
        if (_opt.DryRun) return Outcome.DryRun;
        if (!_opt.Yes && !_ui.Confirm(T("Proceed?", "実行しますか？"))) return Outcome.Declined;

        string shortId = plan.Id[..8];
        var entry = new Entry
        {
            Id = plan.Id,
            State = S.InPlanned,
            HomePath = plan.Home,
            HomeVolumeName = plan.HomeVolume.Name,
            HomeRelativePath = Path.GetRelativePath(plan.HomeVolume.MountPoint, plan.Home),
            HomeId = plan.HomeId,
            OldStagingPath = $"{plan.Home}.kura-{shortId}.old",
            NewStagingPath = $"{plan.Home}.kura-{shortId}.new",
            ArchiveVolume = new VolumeRecord
            {
                Name = plan.ArchiveVolume.Name, Label = plan.ArchiveVolume.Label, Serial = plan.ArchiveVolume.Serial,
                FileSystem = plan.ArchiveVolume.FileSystem, LastMountPoint = plan.ArchiveVolume.MountPoint,
            },
            ArchiveRelativePath = plan.ArchiveRelative,
            ArchiveAsideRelativePath = $"{plan.ArchiveRelative}.kura-{shortId}.restoring",
            LinkStyle = _opt.LinkStyle,
            JunctionTarget = _opt.LinkStyle == LinkStyle.VolumeGuid
                ? Path.Join(plan.ArchiveVolume.Name, plan.ArchiveRelative)
                : Path.Join(plan.ArchiveVolume.MountPoint, plan.ArchiveRelative),
            Summary = new Summary
            {
                Files = plan.Scan.Files, Directories = plan.Scan.Directories, Bytes = plan.Scan.Bytes,
                Links = plan.Scan.Symlinks + plan.Scan.Junctions,
            },
            CreatedAt = DateTimeOffset.Now,
        };
        _store.Save(entry, "created");
        return RunIn(entry, ct);
    }

    InPlan PlanIn(string home, string destArg, CancellationToken ct)
    {
        if (!Directory.Exists(home))
            throw new KuraException(T($"{home} is not an existing folder.", $"{home} というフォルダはありません。"));
        if (Fs.IsReparse(home))
            throw new KuraException(T($"{home} is already a link.", $"{home} はすでにリンクです。"));
        RequireNoLinkOnTheWay(home);
        if (PathRules.WhyForbidden(home) is { } why) throw new KuraException(why);
        if (Fs.IsSameOrUnder(Environment.CurrentDirectory, home))
            throw new KuraException(T($"The current directory is inside {home}. cd somewhere else first.",
                                      $"カレントディレクトリが {home} の中にあります。先に別の場所へ cd してください。"));
        if (Fs.IsSameOrUnder(_store.Root, home) || (Environment.ProcessPath is { } exe && Fs.IsSameOrUnder(exe, home)))
            throw new KuraException(T($"{home} contains kura itself or its data.", $"{home} には kura 自身かそのデータが含まれています。"));

        var homeVolume = VolumeInfo.Of(home);
        if (!homeVolume.SupportsReparsePoints)
            throw new KuraException(T($"{homeVolume.Describe()} cannot hold junctions (NTFS or ReFS required).",
                                      $"{homeVolume.Describe()} にはジャンクションを作れません（NTFS か ReFS が必要）。"));

        string dest = Fs.Normalize(destArg);
        string archive = Directory.Exists(dest) ? Path.Join(dest, Path.GetFileName(home)) : dest;
        if (Fs.Exists(archive))
            throw new KuraException(T($"{archive} already exists.", $"{archive} はすでに存在します。"));
        string archiveParent = Path.GetDirectoryName(archive)
            ?? throw new KuraException(T($"Invalid destination: {destArg}", $"退避先が正しくありません: {destArg}"));
        if (!Directory.Exists(archiveParent))
            throw new KuraException(T($"{archiveParent} does not exist.", $"{archiveParent} がありません。"));
        RequireNoLinkOnTheWay(archive);

        var archiveVolume = VolumeInfo.Of(archiveParent);
        if (!archiveVolume.IsNtfsOrRefs)
            throw new KuraException(T($"The destination is {archiveVolume.FileSystem}; NTFS or ReFS is required to keep attributes, timestamps and links.",
                                      $"退避先が {archiveVolume.FileSystem} です。属性・日時・リンクを保つには NTFS か ReFS が必要です。"));
        if (archiveVolume.Name == homeVolume.Name && !_opt.AllowSameVolume)
            throw new KuraException(T("The destination is on the same drive; archiving there frees no space.",
                                      "退避先が同じドライブです。空き容量は増えません。"));
        if (Fs.IsSameOrUnder(archive, home))
            throw new KuraException(T("The destination is inside the folder being archived.", "退避先が、退避するフォルダの中にあります。"));

        // Also catches another entry's archive inside the folder being archived (it would be copied and deleted).
        RequireNoOverlap(null, home, archive);

        string id = Guid.NewGuid().ToString("N");
        foreach (string reserved in new[] { $"{home}.kura-{id[..8]}.old", $"{home}.kura-{id[..8]}.new", $"{archive}.kura-{id[..8]}.restoring" })
            if (Fs.Exists(reserved))
                throw new KuraException(T($"{reserved} already exists.", $"{reserved} はすでに存在します。"));

        _ui.Step(T($"Scanning {home} ...", $"{home} を調べています…"));
        var scan = TreeScanner.Scan(home, s => _ui.Progress(T("Scanning", "調査中"), s.Bytes, 0, s.Files, 0), ct);
        _ui.EndProgress();
        RequireScanOk(scan);

        long free = VolumeInfo.FreeBytes(archiveParent);
        long need = scan.Bytes + scan.Files * 4096 + (256L << 20);
        if (free < need)
            throw new KuraException(T($"Not enough space on {archiveVolume.MountPoint}: {Size(need)} needed, {Size(free)} free.",
                                      $"{archiveVolume.MountPoint} の空きが足りません（必要 {Size(need)}、空き {Size(free)}）。"));

        string homeId = Fs.FileId(home) ?? throw new KuraException(T($"Cannot open {home}.", $"{home} を開けません。"));
        string relative = Path.GetRelativePath(archiveVolume.MountPoint, archive);
        return new InPlan(home, homeVolume, homeId, archive, archiveVolume, relative, id, scan, free);
    }

    void ShowInPlan(InPlan p)
    {
        var s = p.Scan;
        string stagingName = $"{Path.GetFileName(p.Home)}.kura-{p.Id[..8]}.old";
        _ui.Info("");
        _ui.Info(T($"  Folder       {p.Home}", $"  対象         {p.Home}"));
        _ui.Info(T($"  Archive to   {p.ArchivePath}  ({p.ArchiveVolume.Describe()}, {Size(p.FreeBytes)} free)",
                   $"  退避先       {p.ArchivePath}  （{p.ArchiveVolume.Describe()}、空き {Size(p.FreeBytes)}）"));
        _ui.Info(T($"  Contents     {Count(s.Files)} files, {Count(s.Directories)} folders, {Size(s.Bytes)}",
                   $"  内容         {Count(s.Files)} ファイル、{Count(s.Directories)} フォルダ、{Size(s.Bytes)}"));
        if (s.Symlinks + s.Junctions > 0)
            _ui.Info(T($"  Links        {s.FileSymlinks} file symlinks, {s.DirectorySymlinks} folder symlinks, {s.Junctions} junctions (copied as links)",
                       $"  リンク       ファイル {s.FileSymlinks}、フォルダ {s.DirectorySymlinks}、ジャンクション {s.Junctions}（リンクのままコピー）"));
        if (s.ReadOnlyFiles > 0)
            _ui.Info(T($"  Read-only    {Count(s.ReadOnlyFiles)} files (kept read-only)", $"  読み取り専用 {Count(s.ReadOnlyFiles)} ファイル（属性ごとコピー）"));
        _ui.Info(T($"  Link style   {(_opt.LinkStyle == LinkStyle.VolumeGuid ? "volume id (survives drive letter changes)" : "drive letter")}",
                   $"  リンク方式   {(_opt.LinkStyle == LinkStyle.VolumeGuid ? "ボリュームID（ドライブ文字が変わっても切れない）" : "ドライブ文字")}"));
        foreach (string w in s.Warnings) _ui.Warn(w);
        _ui.Info("");
        _ui.Info(T("  Steps: copy → rename the original to " + stagingName + " → copy what changed meanwhile and verify",
                   "  手順: コピー → 元を " + stagingName + " に改名 → その間の変更を再コピーして照合"));
        _ui.Info(T($"         → junction at {p.Home} → delete the renamed original",
                   $"        → {p.Home} にジャンクション作成 → 改名した元を削除"));
        _ui.Info(T("  Nothing is deleted before the copy has been verified. If anything fails, run the same command again to resume or 'kura abort' to undo.",
                   "  照合が済むまで何も削除しません。途中で失敗したら同じコマンドで再開、'kura abort' で取り消せます。"));
        _ui.Info("");
    }

    Outcome RunIn(Entry e, CancellationToken ct)
    {
        try
        {
            ReconcileIn(e);
            // Before touching anything, make sure the archive folder is still the one kura created.
            if (e.State is S.InCopying or S.InCopied or S.InAside or S.InSynced or S.InLinked) RequireArchive(e);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                switch (e.State)
                {
                    case S.InPlanned:
                    {
                        string archive = ArchivePath(e, ExitCode.Incomplete);
                        Fault("in.planned");
                        if (Fs.Exists(archive))
                        {
                            // Only possible if a crash hit between creating the folder and saving its id.
                            if (!Fs.IsEmptyDirectory(archive))
                                throw new KuraException(T($"{archive} appeared meanwhile and is not empty.", $"{archive} がいつの間にか作られていて、空ではありません。"));
                        }
                        else Fs.CreateDirectoryExclusive(archive);
                        e.ArchiveId = Fs.FileId(archive) ?? throw new IOException(archive);
                        Advance(e, S.InCopying);
                        break;
                    }
                    case S.InCopying:
                    {
                        string archive = RequireArchive(e);
                        Fault("in.copying");
                        _ui.Step(T($"Copying {e.HomePath} → {archive}", $"コピー中 {e.HomePath} → {archive}"));
                        Copy(e, e.HomePath, archive, "in-copy", e.Summary, finalPass: false, ct);
                        Fault("in.copying.unsaved");
                        Advance(e, S.InCopied);
                        break;
                    }
                    case S.InCopied:
                    {
                        Fault("in.copied");
                        _ui.Step(T($"Renaming the original to {Path.GetFileName(e.OldStagingPath)}", $"元を {Path.GetFileName(e.OldStagingPath)} に改名"));
                        try { Directory.Move(e.HomePath, e.OldStagingPath); }
                        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
                        {
                            throw InUse(x, e.HomePath,
                                T($"{e.HomePath} is in use and cannot be renamed ({x.Message}).", $"{e.HomePath} が使用中のため改名できません（{x.Message}）。"),
                                T($"Close the programs using it (including terminals and editors opened inside it), then run 'kura in {e.HomePath}' again. The copy is kept; only changes will be copied.",
                                  $"使っているプログラム（中で開いたターミナルやエディタを含む）を閉じてから、もう一度 'kura in {e.HomePath}' を実行してください。コピー済みの分はそのまま使い、差分だけをコピーします。"));
                        }
                        Fault("in.copied.unsaved");
                        Advance(e, S.InAside);
                        break;
                    }
                    case S.InAside:
                    {
                        string archive = RequireArchive(e);
                        Fault("in.aside");
                        _ui.Step(T("Copying changes made during the copy", "コピー中に変わった分を再コピー"));
                        Copy(e, e.OldStagingPath, archive, "in-sync", null, finalPass: true, ct);
                        _ui.Step(T(_opt.Deep ? "Verifying (comparing contents)" : "Verifying", _opt.Deep ? "照合中（内容まで比較）" : "照合中"));
                        e.Summary = ToSummary(Verify(e.OldStagingPath, archive, e.Summary, ct));
                        Fault("in.aside.unsaved");
                        Advance(e, S.InSynced);
                        break;
                    }
                    case S.InSynced:
                    {
                        Fault("in.synced");
                        _ui.Step(T($"Creating the junction {e.HomePath} → {e.JunctionTarget}", $"ジャンクション作成 {e.HomePath} → {e.JunctionTarget}"));
                        if (Fs.Exists(e.HomePath))
                            throw new KuraException(T($"Something was created at {e.HomePath} meanwhile. Move it away, then run 'kura in {e.HomePath}' again.",
                                                      $"{e.HomePath} に何かが作られています。どこかへ移してから、もう一度 'kura in {e.HomePath}' を実行してください。"), ExitCode.Incomplete);
                        Fs.CreateJunction(e.HomePath, e.JunctionTarget);
                        if (Fs.FileId(e.HomePath, followLinks: true) != e.ArchiveId)
                        {
                            Fs.RemoveEmptyDirectoryOrLink(e.HomePath);
                            throw new KuraException(T("The new junction does not lead to the archive folder; it was removed again.",
                                                      "作ったジャンクションが退避先に届かないため、削除しました。"), ExitCode.Incomplete);
                        }
                        Fault("in.synced.unsaved");
                        Advance(e, S.InLinked);
                        break;
                    }
                    case S.InLinked:
                    {
                        string archive = RequireArchive(e); // never delete the original while the archive cannot be confirmed
                        Fault("in.linked");
                        Flush(e.ArchiveVolume.Name, Path.GetDirectoryName(archive)!);
                        _ui.Step(T($"Deleting the renamed original {e.OldStagingPath}", $"改名した元 {e.OldStagingPath} を削除"));
                        DeleteOwned(e.OldStagingPath, e.HomeId, ct,
                            T($"Some files of {e.OldStagingPath} could not be deleted. They are safe in the archive; close programs using them and run 'kura in {e.HomePath}' again to finish.",
                              $"{e.OldStagingPath} の一部を削除できませんでした。退避先に揃っているので失われてはいません。使用中のプログラムを閉じて、もう一度 'kura in {e.HomePath}' を実行してください。"));
                        Advance(e, S.Archived);
                        break;
                    }
                    case S.Archived:
                        _ui.Info(T($"Done. {e.HomePath} now points to {ArchiveDisplay(e)} ({Size(e.Summary?.Bytes ?? 0)}).",
                                   $"完了しました。{e.HomePath} は {ArchiveDisplay(e)} を指しています（{Size(e.Summary?.Bytes ?? 0)}）。"));
                        WarnMirror();
                        return Outcome.Done;
                    default:
                        throw new InvalidOperationException(e.State.ToString());
                }
            }
        }
        catch (Exception x) { throw Interrupted(e, x, $"kura in {e.HomePath}"); }
    }

    void ReconcileIn(Entry e)
    {
        bool homeHere = IsFolder(e.HomePath, e.HomeId);
        bool homeAside = IsFolder(e.OldStagingPath, e.HomeId);
        bool linked = Fs.IsJunctionTo(e.HomePath, e.JunctionTarget);
        var before = e.State;
        e.State = e.State switch
        {
            S.InCopying or S.InCopied when !homeHere && homeAside => S.InAside, // crashed right after the rename
            S.InAside when homeHere && !homeAside => S.InCopied,               // renamed back by hand
            S.InSynced when linked => S.InLinked,                               // crashed right after linking
            S.InLinked when !Fs.Exists(e.OldStagingPath) => S.Archived,         // crashed right after deleting
            _ => e.State,
        };
        if (e.State != before) _store.Save(e, $"reconciled {before} -> {e.State}");

        bool consistent = e.State switch
        {
            S.InPlanned or S.InCopying or S.InCopied => homeHere,
            S.InAside or S.InSynced => homeAside && !linked,
            S.InLinked => homeAside && linked,
            S.Archived => linked || !Fs.Exists(e.HomePath),
            _ => true,
        };
        if (!consistent) throw Inconsistent(e);
    }

    // ======================================================================== kura out

    public Outcome Out(string homeArg, CancellationToken ct = default)
    {
        using var _ = _store.AcquireLock();
        string home = Fs.Normalize(homeArg);
        var e = FindByHome(home)
            ?? throw new KuraException(T($"{home} is not managed by kura ('kura ls' lists what is).", $"{home} は kura の管理対象ではありません（'kura ls' で一覧できます）。"));
        RequireNotAborting(e);
        RequireNotMoving(e);
        if (e.IsArchiving)
            throw new KuraException(T($"'kura in {home}' is unfinished. Run it again to finish, or 'kura abort {home}' to undo it.",
                                      $"'kura in {home}' が途中です。もう一度実行して完了させるか、'kura abort {home}' で取り消してください。"));
        if (e.IsRestoring)
        {
            _ui.Info(T($"Resuming the unfinished 'kura out' ({e.State}).", $"途中の 'kura out' を再開します（{e.State}）。"));
            return RunOut(e, ct);
        }

        string archive = ArchivePath(e, ExitCode.Failed);
        if (Fs.FileId(archive) != e.ArchiveId)
            throw new KuraException(T($"{archive} is missing or is not the folder kura archived to.", $"{archive} が見つからないか、kura が退避したフォルダではありません。"));
        if (Fs.Exists(home) && !Fs.IsJunctionTo(home, e.JunctionTarget))
            throw new KuraException(T($"{home} is no longer kura's junction. Move it away first.", $"{home} は kura のジャンクションではなくなっています。先にどこかへ移してください。"));
        if (!Fs.Exists(home))
            _ui.Warn(T($"The junction at {home} is missing; the files will be restored there anyway.", $"{home} のジャンクションがありません。そのまま元の場所に戻します。"));
        foreach (string reserved in new[] { e.NewStagingPath, ArchiveAsidePath(e, archive) })
            if (Fs.Exists(reserved))
                throw new KuraException(T($"{reserved} already exists.", $"{reserved} はすでに存在します。"));

        _ui.Step(T($"Scanning {archive} ...", $"{archive} を調べています…"));
        var scan = TreeScanner.Scan(archive, s => _ui.Progress(T("Scanning", "調査中"), s.Bytes, 0, s.Files, 0), ct);
        _ui.EndProgress();
        RequireScanOk(scan);
        string homeParent = Path.GetDirectoryName(home)!;
        long free = VolumeInfo.FreeBytes(homeParent);
        long need = scan.Bytes + scan.Files * 4096 + (256L << 20);
        if (free < need)
            throw new KuraException(T($"Not enough space for {home}: {Size(need)} needed, {Size(free)} free.",
                                      $"{home} に戻す空きが足りません（必要 {Size(need)}、空き {Size(free)}）。"));

        _ui.Info("");
        _ui.Info(T($"  Restore      {archive} → {home}", $"  戻す         {archive} → {home}"));
        _ui.Info(T($"  Contents     {Count(scan.Files)} files, {Count(scan.Directories)} folders, {Size(scan.Bytes)} ({Size(free)} free)",
                   $"  内容         {Count(scan.Files)} ファイル、{Count(scan.Directories)} フォルダ、{Size(scan.Bytes)}（空き {Size(free)}）"));
        _ui.Info(_opt.KeepArchive
            ? T($"  Archive      kept at {archive}", $"  退避先       {archive} は残します")
            : T($"  Archive      deleted after the restored copy is verified", $"  退避先       戻したコピーを照合してから削除"));
        _ui.Info(T($"  Steps: copy to {Path.GetFileName(e.NewStagingPath)} → rename the archive folder → remove the junction",
                   $"  手順: {Path.GetFileName(e.NewStagingPath)} にコピー → 退避先フォルダを改名 → ジャンクション削除"));
        _ui.Info(T("         → copy what changed and verify → rename into place",
                   "        → 差分を再コピーして照合 → 元の名前に改名"));
        _ui.Info("");
        if (_opt.DryRun) return Outcome.DryRun;
        if (!_opt.Yes && !_ui.Confirm(T("Proceed?", "実行しますか？"))) return Outcome.Declined;

        e.KeepArchive = _opt.KeepArchive;
        e.NewStagingId = null;
        e.Summary = new Summary { Files = scan.Files, Directories = scan.Directories, Bytes = scan.Bytes, Links = scan.Symlinks + scan.Junctions };
        Advance(e, S.OutPlanned);
        return RunOut(e, ct);
    }

    Outcome RunOut(Entry e, CancellationToken ct)
    {
        try
        {
            ReconcileOut(e);
            if (e.State is S.OutCopying or S.OutCopied) RequireArchive(e);
            if (e.State is S.OutAside or S.OutUnlinked or S.OutSynced) RequireArchiveAside(e);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                switch (e.State)
                {
                    case S.OutPlanned:
                    {
                        Fault("out.planned");
                        if (Fs.Exists(e.NewStagingPath))
                        {
                            if (!Fs.IsEmptyDirectory(e.NewStagingPath))
                                throw new KuraException(T($"{e.NewStagingPath} appeared meanwhile and is not empty.", $"{e.NewStagingPath} がいつの間にか作られていて、空ではありません。"));
                        }
                        else Fs.CreateDirectoryExclusive(e.NewStagingPath);
                        e.NewStagingId = Fs.FileId(e.NewStagingPath) ?? throw new IOException(e.NewStagingPath);
                        Advance(e, S.OutCopying);
                        break;
                    }
                    case S.OutCopying:
                    {
                        string archive = RequireArchive(e);
                        Fault("out.copying");
                        _ui.Step(T($"Copying {archive} → {e.NewStagingPath}", $"コピー中 {archive} → {e.NewStagingPath}"));
                        Copy(e, archive, e.NewStagingPath, "out-copy", e.Summary, finalPass: false, ct);
                        Fault("out.copying.unsaved");
                        Advance(e, S.OutCopied);
                        break;
                    }
                    case S.OutCopied:
                    {
                        string archive = RequireArchive(e);
                        Fault("out.copied");
                        string aside = ArchiveAsidePath(e, archive);
                        _ui.Step(T($"Renaming the archive folder to {Path.GetFileName(aside)}", $"退避先フォルダを {Path.GetFileName(aside)} に改名"));
                        try { Directory.Move(archive, aside); }
                        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
                        {
                            throw InUse(x, archive,
                                T($"Files in {archive} are in use (perhaps opened through {e.HomePath}) ({x.Message}).",
                                  $"{archive} のファイルが使用中です（{e.HomePath} 経由で開かれているかもしれません）（{x.Message}）。"),
                                T($"Close the programs using them, then run 'kura out {e.HomePath}' again. Nothing was changed; the copy made so far is kept.",
                                  $"使っているプログラムを閉じてから、もう一度 'kura out {e.HomePath}' を実行してください。何も変更していません。ここまでのコピーはそのまま使います。"));
                        }
                        Fault("out.copied.unsaved");
                        Advance(e, S.OutAside);
                        break;
                    }
                    case S.OutAside:
                    {
                        Fault("out.aside");
                        _ui.Step(T($"Removing the junction {e.HomePath}", $"ジャンクション {e.HomePath} を削除"));
                        if (Fs.IsJunctionTo(e.HomePath, e.JunctionTarget))
                            Fs.RemoveEmptyDirectoryOrLink(e.HomePath); // removes only the link
                        else if (Fs.Exists(e.HomePath))
                            throw new KuraException(T($"{e.HomePath} is no longer kura's junction. Move it away, then run 'kura out {e.HomePath}' again.",
                                                      $"{e.HomePath} が kura のジャンクションではなくなっています。どこかへ移してから、もう一度 'kura out {e.HomePath}' を実行してください。"), ExitCode.Incomplete);
                        Fault("out.aside.unsaved");
                        Advance(e, S.OutUnlinked);
                        break;
                    }
                    case S.OutUnlinked:
                    {
                        string aside = RequireArchiveAside(e);
                        Fault("out.unlinked");
                        _ui.Step(T("Copying changes made during the copy", "コピー中に変わった分を再コピー"));
                        Copy(e, aside, e.NewStagingPath, "out-sync", null, finalPass: true, ct);
                        _ui.Step(T(_opt.Deep ? "Verifying (comparing contents)" : "Verifying", _opt.Deep ? "照合中（内容まで比較）" : "照合中"));
                        e.Summary = ToSummary(Verify(aside, e.NewStagingPath, e.Summary, ct));
                        Fault("out.unlinked.unsaved");
                        Advance(e, S.OutSynced);
                        break;
                    }
                    case S.OutSynced:
                    {
                        Fault("out.synced");
                        _ui.Step(T($"Renaming {Path.GetFileName(e.NewStagingPath)} to {e.HomePath}", $"{Path.GetFileName(e.NewStagingPath)} を {e.HomePath} に改名"));
                        if (Fs.Exists(e.HomePath))
                            throw new KuraException(T($"Something was created at {e.HomePath} meanwhile. Move it away, then run 'kura out {e.HomePath}' again.",
                                                      $"{e.HomePath} に何かが作られています。どこかへ移してから、もう一度 'kura out {e.HomePath}' を実行してください。"), ExitCode.Incomplete);
                        Directory.Move(e.NewStagingPath, e.HomePath);
                        Fault("out.synced.unsaved");
                        Advance(e, S.OutPlaced);
                        break;
                    }
                    case S.OutPlaced:
                    {
                        Fault("out.placed");
                        string? aside = TryArchiveAsidePath(e);
                        if (e.KeepArchive)
                        {
                            string archive = ArchivePath(e, ExitCode.Incomplete);
                            if (aside is not null && Fs.Exists(aside) && !Fs.Exists(archive))
                                Directory.Move(aside, archive);
                        }
                        else
                        {
                            aside ??= ArchiveAsidePath(e, ArchivePath(e, ExitCode.Incomplete));
                            if (Fs.Exists(aside))
                            {
                                Flush(e.HomeVolumeName, Path.GetDirectoryName(e.HomePath)!);
                                _ui.Step(T($"Deleting the archive copy {aside}", $"退避先のコピー {aside} を削除"));
                                DeleteOwned(aside, e.ArchiveId, ct,
                                    T($"Some files of {aside} could not be deleted. {e.HomePath} is complete; run 'kura out {e.HomePath}' again to finish cleaning up.",
                                      $"{aside} の一部を削除できませんでした。{e.HomePath} は揃っています。もう一度 'kura out {e.HomePath}' を実行して片付けを完了してください。"));
                            }
                        }
                        e.State = S.Restored;
                        _store.Save(e);
                        _store.Retire(e);
                        _ui.Info(e.KeepArchive
                            ? T($"Done. {e.HomePath} is back; the archive copy was kept at {ArchiveDisplay(e)}.", $"完了しました。{e.HomePath} を戻しました。退避先のコピーは {ArchiveDisplay(e)} に残しています。")
                            : T($"Done. {e.HomePath} is back ({Size(e.Summary?.Bytes ?? 0)}).", $"完了しました。{e.HomePath} を戻しました（{Size(e.Summary?.Bytes ?? 0)}）。"));
                        WarnMirror();
                        return Outcome.Done;
                    }
                    default:
                        throw new InvalidOperationException(e.State.ToString());
                }
            }
        }
        catch (Exception x) { throw Interrupted(e, x, $"kura out {e.HomePath}"); }
    }

    void ReconcileOut(Entry e)
    {
        bool linked = Fs.IsJunctionTo(e.HomePath, e.JunctionTarget);
        bool stagingHere = IsFolder(e.NewStagingPath, e.NewStagingId);
        bool placed = IsFolder(e.HomePath, e.NewStagingId);
        string? archive = TryArchivePath(e), aside = TryArchiveAsidePath(e);
        bool archiveHere = archive is not null && IsFolder(archive, e.ArchiveId);
        bool archiveAside = aside is not null && IsFolder(aside, e.ArchiveId);
        var before = e.State;
        e.State = e.State switch
        {
            S.OutCopied when !archiveHere && archiveAside => S.OutAside,                  // crashed right after renaming the archive
            S.OutAside when !Fs.Exists(e.HomePath) => S.OutUnlinked,                      // crashed right after unlinking
            S.OutUnlinked or S.OutSynced when placed && !stagingHere => S.OutPlaced,      // crashed right after the rename
            _ => e.State,
        };
        if (e.State != before) _store.Save(e, $"reconciled {before} -> {e.State}");

        bool consistent = e.State switch
        {
            S.OutPlanned => linked || !Fs.Exists(e.HomePath),
            S.OutCopying or S.OutCopied => stagingHere && (linked || !Fs.Exists(e.HomePath)),
            S.OutAside => stagingHere && (linked || !Fs.Exists(e.HomePath)),
            S.OutUnlinked or S.OutSynced => stagingHere && !Fs.Exists(e.HomePath),
            S.OutPlaced => placed,
            _ => true,
        };
        if (!consistent) throw Inconsistent(e);
    }

    // ======================================================================== kura abort

    public Outcome Abort(string homeArg, CancellationToken ct = default)
    {
        using var _ = _store.AcquireLock();
        string path = Fs.Normalize(homeArg);
        var e = FindEntry(path) // the folder's path, or its archive path
            ?? throw new KuraException(T($"{path} is not managed by kura.", $"{path} は kura の管理対象ではありません。"));
        string home = e.HomePath;
        if (!e.Aborting)
        {
            // A first abort: the state must make sense and must still be undoable.
            try
            {
                if (e.IsArchiving) ReconcileIn(e);
                else if (e.IsRestoring) ReconcileOut(e);
                else if (e.State is >= S.MovePlanned and <= S.MoveLinked) ReconcileMove(e);
            }
            catch (Exception x) { throw Interrupted(e, x, null); }

            string? refusal = e.State switch
            {
                S.Archived => T($"{home} is fully archived; there is nothing to abort. Use 'kura out' to bring it back.",
                                $"{home} は退避が完了しているので、取り消す処理はありません。戻すには 'kura out' を使います。"),
                S.InLinked => T($"The junction is already in place; finish with 'kura in {home}', then use 'kura out'.",
                                $"ジャンクションは作成済みです。'kura in {home}' で完了させてから 'kura out' を使ってください。"),
                S.OutPlaced => T($"The files are already back; finish with 'kura out {home}'.",
                                 $"ファイルはすでに戻っています。'kura out {home}' で完了させてください。"),
                S.MoveLinked => T($"The junction already leads to the new archive; finish with '{MvCommand(e)}' (and move it back with 'kura mv' if you like).",
                                  $"ジャンクションはすでに新しい退避先を指しています。'{MvCommand(e)}' で完了させてください（戻したければその後 'kura mv' で移せます）。"),
                _ => null,
            };
            if (refusal is not null) throw new KuraException(refusal);
        }

        _ui.Info(e.State switch
        {
            _ when e.IsArchiving => T($"Undo 'kura in': put {home} back in place and delete the partial archive copy.",
                                      $"'kura in' を取り消します: {home} を元の状態に戻し、途中までの退避先のコピーを削除します。"),
            _ when e.IsRestoring => T($"Undo 'kura out': put the archive folder and the junction at {home} back, and delete the partial copy {e.NewStagingPath}.",
                                      $"'kura out' を取り消します: 退避先フォルダと {home} のジャンクションを元に戻し、途中までのコピー {e.NewStagingPath} を削除します。"),
            S.LinkMoving => T($"Undo 'kura mv': keep the junction at {home} and remove the one at {e.NewHomePath}.",
                              $"'kura mv' を取り消します: ジャンクションは {home} のままにし、{e.NewHomePath} のものを削除します。"),
            S.ArchiveRenaming => T($"Undo 'kura mv': give the archive folder its old name back and point {home} to it again.",
                                   $"'kura mv' を取り消します: 退避先フォルダを元の名前に戻し、{home} のジャンクションも元に戻します。"),
            _ => T($"Undo 'kura mv': put the old archive folder and the junction at {home} back, and delete the partial copy {MoveDestination(e)}.",
                   $"'kura mv' を取り消します: 古い退避先フォルダと {home} のジャンクションを元に戻し、途中までのコピー {MoveDestination(e)} を削除します。"),
        });
        if (_opt.DryRun) return Outcome.DryRun;
        if (!_opt.Yes && !_ui.Confirm(T("Proceed?", "実行しますか？"))) return Outcome.Declined;

        try
        {
            if (!e.Aborting)
            {
                e.Aborting = true;
                _store.Save(e, "abort started");
            }
            if (e.IsArchiving) AbortIn(e, ct);
            else if (e.IsRestoring) AbortOut(e, ct);
            else if (e.State == S.LinkMoving) AbortLinkMove(e);
            else if (e.State == S.ArchiveRenaming) AbortArchiveRename(e);
            else if (e.IsMoving) AbortArchiveMove(e, ct);
            else throw new InvalidOperationException($"nothing to abort in state {e.State}");
        }
        catch (Exception x) { throw Interrupted(e, x, $"kura abort {home}"); }
        return Outcome.Done;
    }

    // Both abort procedures look only at what is on disk, so running them again after a crash is safe.

    void AbortIn(Entry e, CancellationToken ct)
    {
        // 1. The original back at its path (it was never modified, only renamed).
        if (!IsFolder(e.HomePath, e.HomeId))
        {
            if (!IsFolder(e.OldStagingPath, e.HomeId) || Fs.Exists(e.HomePath)) throw Inconsistent(e);
            _ui.Step(T($"Renaming {Path.GetFileName(e.OldStagingPath)} back to {e.HomePath}", $"{Path.GetFileName(e.OldStagingPath)} を {e.HomePath} に戻します"));
            try { Directory.Move(e.OldStagingPath, e.HomePath); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                throw InUse(x, e.OldStagingPath,
                    T($"{e.OldStagingPath} is in use and cannot be renamed back ({x.Message}).", $"{e.OldStagingPath} が使用中のため元の名前に戻せません（{x.Message}）。"),
                    T($"Close the programs using it, then run 'kura abort {e.HomePath}' again.", $"使っているプログラムを閉じてから、もう一度 'kura abort {e.HomePath}' を実行してください。"));
            }
        }
        Fault("abort.in.home-back");

        // 2. The partial archive copy, only if it is provably the folder kura created.
        string? archive = TryArchivePath(e);
        if (archive is null)
        {
            if (e.ArchiveId is not null)
                _ui.Warn(T($"The archive drive ({e.ArchiveVolume.Label}) is not connected; delete {e.ArchiveVolume.LastMountPoint}{e.ArchiveRelativePath} there yourself later.",
                           $"退避先のドライブ（{e.ArchiveVolume.Label}）が接続されていません。後で {e.ArchiveVolume.LastMountPoint}{e.ArchiveRelativePath} を手で削除してください。"));
        }
        else if (Fs.Exists(archive))
        {
            if (e.ArchiveId is null && Fs.IsEmptyDirectory(archive))
                Fs.RemoveEmptyDirectoryOrLink(archive);
            else
            {
                _ui.Step(T($"Deleting the partial copy {archive}", $"途中までのコピー {archive} を削除"));
                DeleteOwned(archive, e.ArchiveId, ct,
                    T($"Some files of {archive} could not be deleted; {e.HomePath} is back in place. Run 'kura abort {e.HomePath}' again, or delete the rest by hand.",
                      $"{archive} の一部を削除できませんでした。{e.HomePath} は元に戻っています。もう一度 'kura abort {e.HomePath}' を実行するか、残りを手で削除してください。"));
            }
        }
        e.State = S.Aborted;
        _store.Save(e);
        _store.Retire(e);
        _ui.Info(T($"Aborted. {e.HomePath} is as it was.", $"取り消しました。{e.HomePath} は元のままです。"));
    }

    void AbortOut(Entry e, CancellationToken ct)
    {
        // 1. The archive folder back under its own name.
        string archive = ArchivePath(e, ExitCode.Incomplete);
        string aside = ArchiveAsidePath(e, archive);
        if (!IsFolder(archive, e.ArchiveId))
        {
            if (!IsFolder(aside, e.ArchiveId) || Fs.Exists(archive)) throw Inconsistent(e);
            _ui.Step(T($"Renaming {Path.GetFileName(aside)} back to {archive}", $"{Path.GetFileName(aside)} を {archive} に戻します"));
            try { Directory.Move(aside, archive); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                throw InUse(x, aside,
                    T($"{aside} is in use and cannot be renamed back ({x.Message}).", $"{aside} が使用中のため元の名前に戻せません（{x.Message}）。"),
                    T($"Close the programs using it, then run 'kura abort {e.HomePath}' again.", $"使っているプログラムを閉じてから、もう一度 'kura abort {e.HomePath}' を実行してください。"));
            }
        }
        Fault("abort.out.archive-back");

        // 2. The junction back at the home path.
        if (!Fs.IsJunctionTo(e.HomePath, e.JunctionTarget))
        {
            if (Fs.Exists(e.HomePath)) throw Inconsistent(e);
            _ui.Step(T($"Recreating the junction {e.HomePath}", $"ジャンクション {e.HomePath} を作り直します"));
            Fs.CreateJunction(e.HomePath, e.JunctionTarget);
        }
        Fault("abort.out.relinked");

        // 3. The partial restored copy, only if it is provably the folder kura created.
        if (Fs.Exists(e.NewStagingPath))
        {
            if (e.NewStagingId is null && Fs.IsEmptyDirectory(e.NewStagingPath))
                Fs.RemoveEmptyDirectoryOrLink(e.NewStagingPath);
            else
            {
                _ui.Step(T($"Deleting the partial copy {e.NewStagingPath}", $"途中までのコピー {e.NewStagingPath} を削除"));
                DeleteOwned(e.NewStagingPath, e.NewStagingId, ct,
                    T($"Some files of {e.NewStagingPath} could not be deleted; the archive is intact. Run 'kura abort {e.HomePath}' again, or delete the rest by hand.",
                      $"{e.NewStagingPath} の一部を削除できませんでした。退避先は無事です。もう一度 'kura abort {e.HomePath}' を実行するか、残りを手で削除してください。"));
            }
        }
        e.NewStagingId = null;
        e.Aborting = false;
        Advance(e, S.Archived);
        _ui.Info(T($"Aborted. {e.HomePath} still points to the archive.", $"取り消しました。{e.HomePath} は引き続き退避先を指しています。"));
    }

    // ======================================================================== kura ls / check

    public List<EntryStatus> List() => EntriesForReading().Select(e => Inspect(e, false, default)).ToList();

    public EntryStatus Check(string homeArg, bool full, CancellationToken ct = default)
    {
        string home = Fs.Normalize(homeArg);
        var e = EntriesForReading().FirstOrDefault(x => x.HomePath.Equals(home, StringComparison.OrdinalIgnoreCase))
            ?? throw new KuraException(T($"{home} is not managed by kura ('kura ls' lists what is).", $"{home} は kura の管理対象ではありません（'kura ls' で一覧できます）。"));
        return Inspect(e, full, ct);
    }

    public List<EntryStatus> CheckAll(bool full, CancellationToken ct = default) =>
        EntriesForReading().Select(e => Inspect(e, full, ct)).ToList();

    EntryStatus Inspect(Entry e, bool full, CancellationToken ct)
    {
        var status = new EntryStatus
        {
            Id = e.Id, State = e.State, HomePath = e.HomePath, ArchiveVolumeLabel = e.ArchiveVolume.Label,
            Summary = e.Summary, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt,
        };
        string? archive = TryArchivePath(e);
        status.ArchiveOnline = archive is not null;
        status.ArchivePath = archive;
        var problems = status.Problems;

        if (e.State != S.Archived)
            problems.Add(e.Aborting
                ? T($"an abort was interrupted: run 'kura abort {e.HomePath}' again", $"取り消しが途中で止まっています。もう一度 'kura abort {e.HomePath}' を実行してください")
                : e.IsMoving
                    ? T($"unfinished 'kura mv' ({e.State}): run '{MvCommand(e)}' to resume, or 'kura abort {e.HomePath}'",
                        $"'kura mv' が途中です（{e.State}）。'{MvCommand(e)}' で再開するか、'kura abort {e.HomePath}' で取り消してください")
                    : T($"unfinished operation ({e.State}): run the same command again to resume, or 'kura abort {e.HomePath}'",
                        $"処理が途中です（{e.State}）。同じコマンドで再開するか、'kura abort {e.HomePath}' で取り消してください"));
        else
        {
            if (!Fs.IsJunctionTo(e.HomePath, e.JunctionTarget))
                problems.Add(T($"the junction at {e.HomePath} is missing or was changed", $"{e.HomePath} のジャンクションが無いか、変更されています"));
            if (archive is null)
                problems.Add(T($"the archive drive is not connected (\"{e.ArchiveVolume.Label}\", last seen as {e.ArchiveVolume.LastMountPoint})",
                               $"退避先のドライブが接続されていません（\"{e.ArchiveVolume.Label}\"、前回は {e.ArchiveVolume.LastMountPoint}）"));
            else if (Fs.FileId(archive) != e.ArchiveId)
                problems.Add(T($"{archive} is missing or is not the folder kura archived to", $"{archive} が無いか、kura が退避したフォルダではありません"));
            else if (Fs.FileId(e.HomePath, followLinks: true) != e.ArchiveId)
                problems.Add(T($"{e.HomePath} does not lead to {archive} (drive letter changed?)", $"{e.HomePath} から {archive} に届きません（ドライブ文字が変わった？）"));
            else if (full)
            {
                var scan = TreeScanner.Scan(archive, null, ct);
                if (scan.Blockers.Count > 0) problems.AddRange(scan.Blockers);
                if (e.Summary is { } sum && (sum.Files != scan.Files || sum.Bytes != scan.Bytes))
                    _ui.Info(T($"  note: contents changed since archiving ({Count(sum.Files)} → {Count(scan.Files)} files, {Size(sum.Bytes)} → {Size(scan.Bytes)})",
                               $"  メモ: 退避後に中身が変わっています（{Count(sum.Files)} → {Count(scan.Files)} ファイル、{Size(sum.Bytes)} → {Size(scan.Bytes)}）"));
            }
        }
        status.Healthy = problems.Count == 0;
        return status;
    }

    // ======================================================================== helpers

    static bool IsFolder(string path, string? id) =>
        id is not null && Directory.Exists(path) && !Fs.IsReparse(path) && Fs.FileId(path) == id;

    static void RequireNotAborting(Entry e)
    {
        if (e.Aborting)
            throw new KuraException(T($"An abort of {e.HomePath} was interrupted. Run 'kura abort {e.HomePath}' again to finish it.",
                                      $"{e.HomePath} の取り消しが途中で止まっています。もう一度 'kura abort {e.HomePath}' を実行して完了させてください。"));
    }

    static void RequireNotMoving(Entry e)
    {
        if (e.IsMoving)
            throw new KuraException(T($"'kura mv' is unfinished for {e.HomePath}. Run '{MvCommand(e)}' to finish it, or 'kura abort {e.HomePath}' to undo it.",
                                      $"{e.HomePath} の 'kura mv' が途中です。'{MvCommand(e)}' で完了させるか、'kura abort {e.HomePath}' で取り消してください。"));
    }

    static void RequireNoLinkOnTheWay(string path)
    {
        for (string? p = Path.GetDirectoryName(path); p is not null; p = Path.GetDirectoryName(p))
            if (Fs.IsReparse(p))
                throw new KuraException(T($"{path} goes through the link {p}. Use the real path instead.",
                                          $"{path} はリンク {p} を経由しています。実際のパスを指定してください。"));
    }

    static void RequireScanOk(TreeScan scan)
    {
        if (scan.Blockers.Count > 0)
            throw new KuraException(T("These cannot be moved safely:", "安全に移動できないものがあります:") + "\n  " + string.Join("\n  ", scan.Blockers));
        if (scan.Symlinks > 0 && !Environment.IsPrivilegedProcess)
            throw new KuraException(T($"The folder contains {scan.Symlinks} symbolic link(s); copying them as links needs administrator rights. Run kura from an elevated terminal.",
                                      $"シンボリックリンクが {scan.Symlinks} 個あります。リンクのままコピーするには管理者権限が必要です。管理者として開いたターミナルで実行してください。"));
    }

    static bool MatchesDestination(string archive, string destArg, string home)
    {
        string dest = Fs.Normalize(destArg);
        return archive.Equals(dest, StringComparison.OrdinalIgnoreCase) ||
               archive.Equals(Path.Join(dest, Path.GetFileName(home)), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Current path of the archive folder, or null if its volume is not mounted.</summary>
    static string? TryArchivePath(Entry e)
    {
        var volume = VolumeInfo.FromName(e.ArchiveVolume.Name);
        return volume is null ? null : Path.Join(volume.MountPoint, e.ArchiveRelativePath);
    }

    static string? TryArchiveAsidePath(Entry e)
    {
        var volume = VolumeInfo.FromName(e.ArchiveVolume.Name);
        return volume is null ? null : Path.Join(volume.MountPoint, e.ArchiveAsideRelativePath);
    }

    static string ArchiveAsidePath(Entry e, string archivePath) =>
        archivePath[..^e.ArchiveRelativePath.Length] + e.ArchiveAsideRelativePath;

    static string ArchiveDisplay(Entry e) =>
        TryArchivePath(e) ?? $"{e.ArchiveVolume.LastMountPoint}{e.ArchiveRelativePath} (\"{e.ArchiveVolume.Label}\")";

    string ArchivePath(Entry e, ExitCode code)
    {
        string path = TryArchivePath(e) ?? throw new KuraException(
            T($"The archive drive is not connected: \"{e.ArchiveVolume.Label}\" ({e.ArchiveVolume.FileSystem}, serial {e.ArchiveVolume.Serial:X8}, last seen as {e.ArchiveVolume.LastMountPoint}).",
              $"退避先のドライブが接続されていません: \"{e.ArchiveVolume.Label}\"（{e.ArchiveVolume.FileSystem}、シリアル {e.ArchiveVolume.Serial:X8}、前回は {e.ArchiveVolume.LastMountPoint}）。"), code);
        string mount = path[..^e.ArchiveRelativePath.Length];
        if (!mount.Equals(e.ArchiveVolume.LastMountPoint, StringComparison.OrdinalIgnoreCase))
        {
            e.ArchiveVolume.LastMountPoint = mount;
            _store.Save(e, $"archive volume now at {mount}");
        }
        return path;
    }

    /// <summary>The archive folder, checked to be the one kura created.</summary>
    string RequireArchive(Entry e)
    {
        string path = ArchivePath(e, ExitCode.Incomplete);
        if (Fs.FileId(path) != e.ArchiveId)
            throw new KuraException(T($"{path} is missing or is not the folder kura created. Stopped without changing anything.",
                                      $"{path} が無いか、kura が作ったフォルダではありません。何も変更せずに止めました。"), ExitCode.Incomplete);
        return path;
    }

    /// <summary>The archive folder under its ".restoring" name during 'kura out', checked by file id.</summary>
    string RequireArchiveAside(Entry e)
    {
        string path = ArchiveAsidePath(e, ArchivePath(e, ExitCode.Incomplete));
        if (Fs.FileId(path) != e.ArchiveId)
            throw new KuraException(T($"{path} is missing or is not the folder kura archived to. Stopped without changing anything.",
                                      $"{path} が無いか、kura が退避したフォルダではありません。何も変更せずに止めました。"), ExitCode.Incomplete);
        return path;
    }

    void Copy(Entry e, string from, string to, string phase, Summary? totals, bool finalPass, CancellationToken ct)
    {
        string log = Path.Join(_store.LogsDir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{e.ShortId}-{phase}.log");
        string label = T("Copying", "コピー中");
        var result = Robocopy.Sync(from, to, log, unbuffered: finalPass,
            (files, bytes) => _ui.Progress(label, bytes, totals?.Bytes ?? 0, files, totals?.Files ?? 0), ct);
        _ui.EndProgress();
        if (!result.Succeeded)
            throw new KuraException(T($"robocopy reported failures (exit code {result.ExitCode}). See the log: {log}",
                                      $"robocopy がエラーを報告しました（終了コード {result.ExitCode}）。ログ: {log}"), ExitCode.Incomplete);
    }

    CompareResult Verify(string original, string copy, Summary? totals, CancellationToken ct)
    {
        string label = T("Verifying", "照合中");
        var result = TreeComparer.Compare(original, copy, _opt.Deep,
            r => _ui.Progress(label, r.Bytes, totals?.Bytes ?? 0, r.Files, totals?.Files ?? 0), ct);
        _ui.EndProgress();
        if (!result.Equal)
            throw new KuraException(T("The copy does not match the original (nothing was deleted):", "コピーが元と一致しません（何も削除していません）:") +
                                    "\n  " + string.Join("\n  ", result.Differences), ExitCode.Incomplete);
        return result;
    }

    static Summary ToSummary(CompareResult r) =>
        new() { Files = r.Files, Directories = r.Directories, Bytes = r.Bytes, Links = r.Links };

    /// <summary>Makes the verified copy durable on its volume before the other copy is deleted.</summary>
    void Flush(string volumeName, string writableDirOnVolume)
    {
        var volume = VolumeInfo.FromName(volumeName)
            ?? throw new KuraException(T("The drive holding the copy is not connected.", "コピーのあるドライブが接続されていません。"), ExitCode.Incomplete);
        _ui.Step(T("Flushing the copy to disk", "コピーをディスクに書き込み確定"));
        Fs.FlushVolume(volume, writableDirOnVolume);
    }

    /// <summary>Deletes a folder kura recorded, after proving by file id that it is that folder.</summary>
    void DeleteOwned(string path, string? expectedId, CancellationToken ct, string partialFailureMessage)
    {
        if (!Fs.Exists(path)) return;
        if (expectedId is null || Fs.IsReparse(path) || Fs.FileId(path) != expectedId)
            throw new KuraException(T($"Refusing to delete {path}: it is not the folder kura recorded.",
                                      $"{path} は kura が記録したフォルダではないため、削除しません。"), ExitCode.Incomplete);
        string label = T("Deleting", "削除中");
        var errors = SafeDelete.DeleteTree(path, n => _ui.Progress(label, 0, 0, n, 0), ct);
        _ui.EndProgress();
        if (errors.Count > 0)
            throw new KuraException(partialFailureMessage + "\n  " + string.Join("\n  ", errors.Take(10)) +
                                    (errors.Count > 10 ? $"\n  … (+{errors.Count - 10})" : "") + WhoHasOpen(path), ExitCode.Incomplete);
    }

    /// <summary>A rename Windows refused: the problem, which programs have something open inside, what to do next.</summary>
    KuraException InUse(Exception x, string folder, string problem, string next) =>
        new(problem + WhoHasOpen(folder) + "\n" + next, ExitCode.Incomplete, x);

    /// <summary>Lines naming the programs that have files or folders open inside <paramref name="folder"/>.</summary>
    string WhoHasOpen(string folder)
    {
        if (!Fs.Exists(folder)) return "";
        _ui.Step(T("Looking for programs that have something open inside it", "中を開いているプログラムを探しています"));
        OpenHandleReport report;
        try { report = OpenHandles.Under(folder, TimeSpan.FromSeconds(30)); }
        catch (Exception x) when (x is not OutOfMemoryException) { return ""; } // only an explanation: never hide the real error
        var lines = new List<string>();
        if (report.Holders.Count > 0)
        {
            lines.Add(T("These programs have files or folders open inside it:", "次のプログラムが中のファイルやフォルダを開いています:"));
            foreach (var h in report.Holders.Take(8))
            {
                string more = h.Paths.Count > 1 ? T($"  (+{h.Paths.Count - 1} more)", $"  ほか {h.Paths.Count - 1} 件") : "";
                lines.Add($"  {h.ProcessName} (PID {h.ProcessId})  {h.Paths[0]}{more}");
                if (HolderHint(h.ProcessName) is { } hint) lines.Add("      → " + hint);
            }
            if (report.Holders.Count > 8) lines.Add($"  … (+{report.Holders.Count - 8})");
        }
        else
        {
            lines.Add(T("No program with something open inside it was found. Common causes: Explorer (restart it in Task Manager), " +
                        "TortoiseSVN/TortoiseGit's status cache (TSVNCache.exe / TGitCache.exe), a virus scan or the search indexer (wait a little).",
                        "中を開いているプログラムは見つかりませんでした。よくある原因: エクスプローラー（タスクマネージャーで再起動）、" +
                        "TortoiseSVN / TortoiseGit の状態キャッシュ（TSVNCache.exe / TGitCache.exe）、ウイルス対策や検索インデクサーのスキャン（少し待つ）。"));
            if (report.ProcessesNotInspected > 0 && !Environment.IsPrivilegedProcess)
                lines.Add(T($"{report.ProcessesNotInspected} programs of other users or services were not inspected; run kura as administrator to include them.",
                            $"他のユーザーやサービスの {report.ProcessesNotInspected} 個のプログラムは調べていません。管理者として実行すると含めて調べます。"));
        }
        if (!report.Complete) lines.Add(T("(The search did not finish; the list may be incomplete.)", "（調べきれなかったため、一覧は不完全かもしれません。）"));
        return "\n" + string.Join("\n", lines);
    }

    static string? HolderHint(string processName) => processName.ToLowerInvariant() switch
    {
        "explorer" => T("Explorer: close windows showing the folder, or restart \"Windows Explorer\" in Task Manager.",
                        "エクスプローラー: そのフォルダを表示しているウィンドウを閉じるか、タスクマネージャーで「エクスプローラー」を再起動してください。"),
        "tsvncache" or "tgitcache" => T("TortoiseSVN/TortoiseGit status cache: end it in Task Manager (it starts again by itself when needed).",
                                        "TortoiseSVN / TortoiseGit の状態キャッシュ: タスクマネージャーで終了してください（必要になれば自動で起動します）。"),
        "searchindexer" or "searchprotocolhost" or "searchfilterhost" => T("Windows Search indexing: wait a little, then try again.",
                                                                            "Windows Search の索引作成: 少し待ってからやり直してください。"),
        _ => null,
    };

    void Advance(Entry e, S state)
    {
        e.State = state;
        e.LastError = null;
        _store.Save(e);
    }

    KuraException Inconsistent(Entry e) => new(
        T($"What is on disk does not match kura's record for {e.HomePath} (state {e.State}). Nothing was changed.\n" +
          $"  original:  {e.HomePath} / {e.OldStagingPath}\n  restoring: {e.NewStagingPath}\n  record:    {Path.Join(_store.EntriesDir, e.Id + ".json")}",
          $"{e.HomePath} のディスク上の状態が kura の記録（{e.State}）と一致しません。何も変更していません。\n" +
          $"  元:     {e.HomePath} / {e.OldStagingPath}\n  戻し先: {e.NewStagingPath}\n  記録:   {Path.Join(_store.EntriesDir, e.Id + ".json")}"),
        ExitCode.Incomplete);

    /// <summary>Saves the error into the entry and turns it into a message that says how to continue.</summary>
    Exception Interrupted(Entry e, Exception x, string? resumeCommand)
    {
        if (x is not (KuraException or IOException or UnauthorizedAccessException or OperationCanceledException))
            return x; // programming errors and simulated crashes propagate unchanged
        string message = x is OperationCanceledException ? T("Cancelled.", "中断しました。") : x.Message;
        try
        {
            if (e.State is not (S.Restored or S.Aborted))
            {
                e.LastError = message;
                _store.Save(e, "error: " + message);
            }
        }
        catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException) { }

        if (resumeCommand is null)
            return x as KuraException ?? new KuraException(message, ExitCode.Incomplete, x);
        string hint = e.State is S.Archived or S.Restored or S.Aborted ? ""
            : resumeCommand.StartsWith("kura abort", StringComparison.Ordinal)
                ? "\n" + T($"State saved ({e.State}). Fix the problem, then run '{resumeCommand}' again.",
                           $"状態を保存しました（{e.State}）。問題を解決してから、もう一度 '{resumeCommand}' を実行してください。")
                : "\n" + T($"State saved ({e.State}). Resume: '{resumeCommand}'   Undo: 'kura abort {e.HomePath}'",
                           $"状態を保存しました（{e.State}）。再開: '{resumeCommand}'   取り消し: 'kura abort {e.HomePath}'");
        return new KuraException(message + hint, ExitCode.Incomplete, x);
    }

    void WarnMirror()
    {
        if (_store.MirrorError is { } err)
            _ui.Warn(T($"Could not write kura's record onto the archive drive ({err}). The local record is fine.",
                       $"退避先ドライブへの記録の写しを書けませんでした（{err}）。手元の記録は問題ありません。"));
    }
}
