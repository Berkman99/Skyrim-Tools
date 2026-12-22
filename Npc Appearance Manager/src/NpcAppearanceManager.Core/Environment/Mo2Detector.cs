using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NpcAppearanceManager.Core.Environment;

/// <summary>
/// Works out which MO2 instance (if any) launched this program, without asking the user.
/// Order: explicit command-line arguments, then the parent process (ModOrganizer.exe).
/// </summary>
public static class Mo2Detector
{
    public sealed record Detection(Mo2Instance Instance, string? Profile, string HowFound);

    public static Detection? Detect(IReadOnlyList<string> args)
    {
        var fromArgs = FromArguments(args);
        if (fromArgs != null) return fromArgs;

        var mo2Exe = OpenedBy.Mo2Exe;
        if (mo2Exe != null)
        {
            var exeDir = Path.GetDirectoryName(mo2Exe)!;
            var ini = FindIniForExecutable(exeDir);
            if (ini != null)
            {
                var instance = Mo2Instance.Load(ini, exeDir);
                return new Detection(instance, instance.SelectedProfile, "Launched from Mod Organizer 2");
            }
        }
        return null; // expected: LogOpened writes why
    }

    /// <summary>Supports: --mo2 "path\to\ModOrganizer.ini" [--profile "Name"]</summary>
    private static Detection? FromArguments(IReadOnlyList<string> args)
    {
        string? ini = null, profile = null;
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (args[i].Equals("--mo2", StringComparison.OrdinalIgnoreCase)) ini = args[i + 1];
            if (args[i].Equals("--profile", StringComparison.OrdinalIgnoreCase)) profile = args[i + 1];
        }
        if (ini == null) return null; // expected: opened without it
        if (Directory.Exists(ini)) ini = Path.Combine(ini, "ModOrganizer.ini");
        if (!File.Exists(ini))
        {
            Core.Logging.NamLog.Once($"The command line names a Mod Organizer that isn't there: {ini}");
            return null;
        }
        var instance = Mo2Instance.Load(ini);
        return new Detection(instance, profile ?? instance.SelectedProfile, "Command-line argument");
    }

    /// <summary>
    /// Finds ModOrganizer.ini for a given ModOrganizer.exe folder: portable instance first,
    /// then the global instance currently selected in MO2's registry settings.
    /// </summary>
    /// <param name="looked">Gets each place looked in and what was there, for NAM.log.</param>
    public static string? FindIniForExecutable(string exeDir, List<string>? looked = null)
    {
        var portableIni = Path.Combine(exeDir, "ModOrganizer.ini");
        bool portable = File.Exists(Path.Combine(exeDir, "portable.txt")), hasIni = File.Exists(portableIni);
        looked?.Add($"{portableIni} ({(hasIni ? "there" : "not there")}, {(portable ? "with" : "no")} portable.txt)");
        if (portable && hasIni) return portableIni;

        var current = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Mod Organizer Team\Mod Organizer", "CurrentInstance", null) as string;
        var instancesRoot = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "ModOrganizer");
        if (!string.IsNullOrEmpty(current))
        {
            var globalIni = Path.Combine(instancesRoot, current, "ModOrganizer.ini");
            looked?.Add($"{globalIni} ({(File.Exists(globalIni) ? "there" : "not there")}, the instance Mod Organizer has open)");
            if (File.Exists(globalIni)) return globalIni;
        }

        else looked?.Add("Mod Organizer has no instance of its own list open");

        return hasIni ? portableIni : null;
    }

    /// <summary>Whether this program was opened from Vortex (as one of its tools).</summary>
    public static bool LaunchedFromVortex() => OpenedBy.VortexExe != null;

    /// <summary>What opened NAM: Mod Organizer or Vortex (null: neither), and every program up the line, for NAM.log.</summary>
    internal sealed record Opener(string? Mo2Exe, string? VortexExe, IReadOnlyList<string> Line);

    // Looked up once: the program that opened NAM can close while NAM is open.
    private static Opener OpenedBy => _openedBy.Value;
    private static readonly Lazy<Opener> _openedBy = new(() => ReadOpener(System.Environment.GetCommandLineArgs()));

    /// <summary>With it NAM starts itself again: the mod manager that opened it first. The new NAM's own opener is the old NAM, closed by then.</summary>
    private const string OpenedByArgument = "--opened-by";

    /// <summary>What NAM starts itself again with.</summary>
    public static string[] RestartArguments(IReadOnlyList<string> args) => RestartArguments(args, OpenedBy.Mo2Exe ?? OpenedBy.VortexExe);

    internal static string[] RestartArguments(IReadOnlyList<string> args, string? managerExe)
    {
        var kept = args.ToList();
        var at = kept.IndexOf(OpenedByArgument);
        if (at >= 0) kept.RemoveRange(at, Math.Min(2, kept.Count - at));
        return managerExe == null ? [.. kept] : [.. kept, OpenedByArgument, managerExe];
    }

    internal static Opener ReadOpener(IReadOnlyList<string> args)
    {
        static bool Is(string? path, string exe) => path != null && Path.GetFileName(path).Equals(exe, StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == OpenedByArgument && (Is(args[i + 1], "ModOrganizer.exe") || Is(args[i + 1], "Vortex.exe")))
                return new(Is(args[i + 1], "ModOrganizer.exe") ? args[i + 1] : null, Is(args[i + 1], "Vortex.exe") ? args[i + 1] : null, ["NAM, starting itself again", args[i + 1]]);
        var line = Ancestors();
        return new(line.FirstOrDefault(p => Is(p, "ModOrganizer.exe")), line.FirstOrDefault(p => Is(p, "Vortex.exe")), line);
    }

    /// <summary>NAM.log, at each start: what opened NAM, and whether that's a mod manager NAM can use, or why not.</summary>
    public static void LogOpened(IReadOnlyList<string> args)
    {
        try
        {
            foreach (var line in Explain(OpenedBy, Detect(args)?.Instance.IniPath, FilesMixedInBy())) Core.Logging.NamLog.Write(line);
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); }
    }

    internal static IEnumerable<string> Explain(Opener opener, string? ini, string? mixedInBy)
    {
        yield return "Opened by: " + (opener.Line.Count == 0 ? "unknown (Windows doesn't say)" : string.Join(" < ", opener.Line)) + ".";
        if (ini != null) yield return $"Mod Organizer: recognised, its instance is {ini}.";
        else if (opener.Mo2Exe is { } exe)
        {
            var looked = new List<string>();
            FindIniForExecutable(Path.GetDirectoryName(exe)!, looked);
            yield return $"Mod Organizer: it opened NAM ({exe}), but NOT recognised: no ModOrganizer.ini found. Looked in: {string.Join("; ", looked)}.";
        }
        else if (mixedInBy != null)
            yield return $"Doesn't match: Mod Organizer runs NAM (its {mixedInBy} is in it), but none of the programs that opened NAM is called ModOrganizer.exe, so it's NOT recognised.";
        else yield return "Mod Organizer: it didn't open NAM.";
        if (opener.VortexExe != null) yield return $"Vortex: it opened NAM ({opener.VortexExe}).";
    }

    /// <summary>Mod Organizer's own file inside every program it runs (null: it doesn't run NAM). It says so whatever Mod Organizer's program is called.</summary>
    internal static string? FilesMixedInBy()
    {
        var module = GetModuleHandle("usvfs_x64.dll");
        if (module == IntPtr.Zero) return null; // expected: not run by Mod Organizer
        var path = new System.Text.StringBuilder(1024);
        return GetModuleFileName(module, path, path.Capacity) > 0 ? path.ToString() : "usvfs_x64.dll";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileName(IntPtr module, System.Text.StringBuilder path, int size);

    /// <summary>The programs that opened NAM: the one that did, the one that opened that, and so on.</summary>
    private static List<string> Ancestors()
    {
        var line = new List<string>();
        try
        {
            int pid = System.Environment.ProcessId;
            for (int depth = 0; depth < 5; depth++)
            {
                int parent = GetParentProcessId(pid);
                if (parent <= 0) break;
                line.Add(GetProcessPath(parent) ?? $"a program that's closed or can't be asked (number {parent})");
                pid = parent;
            }
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); } // the caller falls back to other methods
        return line;
    }

    /// <summary>Where Mod Organizer is running from (empty: it isn't running).</summary>
    public static IReadOnlyList<string> RunningMo2() =>
        Process.GetProcessesByName("ModOrganizer").Select(p => { using (p) return GetProcessPath(p.Id) ?? "ModOrganizer.exe"; }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static bool IsMo2Running(Mo2Instance instance)
    {
        foreach (var p in Process.GetProcessesByName("ModOrganizer"))
        {
            var path = GetProcessPath(p.Id);
            if (path == null || instance.ExecutableDirectory == null) return true;
            if (string.Equals(Path.GetDirectoryName(path), instance.ExecutableDirectory, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false; // expected: it isn\'t running
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr handle, int infoClass, ref ProcessBasicInformation info, int size, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr handle, int flags, System.Text.StringBuilder name, ref int size);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static int GetParentProcessId(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return -1; // expected: that program is closed
        try
        {
            var info = new ProcessBasicInformation();
            int status = NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf(info), out _);
            return status == 0 ? info.InheritedFromUniqueProcessId.ToInt32() : -1;
        }
        finally { CloseHandle(handle); }
    }

    private static string? GetProcessPath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null; // expected: that program is closed (said in the line)
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(handle, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }
}
