using System;
using System.IO;
using System.Linq;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// The ring is the single source of truth for what a saved clip contains, so its ordering
/// and retention rules are worth pinning down precisely.
/// </summary>
public sealed class RingBufferTests : IDisposable
{
    private readonly string _dir;

    public RingBufferTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ClipDeckTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void WriteSegments(params int[] indices)
    {
        foreach (var i in indices)
            File.WriteAllBytes(Path.Combine(_dir, $"seg_{i:D6}.ts"), new byte[1024]);
    }

    [Fact]
    public void CompletedSegments_excludes_the_file_still_being_written()
    {
        WriteSegments(0, 1, 2, 3);
        var ring = new RingBuffer(_dir);

        var completed = ring.CompletedSegments();

        // The highest-numbered file is the one ffmpeg currently has open.
        Assert.Equal(new[] { 0, 1, 2, 3 }.Take(3), completed.Select(s => s.Index));
    }

    [Fact]
    public void CompletedSegments_is_empty_when_only_one_segment_exists()
    {
        WriteSegments(0);
        Assert.Empty(new RingBuffer(_dir).CompletedSegments());
    }

    [Fact]
    public void CompletedSegments_orders_numerically_not_lexicographically()
    {
        // Ten crossing into double digits is where a string sort would go wrong.
        WriteSegments(8, 9, 10, 11);
        var ring = new RingBuffer(_dir);
        Assert.Equal(new[] { 8, 9, 10 }, ring.CompletedSegments().Select(s => s.Index));
    }

    [Fact]
    public void LastSeconds_returns_the_newest_window_oldest_first()
    {
        WriteSegments(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
        var ring = new RingBuffer(_dir);

        var last3 = ring.LastSeconds(3);

        Assert.Equal(new[] { 7, 8, 9 }, last3.Select(s => s.Index));
    }

    [Fact]
    public void LastSeconds_returns_everything_available_when_the_buffer_is_short()
    {
        WriteSegments(0, 1, 2);
        var ring = new RingBuffer(_dir);
        Assert.Equal(new[] { 0, 1 }, ring.LastSeconds(30).Select(s => s.Index));
    }

    [Fact]
    public void LastSeconds_on_an_empty_ring_returns_nothing()
    {
        Assert.Empty(new RingBuffer(_dir).LastSeconds(30));
    }

    [Fact]
    public void SegmentsFrom_includes_the_pin_and_everything_after_it()
    {
        WriteSegments(10, 11, 12, 13, 14);
        var ring = new RingBuffer(_dir);
        Assert.Equal(new[] { 12, 13 }, ring.SegmentsFrom(12).Select(s => s.Index));
    }

    [Fact]
    public void NextWriteIndex_continues_the_count_so_a_restart_cannot_overwrite_the_ring()
    {
        WriteSegments(0, 1, 2, 3);
        Assert.Equal(4, new RingBuffer(_dir).NextWriteIndex());
    }

    [Fact]
    public void NextWriteIndex_starts_at_zero_on_an_empty_ring()
    {
        Assert.Equal(0, new RingBuffer(_dir).NextWriteIndex());
    }

    [Fact]
    public void PinIndex_points_at_the_segment_currently_being_written()
    {
        WriteSegments(5, 6, 7);
        Assert.Equal(7, new RingBuffer(_dir).PinIndex());
    }

    [Fact]
    public void Prune_keeps_the_retention_window_plus_a_little_slack()
    {
        WriteSegments(Enumerable.Range(0, 40).ToArray());
        var ring = new RingBuffer(_dir);

        ring.Prune(retentionSeconds: 10, keepFromIndex: null);

        var left = Directory.GetFiles(_dir, "seg_*.ts").Length;
        // 10s of retention plus two segments of slack, so a save racing a prune still works.
        Assert.Equal(12, left);
    }

    [Fact]
    public void Prune_leaves_a_pinned_recording_untouched()
    {
        WriteSegments(Enumerable.Range(0, 40).ToArray());
        var ring = new RingBuffer(_dir);

        // A recording pinned at 5 must survive even though retention is far shorter.
        ring.Prune(retentionSeconds: 10, keepFromIndex: 5);

        var remaining = Directory.GetFiles(_dir, "seg_*.ts")
            .Select(f => int.Parse(Path.GetFileNameWithoutExtension(f)[4..]))
            .OrderBy(i => i)
            .ToArray();

        Assert.Equal(5, remaining.First());
        Assert.Equal(39, remaining.Last());
    }

    [Fact]
    public void Prune_does_nothing_when_under_the_retention_window()
    {
        WriteSegments(0, 1, 2);
        var ring = new RingBuffer(_dir);
        ring.Prune(retentionSeconds: 30, keepFromIndex: null);
        Assert.Equal(3, Directory.GetFiles(_dir, "seg_*.ts").Length);
    }

    [Fact]
    public void Prepare_clears_segments_left_by_a_previous_run()
    {
        WriteSegments(0, 1, 2);
        var ring = new RingBuffer(_dir);
        ring.Prepare();
        Assert.Empty(Directory.GetFiles(_dir, "seg_*.ts"));
    }

    [Fact]
    public void Stats_reports_completed_segments_and_total_bytes()
    {
        WriteSegments(0, 1, 2, 3);     // 4 files x 1024 bytes
        var stats = new RingBuffer(_dir).Stats();

        Assert.Equal(3, stats.CompletedSegments);   // newest is in progress
        Assert.Equal(4096, stats.Bytes);
        Assert.Equal(3.0, stats.Seconds);
        Assert.True(stats.FreeBytes > 0, "free space should be reported for a real volume");
    }

    [Fact]
    public void Stats_are_cached_rather_than_recomputed_per_call()
    {
        WriteSegments(0, 1);
        var ring = new RingBuffer(_dir);
        var first = ring.Stats();

        WriteSegments(2, 3, 4);       // changes on disk within the cache window

        Assert.Equal(first.Bytes, ring.Stats().Bytes);
    }

    [Fact]
    public void Files_that_are_not_segments_are_ignored()
    {
        WriteSegments(0, 1, 2);
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "ignore me");
        File.WriteAllText(Path.Combine(_dir, "seg_bogus.ts"), "ignore me too");

        var ring = new RingBuffer(_dir);
        Assert.Equal(new[] { 0, 1 }, ring.CompletedSegments().Select(s => s.Index));
    }

    [Fact]
    public void A_missing_directory_behaves_as_an_empty_ring()
    {
        var ring = new RingBuffer(Path.Combine(_dir, "does-not-exist"));
        Assert.Empty(ring.CompletedSegments());
        Assert.Equal(0, ring.NextWriteIndex());
        Assert.Equal(0, ring.Stats().Bytes);
    }
}
