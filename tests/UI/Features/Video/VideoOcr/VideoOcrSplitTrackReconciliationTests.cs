using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrSplitTrackReconciliationTests
{
    private const string Complete = "我一早就被盯上了";
    private const string Left = "我";
    private const string Right = "一早就被盯上了";

    private static PaddleOcrTextRegion Region(string text, double x, double y, double width, double height) => new()
    {
        Text = text,
        Confidence = 0.99,
        BoundingBox = new PaddleOcrBoundingBox(
            new PaddleOcrPoint(x, y), new PaddleOcrPoint(x + width, y),
            new PaddleOcrPoint(x + width, y + height), new PaddleOcrPoint(x, y + height)),
    };

    private static VideoOcrLineBuilder.OcrLine Cue(
        int track, string text, double startMs, double endMs,
        double x, double y, double width, double height) => new()
    {
        RegionTrackId = track,
        Text = text,
        StartMs = startMs,
        EndMs = endMs,
        RegionGroups = new[]
        {
            new VideoOcrFrameGroup
            {
                StartFrame = 0,
                EndFrame = 9,
                Text = text,
                OcrRegions = new[] { Region(text, x, y, width, height) },
            },
        },
    };

    private static (VideoOcrLineBuilder.OcrLine Full, VideoOcrLineBuilder.OcrLine First,
        VideoOcrLineBuilder.OcrLine Second) Example() => (
        Cue(363, Complete, 527800, 529250, 281, 361, 154, 32),
        Cue(364, Left, 528100, 529000, 285, 368, 29, 20),
        Cue(365, Right, 528100, 529000, 301, 360, 137, 34));

    [Fact]
    public void Reconcile_Real0848FullReadingKeepsOnlyContinuousCaption()
    {
        var (whole, left, right) = Example();
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { left, whole, right });

        Assert.Equal(new[] { whole }, result);
        Assert.Equal((527800d, 529250d), (whole.StartMs, whole.EndMs));
        Assert.Equal(Complete, whole.Text);
        Assert.Equal(363, whole.RegionTrackId);
        Assert.Single(whole.RegionGroups!);
    }

    [Fact]
    public void Build_FullAndSplitBoxesInSameObservationCannotCreateThreeSubtitles()
    {
        var source = new VideoOcrFrameGroup
        {
            StartFrame = 0,
            EndFrame = 9,
            Text = Complete,
            OcrRegions = new[]
            {
                Region(Complete, 281, 361, 154, 32),
                Region(Left, 285, 368, 29, 20),
                Region(Right, 301, 360, 137, 34),
            },
        };

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(
            new[] { source }, 20, 80, 500, 250));
        Assert.Equal(Complete, line.Text);
        Assert.Equal((0d, 500d), (line.StartMs, line.EndMs));
        Assert.Equal(1, line.RegionGroups!.Count);
        Assert.Equal(3, source.OcrRegions!.Count); // Original detector observations remain untouched.
    }

    [Fact]
    public void Reconcile_DoesNotRemovePartialsWithoutCompleteTemporalCoverage()
    {
        var (whole, left, right) = Example();
        whole.StartMs = 528200;
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, right });

        Assert.Equal(3, result.Count);
        Assert.Contains(left, result);
        Assert.Contains(right, result);
    }

    [Fact]
    public void Reconcile_DoesNotRemoveSequentialSeparateCaptions()
    {
        var (whole, left, right) = Example();
        left.StartMs = 528100;
        left.EndMs = 528450;
        right.StartMs = 528500;
        right.EndMs = 528950;

        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, right });

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Reconcile_PreservesDistantSideLabelsEvenWithTheSameWords()
    {
        var (whole, left, right) = Example();
        left.RegionGroups = new[]
        {
            new VideoOcrFrameGroup
            {
                StartFrame = 0, EndFrame = 9, Text = Left,
                OcrRegions = new[] { Region(Left, 100, 70, 29, 20) },
            },
        };
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, right });

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Reconcile_DoesNotRemoveDistinctCaptionsWithWidePhysicalGap()
    {
        var (whole, left, right) = Example();
        right.RegionGroups = new[]
        {
            new VideoOcrFrameGroup
            {
                StartFrame = 0, EndFrame = 9, Text = Right,
                OcrRegions = new[] { Region(Right, 385, 360, 50, 34) },
            },
        };
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, right });

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Reconcile_DoesNotSuppressAStandaloneWordWithoutMatchingPair()
    {
        var (whole, left, _) = Example();
        var sign = Cue(900, "不同的标牌", 528100, 529000, 30, 30, 120, 25);
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, sign });

        Assert.Equal(3, result.Count);
        Assert.Contains(left, result);
        Assert.Contains(sign, result);
    }

    [Fact]
    public void Reconcile_DoesNotRemoveNearbyDifferentWords()
    {
        var (whole, left, _) = Example();
        var other = Cue(365, "老师被盯上了", 528100, 529000, 301, 360, 137, 34);
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, other });

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Reconcile_OnlyUsesOwnCompleteGeometryNotAnUnrelatedArea()
    {
        var (whole, left, right) = Example();
        whole.RegionGroups = null;
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, right });

        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void Reconcile_MovingHudAndIndependentIdenticalLabelsAreRetained()
    {
        var (whole, left, right) = Example();
        var side1 = Cue(400, "+999", 528100, 529000, 60, 90, 100, 30);
        var side2 = Cue(401, "+999", 528100, 529000, 390, 95, 100, 30);
        var result = VideoOcrPositionedLineBuilder.ReconcileCoveredSplitTracks(
            new[] { whole, left, right, side1, side2 });

        Assert.Equal(3, result.Count);
        Assert.Contains(whole, result);
        Assert.Contains(side1, result);
        Assert.Contains(side2, result);
    }
}
