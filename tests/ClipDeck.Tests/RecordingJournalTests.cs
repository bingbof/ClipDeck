using System;
using System.IO;
using System.Linq;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// A recording cut off by a crash or a shutdown must survive the next start, which clears
/// the buffer folder; and a buffer with no unfinished recording must not grow a bogus one.
/// </summary>
public sealed class RecordingJournalTests : IDisposable
{
    private readonly string _dir;

    public RecordingJournalTests()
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
            File.WriteAllBytes(Path.Combine(_dir, $"seg_{i:D6}.ts"), new byte[188]);
    }

    private static RecordingMarker Marker(int from) =>
        new(from, new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc), AudioLayout.SeparateTracks, -220);

    [Fact]
    public void Marker_round_trips()
    {
        RecordingJournal.Write(_dir, Marker(42));
        Assert.Equal(Marker(42), RecordingJournal.Read(_dir));
        RecordingJournal.Clear(_dir);
        Assert.Null(RecordingJournal.Read(_dir));
    }

    [Fact]
    public void Without_a_marker_nothing_is_set_aside()
    {
        WriteSegments(0, 1, 2);
        Assert.Null(RecordingJournal.SetAside(_dir));
        Assert.Equal(3, Directory.GetFiles(_dir, "seg_*.ts").Length);
        Assert.Empty(RecordingJournal.Pending(_dir));
    }

    [Fact]
    public void SetAside_keeps_the_recording_and_leaves_older_buffer_behind()
    {
        WriteSegments(5, 6, 7, 8, 9, 10);
        RecordingJournal.Write(_dir, Marker(7));

        string? kept = RecordingJournal.SetAside(_dir);

        Assert.NotNull(kept);
        Assert.Equal(new[] { 7, 8, 9, 10 }, RecordingJournal.SegmentsIn(kept!, 0).Select(s => s.Index));
        // The replay buffer from before the recording stays where Prepare will clear it.
        Assert.Equal(2, Directory.GetFiles(_dir, "seg_*.ts").Length);
        Assert.Null(RecordingJournal.Read(_dir));
        Assert.Equal(Marker(7), RecordingJournal.Read(kept!));
        Assert.Equal(new[] { kept }, RecordingJournal.Pending(_dir));
    }

    [Fact]
    public void Kept_recordings_are_out_of_reach_of_buffer_clearing()
    {
        WriteSegments(0, 1, 2);
        RecordingJournal.Write(_dir, Marker(0));
        string kept = RecordingJournal.SetAside(_dir)!;

        new RingBuffer(_dir).Prepare();

        Assert.Equal(3, RecordingJournal.SegmentsIn(kept, 0).Count);
    }

    [Fact]
    public void Empty_segments_from_a_power_cut_are_skipped()
    {
        WriteSegments(3, 4);
        File.WriteAllBytes(Path.Combine(_dir, "seg_000005.ts"), Array.Empty<byte>());
        Assert.Equal(new[] { 3, 4 }, RecordingJournal.SegmentsIn(_dir, 0).Select(s => s.Index));
    }

    [Fact]
    public void A_marker_whose_segments_are_gone_is_dropped()
    {
        WriteSegments(1, 2);
        RecordingJournal.Write(_dir, Marker(50));
        Assert.Null(RecordingJournal.SetAside(_dir));
        Assert.Null(RecordingJournal.Read(_dir));
    }

    [Fact]
    public void A_corrupt_marker_is_ignored_and_removed()
    {
        WriteSegments(1, 2);
        File.WriteAllText(Path.Combine(_dir, RecordingJournal.MarkerName), "{ not json");
        Assert.Null(RecordingJournal.SetAside(_dir));
        Assert.False(File.Exists(Path.Combine(_dir, RecordingJournal.MarkerName)));
        Assert.Equal(2, Directory.GetFiles(_dir, "seg_*.ts").Length);
    }

    [Fact]
    public void Folders_that_keep_failing_stop_being_retried_but_are_not_deleted()
    {
        WriteSegments(0, 1);
        RecordingJournal.Write(_dir, Marker(0));
        string kept = RecordingJournal.SetAside(_dir)!;

        RecordingJournal.Write(kept, Marker(0) with { FailedAttempts = RecordingJournal.MaxAttempts });

        Assert.Empty(RecordingJournal.Pending(_dir));
        Assert.True(Directory.Exists(kept));
    }

    [Fact]
    public void Two_interrupted_recordings_with_the_same_start_get_separate_folders()
    {
        WriteSegments(0, 1);
        RecordingJournal.Write(_dir, Marker(0));
        string a = RecordingJournal.SetAside(_dir)!;
        WriteSegments(2, 3);
        RecordingJournal.Write(_dir, Marker(2));
        string b = RecordingJournal.SetAside(_dir)!;

        Assert.NotEqual(a, b);
        Assert.Equal(2, RecordingJournal.Pending(_dir).Count);
    }
}
