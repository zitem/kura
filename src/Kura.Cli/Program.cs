using System.Reflection;
using System.Text;
using System.Text.Json;
using Kura.Store;
using static Kura.Msg;

namespace Kura.Cli;

internal sealed class CliArgs
{
    public string Command { get; private set; } = "help";
    public List<string> Paths { get; } = [];
    public bool Yes, DryRun, Deep, ByLetter, Keep, Json, Full, Help, Version;
    public string? Lang;

    public static CliArgs Parse(string[] args)
    {
        var a = new CliArgs();
        bool commandSeen = false;
        for (int i = 0; i < args.Length; i++)
        {
            string s = args[i];
            switch (s)
            {
                case "-y" or "--yes": a.Yes = true; break;
                case "-n" or "--dry-run": a.DryRun = true; break;
                case "--deep": a.Deep = true; break;
                case "--by-letter": a.ByLetter = true; break;
                case "--keep": a.Keep = true; break;
                case "--json": a.Json = true; break;
                case "--full": a.Full = true; break;
                case "-h" or "--help" or "/?": a.Help = true; break;
                case "-V" or "--version": a.Version = true; break;
                case "--lang":
                    if (++i >= args.Length) throw Usage("--lang needs a value (en or ja).", "--lang には値（en か ja）が必要です。");
                    a.Lang = args[i];
                    break;
                default:
                    if (s.StartsWith("--", StringComparison.Ordinal) || (s.StartsWith('-') && s.Length == 2))
                        throw Usage($"Unknown option: {s}", $"不明なオプション: {s}");
                    if (!commandSeen) { a.Command = s.ToLowerInvariant(); commandSeen = true; }
                    else a.Paths.Add(s);
                    break;
            }
        }
        return a;
    }

    internal static KuraException Usage(string en, string ja) =>
        new(T(en, ja) + "\n" + T("Run 'kura help' for usage.", "使い方は 'kura help' で表示できます。"), ExitCode.Usage);
}

internal static class Program
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var ui = new ConsoleUi();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            if (cts.IsCancellationRequested) return; // second Ctrl+C: let the process end
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            var a = CliArgs.Parse(args);
            if (a.Lang is not null) Msg.Japanese = a.Lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
            return (int)Run(a, ui, cts.Token);
        }
        catch (KuraException e)
        {
            ui.Error(e.Message);
            return (int)e.Code;
        }
        catch (Exception e)
        {
            ui.Error(T($"Unexpected error: {e.GetType().Name}: {e.Message}\nIf an operation was running, its state is saved; 'kura ls' shows it. Please report this at https://github.com/zitem/kura/issues",
                       $"想定外のエラー: {e.GetType().Name}: {e.Message}\n処理中だった場合は状態が保存されています（'kura ls' で確認できます）。https://github.com/zitem/kura/issues へ報告してください。"));
            return (int)ExitCode.Unexpected;
        }
    }

    static ExitCode Run(CliArgs a, ConsoleUi ui, CancellationToken ct)
    {
        if (a.Version) { Console.WriteLine("kura " + VersionText()); return ExitCode.Ok; }
        if (a.Help || a.Command is "help") { Console.WriteLine(HelpText()); return ExitCode.Ok; }

        var store = new EntryStore(EntryStore.DefaultRoot());
        var engine = new KuraEngine(store, ui, new KuraOptions
        {
            Yes = a.Yes, DryRun = a.DryRun, Deep = a.Deep, KeepArchive = a.Keep,
            LinkStyle = a.ByLetter ? LinkStyle.DriveLetter : LinkStyle.VolumeGuid,
        });

        switch (a.Command)
        {
            case "in":
                Expect(a, 1, 2, "kura in <folder> <destination>");
                return Report(engine.In(a.Paths[0], a.Paths.ElementAtOrDefault(1), ct), ui);
            case "out":
                Expect(a, 1, 1, "kura out <folder>");
                return Report(engine.Out(a.Paths[0], ct), ui);
            case "mv" or "move":
                Expect(a, 1, 2, "kura mv <path> <new place>");
                return Report(engine.Mv(a.Paths[0], a.Paths.ElementAtOrDefault(1), ct), ui);
            case "abort":
                Expect(a, 1, 1, "kura abort <folder>");
                return Report(engine.Abort(a.Paths[0], ct), ui);
            case "ls" or "list":
                Expect(a, 0, 0, "kura ls");
                return PrintList(engine.List(), a.Json, ui);
            case "check":
                Expect(a, 0, 1, "kura check [<folder>]");
                var statuses = a.Paths.Count == 1
                    ? [engine.Check(a.Paths[0], a.Full, ct)]
                    : store.LoadActive().Select(e => engine.Check(e.HomePath, a.Full, ct)).ToList();
                return PrintCheck(statuses, a.Json, ui);
            default:
                throw CliArgs.Usage($"Unknown command: {a.Command}", $"不明なコマンド: {a.Command}");
        }
    }

    static void Expect(CliArgs a, int min, int max, string usage)
    {
        if (a.Paths.Count < min || a.Paths.Count > max)
            throw CliArgs.Usage($"Usage: {usage}", $"使い方: {usage}");
    }

    static ExitCode Report(Outcome outcome, ConsoleUi ui)
    {
        switch (outcome)
        {
            case Outcome.DryRun: ui.Info(T("Dry run: nothing was changed.", "試行のみ: 何も変更していません。")); break;
            case Outcome.Declined: ui.Info(T("Cancelled: nothing was changed.", "中止しました: 何も変更していません。")); break;
        }
        return ExitCode.Ok;
    }

    static ExitCode PrintList(List<EntryStatus> list, bool json, ConsoleUi ui)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(list, KuraJsonContext.Default.ListEntryStatus));
            return ExitCode.Ok;
        }
        if (list.Count == 0)
        {
            ui.Info(T("Nothing is archived.", "退避中のものはありません。"));
            return ExitCode.Ok;
        }
        string Row(string a, string b, string c, string d, string e) => $"{a,-4} {b,-15} {c,10}  {d,-30} {e}";
        Console.WriteLine(Row("", T("STATE", "状態"), T("SIZE", "サイズ"), T("FOLDER", "フォルダ"), T("ARCHIVE", "退避先")));
        foreach (var s in list)
        {
            string archive = s.ArchivePath ?? T($"(offline: \"{s.ArchiveVolumeLabel}\")", $"（未接続: \"{s.ArchiveVolumeLabel}\"）");
            Console.WriteLine(Row(s.Healthy ? "ok" : "!!", s.State.ToString(), Size(s.Summary?.Bytes ?? 0), s.HomePath, archive));
        }
        foreach (var s in list.Where(s => !s.Healthy))
            foreach (string p in s.Problems)
                ui.Warn($"{s.HomePath}: {p}");
        return ExitCode.Ok;
    }

    static ExitCode PrintCheck(List<EntryStatus> list, bool json, ConsoleUi ui)
    {
        if (json) Console.WriteLine(JsonSerializer.Serialize(list, KuraJsonContext.Default.ListEntryStatus));
        else if (list.Count == 0) ui.Info(T("Nothing is archived.", "退避中のものはありません。"));
        else
            foreach (var s in list)
            {
                ui.Info($"{(s.Healthy ? "ok" : "!!")}  {s.HomePath} → {s.ArchivePath ?? "?"}  ({s.State}, {Size(s.Summary?.Bytes ?? 0)})");
                foreach (string p in s.Problems) ui.Warn("    " + p);
            }
        return list.All(s => s.Healthy) ? ExitCode.Ok : ExitCode.Failed;
    }

    static string VersionText() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    static string HelpText() => T(
        $"""
        kura {VersionText()} — move folders to another drive, leave a link behind, bring them back later.

        Usage:
          kura in <folder> <destination>   Archive <folder> to <destination> and leave a junction.
                                           If <destination> is an existing folder, <folder> goes inside it.
          kura out <folder>                Bring an archived folder back and delete the archive copy.
          kura mv <folder> <new place>     Move the folder (its junction); the data stays in the archive.
          kura mv <archive> <new place>    Move the archive copy (same drive: rename; another drive:
                                           copy, verify, switch the junction, delete the old copy).
                                           As with in, an existing folder as <new place> means "inside it".
          kura abort <folder>              Undo an unfinished 'in', 'out' or 'mv'.
          kura ls                          List archived folders.
          kura check [<folder>]            Check links and archive drives.

        Options:
          -y, --yes        Do not ask for confirmation.
          -n, --dry-run    Show the plan only.
          --deep           Verify by comparing file contents (slow).
          --keep           out: keep the archive copy.
          --by-letter      in: link via the drive letter instead of the volume id.
          --full           check: also scan the archive.
          --json           ls/check: JSON output.
          --lang en|ja     Language (or set KURA_LANG).

        An interrupted operation is resumed by running the same command again.
        Exit codes: 0 ok, 1 failed (nothing changed), 2 usage, 3 incomplete (resume or abort), 4 unexpected error.
        """,
        $"""
        kura {VersionText()} — フォルダを別のドライブへ退避し、元の場所にリンクを残します。後で戻せます。

        使い方:
          kura in <フォルダ> <退避先>   <フォルダ> を <退避先> へ移し、元の場所にジャンクションを残す。
                                       <退避先> が既存のフォルダなら、その中に入れる。
          kura out <フォルダ>          退避したフォルダを元に戻し、退避先のコピーを削除する。
          kura mv <フォルダ> <移動先>  フォルダ（ジャンクション）を移す。中身は退避先のまま。
          kura mv <退避先> <移動先>    退避先の中身を移す（同じドライブなら改名、別のドライブなら
                                       コピー → 照合 → ジャンクション付け替え → 古いコピーを削除）。
                                       in と同じく、<移動先> が既存のフォルダならその中に入れる。
          kura abort <フォルダ>        途中で止まった in / out / mv を取り消す。
          kura ls                      退避中のフォルダを一覧する。
          kura check [<フォルダ>]      リンクと退避先ドライブを確認する。

        オプション:
          -y, --yes        確認しない。
          -n, --dry-run    計画を表示するだけ。
          --deep           照合でファイルの中身まで比較する（遅い）。
          --keep           out: 退避先のコピーを残す。
          --by-letter      in: ボリュームIDではなくドライブ文字でリンクする。
          --full           check: 退避先の中身も走査する。
          --json           ls/check: JSON で出力する。
          --lang en|ja     表示言語（環境変数 KURA_LANG でも可）。

        途中で止まった処理は、同じコマンドをもう一度実行すると再開します。
        終了コード: 0 成功、1 失敗（何も変更なし）、2 使い方の誤り、3 途中で停止（再開か取り消しが可能）、4 想定外のエラー。
        """);
}
