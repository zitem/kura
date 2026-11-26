using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Kura.FileSystem;

/// <summary>A program that has files or folders open under the folder that was searched.</summary>
public sealed record OpenHandleHolder(int ProcessId, string ProcessName, IReadOnlyList<string> Paths);

/// <param name="Holders">Programs with something open there, most handles first.</param>
/// <param name="ProcessesNotInspected">Programs with open files that kura was not allowed to look into.</param>
/// <param name="Complete">False if the search ran out of time or could not list handles at all.</param>
/// <param name="Queried">File handles whose path was asked for.</param>
/// <param name="Unanswered">Of those, how many did not answer in time and were skipped.</param>
public sealed record OpenHandleReport(IReadOnlyList<OpenHandleHolder> Holders, int ProcessesNotInspected, bool Complete,
                                      int Queried = 0, int Unanswered = 0, TimeSpan Elapsed = default);

/// <summary>
/// Best-effort answer to "which programs have something open inside this folder?", used only to explain why
/// Windows refused to rename or delete it. Lists the handles of the whole system (SystemExtendedHandleInformation:
/// undocumented, but stable since Windows XP and used by every process explorer), copies each file handle of
/// every process kura may open, and asks for its path. Without elevation that covers the user's own programs —
/// Explorer, editors, terminals, shell extensions such as TortoiseSVN's cache — which are the usual culprits.
/// Changes nothing; every failure only means fewer results.
/// </summary>
public static unsafe class OpenHandles
{
    static readonly TimeSpan QueryTimeout = TimeSpan.FromMilliseconds(250);

    public static OpenHandleReport Under(string folder, TimeSpan budget)
    {
        string root = Fs.Extended(Fs.Normalize(folder)).TrimEnd('\\');
        var clock = Stopwatch.StartNew();
        int self = Environment.ProcessId;

        // The type index of "File" objects is not fixed; learn it from a handle of our own.
        using var probe = Win32.CreateFile(Environment.SystemDirectory, Win32.FILE_READ_ATTRIBUTES, Win32.FILE_SHARE_ALL, 0,
                                           Win32.OPEN_EXISTING, Win32.FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (probe.IsInvalid) return new([], 0, false);
        var handles = Snapshot(self, probe.DangerousGetHandle(), out ushort fileType);
        if (handles is null) return new([], 0, false);

        var processes = new Dictionary<int, nint>();
        var found = new Dictionary<int, List<string>>();
        int notInspected = 0, queried = 0, unanswered = 0;
        bool complete = true;
        var namer = new Namer();
        nint me = Win32.GetCurrentProcess();
        try
        {
            foreach (var h in handles)
            {
                int pid = (int)h.UniqueProcessId;
                if (h.ObjectTypeIndex != fileType || pid is 0 or 4) continue;
                if (pid == self && h.HandleValue == probe.DangerousGetHandle()) continue;
                if (clock.Elapsed > budget) { complete = false; break; }

                if (!processes.TryGetValue(pid, out nint process))
                {
                    process = Win32.OpenProcess(Win32.PROCESS_DUP_HANDLE, false, pid);
                    processes[pid] = process;
                    if (process == 0) notInspected++;
                }
                if (process == 0) continue;

                nint copy;
                if (!Win32.DuplicateHandle(process, h.HandleValue, me, &copy, 0, false, Win32.DUPLICATE_SAME_ACCESS)) continue;
                queried++;
                if (!namer.TryName(copy, QueryTimeout, out string? path))
                {
                    unanswered++;
                    namer = new Namer(); // the old one is stuck on this handle; both stay behind
                    continue;
                }
                Win32.CloseHandle(copy);
                if (path is not null && IsSameOrUnder(path, root))
                {
                    if (!found.TryGetValue(pid, out var paths)) found[pid] = paths = [];
                    paths.Add(Fs.Display(path));
                }
            }
        }
        finally
        {
            foreach (nint process in processes.Values)
                if (process != 0) Win32.CloseHandle(process);
        }

        var holders = found
            .Select(p => new OpenHandleHolder(p.Key, ProcessName(p.Key), p.Value.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderByDescending(h => h.Paths.Count).ThenBy(h => h.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new(holders, notInspected, complete, queried, unanswered, clock.Elapsed);
    }

    static bool IsSameOrUnder(string path, string root) =>
        path.Length >= root.Length && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length || path[root.Length] == '\\');

    static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "?";
        }
    }

    /// <summary>All handles in the system; null if they cannot be listed.</summary>
    static Win32.SYSTEM_HANDLE_ENTRY[]? Snapshot(int self, nint probe, out ushort fileType)
    {
        fileType = 0;
        int length = 16 << 20;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            void* buffer = NativeMemory.Alloc((nuint)length);
            try
            {
                int needed;
                int status = Win32.NtQuerySystemInformation(Win32.SystemExtendedHandleInformation, buffer, length, &needed);
                if (status == Win32.STATUS_INFO_LENGTH_MISMATCH)
                {
                    length = Math.Max(length * 2, needed + (1 << 20));
                    continue;
                }
                if (status != 0) return null;
                // SYSTEM_HANDLE_INFORMATION_EX: NumberOfHandles, Reserved, then the entries.
                long count = *(nint*)buffer;
                var first = (Win32.SYSTEM_HANDLE_ENTRY*)((byte*)buffer + 2 * sizeof(nint));
                var entries = new Win32.SYSTEM_HANDLE_ENTRY[count];
                for (long i = 0; i < count; i++)
                {
                    entries[i] = first[i];
                    if (entries[i].UniqueProcessId == self && entries[i].HandleValue == probe) fileType = entries[i].ObjectTypeIndex;
                }
                return fileType == 0 ? null : entries;
            }
            finally { NativeMemory.Free(buffer); }
        }
        return null;
    }

    /// <summary>
    /// Asks for handle paths on a background thread. Asking a synchronous pipe blocks for as long as a read is
    /// pending on it — possibly forever. Such handles are filtered out first, but should a query block anyway,
    /// the namer is abandoned together with that handle (its thread is a background thread and ends with the
    /// process) and a fresh one takes over.
    /// </summary>
    sealed class Namer
    {
        readonly SemaphoreSlim _ask = new(0), _answer = new(0);
        nint _handle;
        string? _path;

        public Namer() => new Thread(Run, 256 * 1024) { IsBackground = true, Name = "kura handle namer" }.Start();

        void Run()
        {
            while (true)
            {
                _ask.Wait();
                _path = FinalPath(_handle);
                _answer.Release();
            }
        }

        public bool TryName(nint handle, TimeSpan timeout, out string? path)
        {
            _handle = handle;
            _ask.Release();
            bool answered = _answer.Wait(timeout);
            path = answered ? _path : null;
            return answered;
        }

        static string? FinalPath(nint handle)
        {
            // Only files and folders matter. Pipes and character devices are where queries block, and
            // GetFileType answers without waiting for them (measured: ~11,000 handles, none blocked).
            if (Win32.GetFileType(handle) != Win32.FILE_TYPE_DISK) return null;
            uint capacity = 1024;
            while (true)
            {
                char[] buffer = new char[capacity];
                fixed (char* p = buffer)
                {
                    uint n = Win32.GetFinalPathNameByHandle(handle, p, capacity, 0);
                    if (n == 0) return null;
                    if (n < capacity) return new string(p, 0, (int)n);
                    if (n > 32 * 1024) return null;
                    capacity = n + 1;
                }
            }
        }
    }
}
