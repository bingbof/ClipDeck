using System;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// A five minute recording once came back as thirty three seconds with no error reported
/// anywhere: the save skipped segments that pruning had deleted underneath it. These pin
/// down the check that now makes that visible.
/// </summary>
public sealed class SaveResultTests
{
    private static SaveResult Save(int requested, int missing, double seconds) =>
        new(Ok: true, Path: @"C:\clips\x.mp4", Error: null,
            Elapsed: TimeSpan.FromSeconds(1),
            SegmentsRequested: requested, SegmentsMissing: missing, DurationSeconds: seconds);

    [Fact]
    public void A_clip_matching_its_segment_count_is_not_flagged()
    {
        Assert.False(Save(requested: 300, missing: 0, seconds: 300).LooksTruncated);
    }

    [Fact]
    public void A_clip_far_shorter_than_its_segment_count_is_flagged()
    {
        // The exact shape of the bug that prompted this check.
        Assert.True(Save(requested: 304, missing: 270, seconds: 33).LooksTruncated);
    }

    [Fact]
    public void Small_shortfalls_are_tolerated()
    {
        // The last segment is always partial, so an exact match is not expected.
        Assert.False(Save(requested: 30, missing: 0, seconds: 29).LooksTruncated);
    }

    [Fact]
    public void Very_short_saves_are_not_flagged_on_rounding_alone()
    {
        Assert.False(Save(requested: 3, missing: 0, seconds: 2).LooksTruncated);
    }

    [Fact]
    public void A_failed_save_is_never_reported_as_truncated()
    {
        var failed = new SaveResult(false, null, "boom", TimeSpan.Zero, 300, 0, 0);
        Assert.False(failed.LooksTruncated);
    }

    [Fact]
    public void An_unknown_duration_cannot_trigger_the_warning()
    {
        // ffprobe may be unavailable; absence of evidence is not evidence of truncation.
        Assert.False(Save(requested: 300, missing: 0, seconds: 0).LooksTruncated);
    }
}
