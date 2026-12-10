using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace ClipDeck.Core;

/// <summary>A running process, as seen in a snapshot: enough to find the root of an app.</summary>
public readonly record struct ProcessEntry(uint Id, uint ParentId, string Name);

/// <summary>
/// Finds the process tree of an app whose audio should be recorded on its own, so a Discord
/// call can be captured without the game, the browser or notification sounds.
///
/// Discord is a tree of processes and its voice audio comes from a child, so capture targets
/// the tree's root with "include target process tree". The root is found from a toolhelp
/// snapshot, which reports parent ids without opening any process.
/// </summary>
public static class AppAudio
{
    /// <summary>The app offered in Settings, and the executables each one runs as.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Known =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Discord"] = new[] { "Discord", "DiscordPTB", "DiscordCanary" },
        };

    public static string[] ProcessNamesFor(string app) =>
        Known.TryGetValue(app, out var names) ? names : new[] { app };

    /// <summary>The root of the app's process tree, or 0 when it is not running.</summary>
    public static uint FindRoot(string app) => SelectRoot(Snapshot(), ProcessNamesFor(app));

    /// <summary>
    /// Picks the root among an app's processes: one whose parent is not part of the app.
    /// Pure, so the choice can be tested. When several roots exist (two installs running,
    /// say) the lowest id wins, which keeps the choice stable between checks.
    /// </summary>
    internal static uint SelectRoot(IEnumerable<ProcessEntry> processes, IReadOnlyCollection<string> names)
    {
        var mine = processes
            .Where(p => names.Any(n => string.Equals(StripExe(p.Name), n, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (mine.Count == 0) return 0;

        var ids = new HashSet<uint>(mine.Select(p => p.Id));
        var roots = mine.Where(p => !ids.Contains(p.ParentId)).Select(p => p.Id).OrderBy(id => id).ToList();
        return roots.Count > 0 ? roots[0] : mine.Min(p => p.Id);
    }

    /// <summary>Whether a process found earlier is still the app it was.</summary>
    public static bool IsStillRunning(uint processId, string app)
    {
        try
        {
            using var p = Process.GetProcessById((int)processId);
            if (p.HasExited) return false;
            // An id can be reused by an unrelated process after the original exits.
            var names = ProcessNamesFor(app);
            return names.Any(n => string.Equals(p.ProcessName, n, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static string StripExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    // --------------------------------------------------------------- snapshot

    internal static List<ProcessEntry> Snapshot()
    {
        var list = new List<ProcessEntry>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == InvalidHandle) return list;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry)) return list;
            do
            {
                list.Add(new ProcessEntry(entry.th32ProcessID, entry.th32ParentProcessID, entry.szExeFile));
            }
            while (Process32NextW(snap, ref entry));
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not list processes: {ex.Message}");
        }
        finally
        {
            CloseHandle(snap);
        }
        return list;
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
