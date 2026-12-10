using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipDeck.Core;

/// <summary>What is needed to save a recording later, written down when it starts.</summary>
public sealed record RecordingMarker(
    int FromIndex,
    DateTime StartedAtUtc,
    AudioLayout Layout,
    int AudioShiftMs,
    int FailedAttempts = 0);

/// <summary>
/// Keeps a running recording recoverable. Its segments sit in the buffer folder, and every
/// start used to wipe that folder — so a recording cut short by a crash, a kill, a power cut
/// or Windows shutting down was lost, however long it had run.
///
/// A marker file is written when a recording starts and removed once it is saved. If the
/// next start finds one, the recording's segments are moved into their own folder, where
/// clearing the buffer cannot reach them, and saved from there.
/// </summary>
public static class RecordingJournal
{
    public const string MarkerName = "recording.json";
    public const string RecoveredPrefix = "recovered_";

    /// <summary>Recovery stops retrying a folder after this many failed saves; it is kept, not deleted.</summary>
    public const int MaxAttempts = 3;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Write(string folder, RecordingMarker marker)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, MarkerName);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(marker, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            // Recording carries on regardless; it just is not crash-safe this time.
            Log.Warn($"Could not write the recording marker: {ex.Message}");
        }
    }

    public static RecordingMarker? Read(string folder)
    {
        string path = Path.Combine(folder, MarkerName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RecordingMarker>(File.ReadAllText(path), JsonOpts);
        }
        catch (Exception ex)
        {
            Log.Warn($"Ignoring an unreadable recording marker: {ex.Message}");
            return null;
        }
    }

    public static void Clear(string folder)
    {
        try { File.Delete(Path.Combine(folder, MarkerName)); }
        catch (Exception ex) { Log.Warn($"Could not remove the recording marker: {ex.Message}"); }
    }

    /// <summary>
    /// Moves an interrupted recording out of the buffer so the next arm does not wipe it.
    /// Returns the folder it now lives in, or null when there was nothing to keep.
    /// Same volume, so this is a rename per file, not a copy.
    /// </summary>
    public static string? SetAside(string bufferFolder)
    {
        // Recovery must never cost the user capture: whatever goes wrong here, arming goes on.
        try { return SetAsideCore(bufferFolder); }
        catch (Exception ex)
        {
            Log.Warn($"Could not set an interrupted recording aside: {ex.Message}");
            return null;
        }
    }

    private static string? SetAsideCore(string bufferFolder)
    {
        var marker = Read(bufferFolder);
        if (marker is null)
        {
            if (File.Exists(Path.Combine(bufferFolder, MarkerName))) Clear(bufferFolder);
            return null;
        }

        var segments = SegmentsIn(bufferFolder, marker.FromIndex);
        if (segments.Count == 0)
        {
            Clear(bufferFolder);
            return null;
        }

        string stamp = marker.StartedAtUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string target = Path.Combine(bufferFolder, RecoveredPrefix + stamp);
        int n = 2;
        while (Directory.Exists(target)) target = Path.Combine(bufferFolder, $"{RecoveredPrefix}{stamp}-{n++}");
        Directory.CreateDirectory(target);

        int moved = 0;
        foreach (var seg in segments)
        {
            try { File.Move(seg.Path, Path.Combine(target, Path.GetFileName(seg.Path))); moved++; }
            catch (Exception ex) { Log.Warn($"Could not keep {Path.GetFileName(seg.Path)}: {ex.Message}"); }
        }
        Write(target, marker);
        Clear(bufferFolder);
        Log.Info($"Found an unsaved recording from {marker.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}; " +
                 $"kept {moved} segment(s) in {Path.GetFileName(target)} to save it.");
        return target;
    }

    /// <summary>Folders set aside earlier that still need saving, oldest first.</summary>
    public static List<string> Pending(string bufferFolder)
    {
        if (!Directory.Exists(bufferFolder)) return new List<string>();
        try
        {
            return Directory.EnumerateDirectories(bufferFolder, RecoveredPrefix + "*")
                .Where(d => Read(d) is { FailedAttempts: < MaxAttempts })
                .OrderBy(d => d, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not look for recordings to recover: {ex.Message}");
            return new List<string>();
        }
    }

    /// <summary>
    /// Segments at or after <paramref name="fromIndex"/>, oldest first. Empty files are left
    /// out: a power cut can leave the newest segments allocated but never written.
    /// </summary>
    public static List<Segment> SegmentsIn(string folder, int fromIndex)
    {
        var list = new List<Segment>();
        if (!Directory.Exists(folder)) return list;
        foreach (var path in Directory.EnumerateFiles(folder, RingBuffer.Prefix + "*" + RingBuffer.Extension))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!int.TryParse(name.AsSpan(RingBuffer.Prefix.Length), NumberStyles.Integer,
                              CultureInfo.InvariantCulture, out int idx)) continue;
            if (idx < fromIndex) continue;
            try { if (new FileInfo(path).Length == 0) continue; } catch { continue; }
            list.Add(new Segment(idx, path));
        }
        list.Sort((a, b) => a.Index.CompareTo(b.Index));
        return list;
    }
}
