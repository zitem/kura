using System.Diagnostics;
using static Kura.Msg;

namespace Kura.Cli;

internal sealed class ConsoleUi : IKuraUi
{
    readonly bool _interactive = !Console.IsOutputRedirected;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Stopwatch _phase = new();
    long _lastDraw = -1_000_000;
    bool _progressShown;
    string _lastLabel = "";

    public void Info(string message) { ClearProgress(); Console.WriteLine(message); }

    public void Warn(string message) => Write(ConsoleColor.Yellow, T("warning: ", "注意: ") + message);

    public void Step(string message) => Write(ConsoleColor.Cyan, "==> " + message);

    public void Error(string message) => Write(ConsoleColor.Red, message, error: true);

    void Write(ConsoleColor color, string message, bool error = false)
    {
        ClearProgress();
        var writer = error ? Console.Error : Console.Out;
        bool colored = error ? !Console.IsErrorRedirected : _interactive;
        if (colored) Console.ForegroundColor = color;
        writer.WriteLine(message);
        if (colored) Console.ResetColor();
    }

    public void Progress(string label, long bytes, long totalBytes, long files, long totalFiles)
    {
        if (label != _lastLabel || !_phase.IsRunning) { _lastLabel = label; _phase.Restart(); }
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastDraw < (_interactive ? 250 : 30_000)) return;
        _lastDraw = now;

        var parts = new List<string> { label };
        if (totalBytes > 0)
        {
            double pct = Math.Min(100.0, 100.0 * bytes / totalBytes);
            int filled = (int)(pct / 5);
            parts.Add($"[{new string('#', filled)}{new string('.', 20 - filled)}] {pct,5:0.0}%");
            parts.Add($"{Size(bytes)} / {Size(totalBytes)}");
        }
        else if (bytes > 0) parts.Add(Size(bytes));
        parts.Add(totalFiles > 0 ? $"{Count(files)} / {Count(totalFiles)} {T("files", "ファイル")}" : $"{Count(files)} {T("files", "ファイル")}");

        double seconds = _phase.Elapsed.TotalSeconds;
        if (bytes > 0 && seconds > 2)
        {
            double rate = bytes / seconds;
            parts.Add($"{Size((long)rate)}/s");
            if (totalBytes > bytes && rate > 0)
                parts.Add("ETA " + TimeSpan.FromSeconds((totalBytes - bytes) / rate).ToString(@"h\:mm\:ss"));
        }

        string line = string.Join("  ", parts);
        if (_interactive)
        {
            int width = Width();
            if (line.Length > width) line = line[..width];
            Console.Write("\r" + line.PadRight(width));
            _progressShown = true;
        }
        else Console.WriteLine(line);
    }

    public void EndProgress()
    {
        ClearProgress();
        _phase.Reset();
        _lastDraw = -1_000_000;
    }

    void ClearProgress()
    {
        if (!_progressShown) return;
        Console.Write("\r" + new string(' ', Width()) + "\r");
        _progressShown = false;
    }

    static int Width()
    {
        try { return Math.Max(20, Console.WindowWidth - 1); }
        catch (IOException) { return 100; }
    }

    public bool Confirm(string question)
    {
        ClearProgress();
        Console.Write($"{question} [y/N] ");
        string? answer = Console.ReadLine();
        return answer is not null && (answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
                                      answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}
