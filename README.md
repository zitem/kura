# kura

[日本語](README.ja.md)

**kura** (蔵, "storehouse") moves a folder to another drive, leaves a link in its place, and brings it back later — without ever putting your data at risk on the way.

```powershell
kura in  D:\f F:\     # move D:\f to F:\f and leave a junction at D:\f
kura ls               # what is archived, and is it healthy?
kura mv  F:\f G:\     # later: move the archive to another drive (or: kura mv D:\f E:\f moves the folder)
kura out D:\f         # bring it back
```

Programs keep using `D:\f` as before; the files just live on `F:` now. Typical uses: free space on a fast SSD by parking rarely used folders on a big slow disk, or move a large program folder off `C:`.

> **Status: alpha.** It is tested (see below), but it moves your data. Keep a backup of anything you cannot lose.

## Why another tool?

Tools such as FreeMove popularised "move and leave a link". kura keeps the idea and is built around one rule:

**At every moment at least one complete copy of your data exists, and nothing is deleted until the other copy has been verified.**

Concretely:

- **Copy, verify, then delete.** The copy is made with Windows' own `robocopy`; afterwards the two trees are compared entry by entry (names, sizes, timestamps, attributes, link targets — or full contents with `--deep`). Only then is the original deleted.
- **Every step is recorded.** If the power fails, the drive is unplugged or you press Ctrl+C, running the same command again continues where it stopped; `kura abort` undoes it instead. Nothing is rolled back automatically behind your back.
- **It only deletes what it created.** Before deleting a folder, kura checks its NTFS file id against its record, so it never deletes a folder that merely has the same name.
- **Read-only files, hidden files, junctions and symlinks survive.** Links inside the folder are copied as links, never followed. Read-only files (e.g. `.git/objects`) are deleted correctly — in FreeMove this exact case could delete data on both sides during a failed restore.
- **Drive letters may change.** The junction points at the archive volume's id (`\\?\Volume{…}`), not at `F:`, and kura's records find both drives by their volume ids: if the folder's drive or the archive drive gets another letter, nothing needs to be done (`kura ls` shows the new paths). Use `--by-letter` if a program insists on a letter; such a junction breaks when the archive's letter changes.
- **Changes made during a long copy are not lost.** After the first copy the original is renamed (which fails if anything still has it open), then what changed meanwhile is copied again before verifying.

## Install

Download `kura.exe` from [Releases](../../releases) (x64 or ARM64) and put it somewhere on your `PATH`. It is a single native executable — no .NET runtime needed. Windows 10/11.

From source (needs the .NET 11 SDK and the Visual Studio C++ build tools): `./scripts/install.ps1 -AddToPath` runs the tests, builds the native executable and installs it to `%LOCALAPPDATA%\Programs\kura`.

## Usage

```
kura in <folder> <destination>   Archive <folder> to <destination> and leave a junction.
                                 If <destination> is an existing folder, <folder> goes inside it.
kura out <folder>                Bring an archived folder back and delete the archive copy.
kura mv <folder> <new place>     Move the folder (its junction); the data stays in the archive.
kura mv <archive> <new place>    Move the archive copy (same drive: rename; another drive: copy,
                                 verify, switch the junction, delete the old copy).
kura abort <folder>              Undo an unfinished 'in', 'out' or 'mv'.
kura ls                          List archived folders.
kura check [<folder>]            Check links and archive drives (--full also scans the archive).

-y, --yes        Do not ask for confirmation.
-n, --dry-run    Show the plan only.
--deep           Verify by comparing file contents (slow).
--keep           out: keep the archive copy.
--by-letter      in: link via the drive letter instead of the volume id.
--json           ls/check: JSON output.
--lang en|ja     Language (or set KURA_LANG).
```

Every command shows its plan and asks before changing anything.

### What `kura in D:\f F:\` does

1. Copies `D:\f` → `F:\f` (`D:\f` stays usable meanwhile).
2. Renames `D:\f` to `D:\f.kura-xxxxxxxx.old`. If a program still uses the folder, kura stops here and names the programs that have something open inside it; close them and run the command again.
3. Copies what changed during step 1, then verifies `F:\f` against the original.
4. Creates the junction `D:\f` → `F:\f`.
5. Deletes `D:\f.kura-xxxxxxxx.old`.

`kura out D:\f` is the mirror image: copy back to `D:\f.kura-xxxxxxxx.new`, remove the junction, copy what changed, verify, rename into place, delete `F:\f`.

### Moving things later: `kura mv`

Like `mv`, the first path says what moves, and an existing folder as the new place means "inside it":

```powershell
kura mv D:\f E:\work\      # the folder moves to E:\work\f: only the junction, the data stays in F:\f
kura mv F:\f G:\           # the archive moves to G:\f; D:\f works as before afterwards
kura mv F:\f F:\old\       # within one drive the archive is just renamed
```

- **Moving the folder** creates the new junction, checks that it reaches the archive, then removes the old one. If you already moved the junction yourself (say, in Explorer), `kura mv` only updates its record.
- **Moving the archive** within a drive is a rename plus a new junction. To another drive it is the `kura in` procedure with the old archive as the source: copy, rename the old copy aside, copy what changed, verify, point the junction to the new copy, delete the old one. No free space is needed on the folder's own drive, and the folder can't be used only between that rename and the new junction.
- Interrupted? Run the same command again (or just `kura mv <path>`) to resume, or `kura abort <folder>` to undo.

### When the folder is "in use"

Windows refuses to rename a folder while any program has a file or folder inside it open. kura then lists those programs (it finds your own programs without elevation; run it as administrator to include services and other users). The usual ones:

- **Explorer** — a window showing the folder, a preview, or a leftover handle. Close the window, or restart "Windows Explorer" in Task Manager.
- **TortoiseSVN / TortoiseGit** status cache (`TSVNCache.exe`, `TGitCache.exe`) — end it in Task Manager; it starts again by itself.
- A terminal or editor opened inside the folder.
- A virus scan or the search indexer — wait a little.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Done |
| 1 | Failed before changing anything (precheck, declined, invalid input) |
| 2 | Usage error |
| 3 | Stopped part-way; state saved — run the same command to resume, or `kura abort` |
| 4 | Unexpected error (please report it); `kura ls` shows whether an operation was left unfinished |

## Limits (v0.1)

- Folders only, on local NTFS/ReFS volumes. Source and destination must be on different volumes.
- Refused: drive roots and Windows system folders, OneDrive folders, cloud placeholder files, EFS-encrypted files, folders reached through another link.
- Symbolic links inside the folder can only be recreated with administrator rights (junctions need none). kura tells you when this applies.
- Hard links inside the folder are copied as separate files.
- Permissions (ACLs) are not copied; files take the permissions of the folder they are copied into, as with a normal copy.
- Only one kura operation runs at a time.
- The archive drive must be connected for programs to reach the files.

## Where kura keeps its records

`%LOCALAPPDATA%\kura` (override with `KURA_HOME`): one JSON file per archived folder plus robocopy logs (`logs\`, UTF-8; while robocopy runs, its log is the UTF-16 file next to it). A copy of each record is also written to `\.kura` on the archive drive, so the drive describes its own contents.

## Building

```powershell
dotnet test tests/Kura.Tests
dotnet publish src/Kura.Cli -c Release -r win-x64 -o out   # native AOT; needs the VS C++ build tools
```

The tests run real archive/restore round trips on disk and simulate a crash at every step of both operations, checking that resuming finishes the job and that aborting restores the original exactly.

## License

[MIT](LICENSE)
