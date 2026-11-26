namespace Kura;

public enum ExitCode
{
    Ok = 0,
    /// <summary>Nothing was changed (failed precheck, declined, invalid input).</summary>
    Failed = 1,
    Usage = 2,
    /// <summary>An operation stopped part-way. Its state is saved; it can be resumed or aborted.</summary>
    Incomplete = 3,
    /// <summary>A bug or an error kura did not anticipate. 'kura ls' shows whether an operation was left unfinished.</summary>
    Unexpected = 4,
}

public sealed class KuraException : Exception
{
    public ExitCode Code { get; }

    public KuraException(string message, ExitCode code = ExitCode.Failed, Exception? inner = null)
        : base(message, inner) => Code = code;
}
