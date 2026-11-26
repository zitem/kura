using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Kura.FileSystem;

/// <summary>
/// A job object whose processes are killed when its last handle closes — including when kura itself is
/// killed or its console window is closed. Without it, a robocopy started by kura keeps copying on its own
/// after kura is gone, and a later resume would run a second robocopy into the same folder at the same time.
/// </summary>
internal sealed unsafe class KillOnCloseJob : IDisposable
{
    readonly SafeFileHandle _job;

    public KillOnCloseJob()
    {
        _job = Win32.CreateJobObject(0, null);
        if (_job.IsInvalid) throw new IOException($"CreateJobObject: {Win32.LastErrorMessage()}");
        var info = new Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = Win32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!Win32.SetInformationJobObject(_job, Win32.JobObjectExtendedLimitInformation, &info, (uint)sizeof(Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
        {
            string error = Win32.LastErrorMessage();
            _job.Dispose();
            throw new IOException($"SetInformationJobObject: {error}");
        }
    }

    public void Add(Process process)
    {
        if (!Win32.AssignProcessToJobObject(_job, process.Handle))
            throw new IOException($"AssignProcessToJobObject: {Win32.LastErrorMessage()}");
    }

    /// <summary>Closes the job; any process still in it is killed.</summary>
    public void Dispose() => _job.Dispose();
}
