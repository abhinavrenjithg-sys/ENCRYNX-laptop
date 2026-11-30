using System.IO;

namespace Encrynx.App;

/// <summary>Creates ENCRYNX shortcuts on the desktop and in the Start menu (once, or on request).</summary>
internal static class DesktopShortcut
{
    private static string DesktopPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ENCRYNX.lnk");

    private static string StartMenuPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ENCRYNX.lnk");

    private static string FlagPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ENCRYNX", "shortcut-offered");

    /// <summary>First run only: add the shortcuts. If the user deletes them later, they stay deleted.</summary>
    public static void EnsureOnFirstRun()
    {
        try
        {
            if (File.Exists(FlagPath))
                return;
            Create();
            Directory.CreateDirectory(Path.GetDirectoryName(FlagPath)!);
            File.WriteAllText(FlagPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception)
        {
            // A missing shortcut never stops the app.
        }
    }

    /// <returns>true if the shortcuts now exist.</returns>
    public static bool Create()
    {
        string? target = Environment.ProcessPath;
        if (target is null || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        Write(DesktopPath, target);
        Write(StartMenuPath, target);
        return File.Exists(DesktopPath);
    }

    private static void Write(string path, string target)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
            return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = target;
            link.WorkingDirectory = Path.GetDirectoryName(target);
            link.IconLocation = target + ",0";
            link.Description = "ENCRYNX: offline encrypted Bluetooth messaging";
            link.Save();
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }
}
