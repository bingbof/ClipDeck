using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ClipDeck.Core;

public readonly record struct Segment(int Index, string Path);

/// <summary>Cheap snapshot of the ring, so the UI can poll without hammering the filesystem.</summary>
public readonly record struct RingStats(int CompletedSegments, long Bytes, long FreeBytes)
{
    public double Seconds => CompletedSegments * RingBuffer.SegmentSeconds;
}

/// <summary>
/// Manages the directory of rolling mpegts segments that ffmpeg writes into.
///
/// The segment muxer writes <c>seg_000000.ts</c>, <c>seg_000001.ts</c>, ... and only
/// finalises a segment when it opens the next one, so the highest-numbered file is always
/// still being written. Everything here treats that newest file as off-limits; callers
/// only ever see completed segments.
/// </summary>
public sealed class RingBuffer
{
    public const string Prefix = "seg_";
    public const string Extension = ".ts";

    /// <summary>Wall-clock length of one segment. Also the granularity of a saved clip.</summary>
    public const double SegmentSeconds = 1.0;

    /// <summary>
    /// How long a stats snapshot stays usable. The settings window polls at 50 ms for its
    /// meters; recomputing directory size that often would mean thousands of file stats a
    /// second for a number that changes once a second.
    /// </summary>
    private static readonly TimeSpan StatsTtl = TimeSpan.FromMilliseconds(400);

    private readonly string _directory;
    private readonly object _statsGate = new();
    private RingStats _stats;
    private DateTime _statsAt = DateTime.MinValue;

    public RingBuffer(string directory) => _directory = directory;

    public string Directory_ => _directory;

    public string FilePattern => Path.Combine(_directory, Prefix + "%06d" + Extension);

    /// <summary>Creates the buffer directory and clears any segments left behind by a previous run.</summary>
    public void Prepare()
    {
        Directory.CreateDirectory(_directory);
        int removed = 0;
        foreach (var f in RawFiles())
        {
            try { File.Delete(f); removed++; }
            catch (Exception ex) { Log.Warn($"Could not delete stale segment {Path.GetFileName(f)}: {ex.Message}"); }
        }
        if (removed > 0) Log.Info($"Cleared {removed} stale segment(s) from the buffer");
        InvalidateStats();
    }

    private IEnumerable<string> RawFiles()
    {
        if (!Directory.Exists(_directory)) return Array.Empty<string>();
        try { return Directory.EnumerateFiles(_directory, Prefix + "*" + Extension); }
        catch (Exception ex)
        {
            Log.Warn($"Could not list the buffer directory: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    /// <summary>All segments on disk, ordered oldest first, including the in-progress one.</summary>
    private List<Segment> AllSegments()
    {
        var list = new List<Segment>();
        foreach (var path in RawFiles())
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length <= Prefix.Length) continue;
            if (!int.TryParse(name.AsSpan(Prefix.Length), NumberStyles.Integer,
                              CultureInfo.InvariantCulture, out int idx)) continue;
            list.Add(new Segment(idx, path));
        }
        list.Sort((a, b) => a.Index.CompareTo(b.Index));
        return list;
    }

    /// <summary>Segments safe to read, i.e. everything except the one ffmpeg is still writing.</summary>
    public List<Segment> CompletedSegments()
    {
        var all = AllSegments();
        if (all.Count > 0) all.RemoveAt(all.Count - 1);
        return all;
    }

    /// <summary>The newest <paramref name="seconds"/> worth of completed segments, oldest first.</summary>
    public List<Segment> LastSeconds(double seconds)
    {
        var completed = CompletedSegments();
        int want = Math.Max(1, (int)Math.Ceiling(seconds / SegmentSeconds));
        return completed.Count <= want
            ? completed
            : completed.GetRange(completed.Count - want, want);
    }

    /// <summary>Completed segments with an index at or after <paramref name="fromIndex"/>, oldest first.</summary>
    public List<Segment> SegmentsFrom(int fromIndex) =>
        CompletedSegments().Where(s => s.Index >= fromIndex).ToList();

    /// <summary>
    /// The segment a recording started now should include from: the one currently being
    /// written, so the moment the key was pressed is not lost to rounding.
    /// </summary>
    public int PinIndex()
    {
        var all = AllSegments();
        return all.Count == 0 ? 0 : all[^1].Index;
    }

    /// <summary>
    /// The number ffmpeg should start its segment counter at.
    ///
    /// This matters on recovery. The segment muxer always counts from zero, so restarting
    /// ffmpeg over a populated ring would rewrite seg_000000 onwards while older, higher
    /// numbered files are still present — the ordering the whole ring depends on would be
    /// scrambled, and a save would splice unrelated moments together. Continuing the count
    /// keeps the timeline monotonic across a restart.
    /// </summary>
    public int NextWriteIndex()
    {
        var all = AllSegments();
        return all.Count == 0 ? 0 : all[^1].Index + 1;
    }

    /// <summary>
    /// Deletes segments older than the retention window. When <paramref name="keepFromIndex"/>
    /// is set (a recording is in progress) nothing at or after that index is touched, so the
    /// recording keeps growing while the pre-roll ahead of it is still trimmed.
    /// </summary>
    public void Prune(double retentionSeconds, int? keepFromIndex)
    {
        var all = AllSegments();
        if (all.Count == 0) return;

        // A couple of segments of slack so a save that races a prune still finds its files.
        int keepCount = (int)Math.Ceiling(retentionSeconds / SegmentSeconds) + 2;
        int cutoff = all.Count - keepCount;
        if (cutoff <= 0) return;

        bool deletedAny = false;
        for (int i = 0; i < cutoff; i++)
        {
            var seg = all[i];
            if (keepFromIndex.HasValue && seg.Index >= keepFromIndex.Value) break;
            try { File.Delete(seg.Path); deletedAny = true; }
            catch (IOException) { /* ffmpeg or a save still has it open; next pass will get it */ }
            catch (UnauthorizedAccessException) { }
            catch (Exception ex) { Log.Warn($"Prune failed for {Path.GetFileName(seg.Path)}: {ex.Message}"); }
        }

        if (deletedAny) InvalidateStats();
    }

    /// <summary>Segment count and byte total, recomputed at most a few times a second.</summary>
    public RingStats Stats()
    {
        lock (_statsGate)
        {
            if (DateTime.UtcNow - _statsAt < StatsTtl) return _stats;

            int count = 0;
            long total = 0;
            foreach (var f in RawFiles())
            {
                count++;
                try { total += new FileInfo(f).Length; } catch { /* vanished mid-enumeration */ }
            }

            // The newest file is still being written, so it is not a completed segment.
            // Free space rides along in the same cached snapshot: a recording pins the ring,
            // so how much room is left is part of knowing whether it can keep going.
            _stats = new RingStats(Math.Max(0, count - 1), total, FreeSpaceBytes());
            _statsAt = DateTime.UtcNow;
            return _stats;
        }
    }

    private void InvalidateStats()
    {
        lock (_statsGate) _statsAt = DateTime.MinValue;
    }

    /// <summary>Free space on the volume holding the buffer, or -1 when it cannot be read.</summary>
    public long FreeSpaceBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_directory));
            if (string.IsNullOrEmpty(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return -1;
        }
    }
}
