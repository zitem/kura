using Kura.FileSystem;

namespace Kura;

/// <summary>Folders that must never be replaced by a link because Windows or installers depend on them.</summary>
public static class PathRules
{
    /// <summary>Returns why <paramref name="home"/> may not be moved, or null if it may.</summary>
    public static string? WhyForbidden(string home)
    {
        home = Fs.Normalize(home);
        if (Fs.IsVolumeRoot(home))
            return Msg.T("A drive root cannot be moved.", "ドライブのルートは移動できません。");

        string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";
        string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        string windows = Special(Environment.SpecialFolder.Windows);
        string systemRoot = Path.GetPathRoot(windows) ?? @"C:\";

        // Moving these, or anything inside them, breaks Windows or app installs.
        string[] trees =
        [
            windows,
            Path.Join(Special(Environment.SpecialFolder.ProgramFiles), "WindowsApps"),
            Path.Join(Special(Environment.SpecialFolder.CommonApplicationData), "Microsoft"),
            Path.Join(Special(Environment.SpecialFolder.CommonApplicationData), "Packages"),
        ];
        // Moving these folders themselves is refused; folders inside them are fine
        // (e.g. "C:\Program Files\BigGame" may be moved, "C:\Program Files" may not).
        string[] exact =
        [
            Special(Environment.SpecialFolder.ProgramFiles),
            Special(Environment.SpecialFolder.ProgramFilesX86),
            Special(Environment.SpecialFolder.CommonProgramFiles),
            Special(Environment.SpecialFolder.CommonProgramFilesX86),
            Special(Environment.SpecialFolder.CommonApplicationData),
            Special(Environment.SpecialFolder.UserProfile),
            Special(Environment.SpecialFolder.ApplicationData),
            Special(Environment.SpecialFolder.LocalApplicationData),
            Path.Join(Special(Environment.SpecialFolder.UserProfile), "AppData"),
            Path.Join(Special(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow"),
            Path.Join(systemRoot, "Users"),
            Path.Join(systemRoot, "Users", "Public"),
            Path.Join(systemRoot, "Users", "Default"),
            Path.GetTempPath(),
        ];

        foreach (string t in trees.Where(t => t.Length > 0))
            if (Fs.IsSameOrUnder(home, t))
                return Msg.T($"{t} is used by Windows and cannot be moved.", $"{t} は Windows が使用しているため移動できません。");
        foreach (string e in exact.Where(e => e.Length > 0))
            if (Fs.Normalize(e).Equals(home, StringComparison.OrdinalIgnoreCase))
                return Msg.T($"{home} is a system folder and cannot be moved (folders inside it can).",
                             $"{home} はシステムのフォルダなので移動できません（中のフォルダは移動できます）。");

        // Special folders that exist at the root of every volume.
        string relToRoot = home[(Path.GetPathRoot(home)?.Length ?? 0)..];
        string top = relToRoot.Split('\\')[0];
        if (top.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("Recovery", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("Boot", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("EFI", StringComparison.OrdinalIgnoreCase) ||
            top.Equals(".kura", StringComparison.OrdinalIgnoreCase))
            return Msg.T($"{home} is a system folder and cannot be moved.", $"{home} はシステムのフォルダなので移動できません。");

        // Sync clients track their folders by path and would see the move as a mass delete.
        foreach (string name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            string od = Env(name);
            if (od.Length > 0 && (Fs.IsSameOrUnder(home, od) || Fs.IsSameOrUnder(od, home)))
                return Msg.T($"{home} is (or contains) a OneDrive folder.", $"{home} は OneDrive のフォルダ（またはそれを含む）です。");
        }
        return null;
    }
}
