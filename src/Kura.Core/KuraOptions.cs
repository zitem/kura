using Kura.Store;

namespace Kura;

/// <summary>How the engine talks to the person running it.</summary>
public interface IKuraUi
{
    void Info(string message);
    void Warn(string message);
    void Step(string message);
    /// <summary>Progress of a long step; totals are 0 when unknown.</summary>
    void Progress(string label, long bytes, long totalBytes, long files, long totalFiles);
    void EndProgress();
    bool Confirm(string question);
}

public sealed class KuraOptions
{
    /// <summary>Show the plan and stop.</summary>
    public bool DryRun { get; init; }
    /// <summary>Do not ask for confirmation.</summary>
    public bool Yes { get; init; }
    /// <summary>Also compare file contents byte by byte when verifying (slow).</summary>
    public bool Deep { get; init; }
    public LinkStyle LinkStyle { get; init; } = LinkStyle.VolumeGuid;
    /// <summary>kura out: leave the archive copy in place.</summary>
    public bool KeepArchive { get; init; }

    /// <summary>Tests only: allow the archive on the same volume as the original.</summary>
    public bool AllowSameVolume { get; init; }
    /// <summary>Tests only: 'kura mv' copies the archive even within one volume (as it does between volumes).</summary>
    public bool CopyWithinVolume { get; init; }
    /// <summary>Tests only: called at named points of an operation; throwing simulates a crash there.</summary>
    public Action<string>? Fault { get; init; }
}

public enum Outcome { Done, DryRun, Declined }
