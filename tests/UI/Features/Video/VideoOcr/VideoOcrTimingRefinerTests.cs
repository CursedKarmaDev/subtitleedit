using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using SkiaSharp;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrTimingRefinerTests
{
    [Fact]
    public void PickTransition_Start_FirstSimilarFrameWins()
    {
        var frames = new List<(double, bool)>
        {
            (1000, false),
            (1040, false),
            (1080, true), // subtitle appears here
            (1120, true),
            (1160, true),
        };

        var refined = VideoOcrTimingRefiner.PickTransition(frames, findStart: true, 40);

        Assert.Equal(1080, refined);
    }

    [Fact]
    public void PickTransition_End_LastSimilarFramePlusOneStep()
    {
        var frames = new List<(double, bool)>
        {
            (1000, true),
            (1040, true), // last frame with the subtitle - it stays visible for one frame
            (1080, false),
            (1120, false),
        };

        var refined = VideoOcrTimingRefiner.PickTransition(frames, findStart: false, 40);

        Assert.Equal(1080, refined);
    }

    [Fact]
    public void PickTransition_NoSimilarFrame_ReturnsNull()
    {
        // A fade or borderline mask: nothing matches, so the coarse time must be kept.
        var frames = new List<(double, bool)>
        {
            (1000, false),
            (1040, false),
        };

        Assert.Null(VideoOcrTimingRefiner.PickTransition(frames, findStart: true, 40));
        Assert.Null(VideoOcrTimingRefiner.PickTransition(frames, findStart: false, 40));
    }

    [Fact]
    public void PickTransition_AllSimilar_StartIsWindowStart_EndIsPastWindow()
    {
        var frames = new List<(double, bool)>
        {
            (1000, true),
            (1040, true),
        };

        Assert.Equal(1000, VideoOcrTimingRefiner.PickTransition(frames, findStart: true, 40));
        Assert.Equal(1080, VideoOcrTimingRefiner.PickTransition(frames, findStart: false, 40));
    }

    [Fact]
    public void PickTransition_EmptyWindow_ReturnsNull()
    {
        var frames = new List<(double, bool)>();

        Assert.Null(VideoOcrTimingRefiner.PickTransition(frames, findStart: true, 40));
        Assert.Null(VideoOcrTimingRefiner.PickTransition(frames, findStart: false, 40));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindTransition_AllSimilarFramesDoNotProveAnAppearanceOrDisappearance(bool findStart)
    {
        var frames = new List<(double, bool)> { (1000, true), (1040, true) };

        var transition = VideoOcrTimingRefiner.FindTransition(frames, findStart, 40);

        Assert.NotNull(transition);
        Assert.False(transition.Value.IsObserved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindTransition_MatchingAndNonMatchingFramesProveTheBoundary(bool findStart)
    {
        var frames = findStart
            ? new List<(double, bool)> { (1000, false), (1040, true) }
            : new List<(double, bool)> { (1000, true), (1040, false) };

        var transition = VideoOcrTimingRefiner.FindTransition(frames, findStart, 40);

        Assert.NotNull(transition);
        Assert.True(transition.Value.IsObserved);
        Assert.Equal(1040, transition.Value.TimeMs);
    }

    [Fact]
    public void ReconcileOverlaps_ObservedStartWinsOverUnconfirmedCoarseEnd()
    {
        var lines = new[] { Line(1000, 2000), Line(1960, 3000) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, true, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(1960, lines[0].EndMs);
        Assert.Equal(1960, lines[1].StartMs);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void ReconcileOverlaps_KeepsEarlierEndPrecedenceUnlessOnlyTheStartHasEvidence(bool endObserved, bool startObserved)
    {
        var lines = new[] { Line(1000, 1980), Line(1960, 3000) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, endObserved),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, startObserved, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(1980, lines[0].EndMs);
        Assert.Equal(1980, lines[1].StartMs);
    }

    [Fact]
    public async Task RefineAsync_PreservesOverlapThatAlreadyExistedBeforeRefinement()
    {
        var lines = new List<VideoOcrLineBuilder.OcrLine> { Line(1000, 2400), Line(1800, 3000) };
        var context = new VideoOcrTimingRefiner.Context
        {
            CoarseFps = 5,
            FramesFolder = Path.Combine(Path.GetTempPath(), "missing-refinement-frames-" + Guid.NewGuid().ToString("N")),
        };

        // With no reference frames this never starts ffmpeg; the original ranges must survive.
        await VideoOcrTimingRefiner.RefineAsync(lines, context, null, CancellationToken.None);

        Assert.Equal(2400, lines[0].EndMs);
        Assert.Equal(1800, lines[1].StartMs);
    }

    [Fact]
    public void ReconcileOverlaps_DoesNotEraseARefinedShortLine()
    {
        var lines = new[] { Line(1000, 2000), Line(1800, 1900) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, true),
            new VideoOcrTimingRefiner.LineRefinement(2000, 2200, true, true),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(1800, lines[1].StartMs);
        Assert.Equal(1900, lines[1].EndMs);
    }

    [Fact]
    public void ReconcileOverlaps_DoesNotEraseThePrecedingLineToKeepANewStart()
    {
        var lines = new[] { Line(1000, 2000), Line(1000, 3000) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, true, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(2000, lines[0].EndMs);
        Assert.Equal(2000, lines[1].StartMs);
    }

    [Fact]
    public void ReconcileOverlaps_HandlesAChainWithoutUndoingMeasuredStarts()
    {
        var lines = new[] { Line(1000, 2000), Line(1960, 3000), Line(2920, 4000), Line(4200, 5000) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, true, false),
            new VideoOcrTimingRefiner.LineRefinement(3000, 4000, true, false),
            new VideoOcrTimingRefiner.LineRefinement(4200, 5000, false, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(1960, lines[0].EndMs);
        Assert.Equal(1960, lines[1].StartMs);
        Assert.Equal(2920, lines[1].EndMs);
        Assert.Equal(2920, lines[2].StartMs);
        Assert.Equal(4000, lines[2].EndMs);
        Assert.Equal(4200, lines[3].StartMs);
    }

    [Fact]
    public void ReconcileOverlaps_UsesThePrecedingLineOnEachInterleavedRegionTrack()
    {
        var lines = new[]
        {
            Line(1000, 2000, 1),
            Line(1500, 3500, 2),
            Line(1960, 3000, 1),
            Line(3460, 4500, 2),
        };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(1500, 3500, false, false),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, true, false),
            new VideoOcrTimingRefiner.LineRefinement(3500, 4500, true, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(1960, lines[0].EndMs);
        Assert.Equal(1500, lines[1].StartMs);
        Assert.Equal(3460, lines[1].EndMs);
        Assert.Equal(1960, lines[2].StartMs);
        Assert.Equal(3000, lines[2].EndMs);
        Assert.Equal(3460, lines[3].StartMs);
    }

    [Fact]
    public void ReconcileOverlaps_DoesNotAttachANewRegionStartToAnotherRegionsEnd()
    {
        var lines = new[] { Line(1000, 2000, 1), Line(1960, 3000, 2) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, true, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(2000, lines[0].EndMs);
        Assert.Equal(1960, lines[1].StartMs);
    }

    [Fact]
    public void ReconcileOverlaps_NullTrackKeepsLegacyPrecedenceWithoutTouchingInterleavedRegions()
    {
        var lines = new[] { Line(1000, 2000), Line(1500, 5000, 1), Line(1960, 3000) };
        var evidence = new[]
        {
            new VideoOcrTimingRefiner.LineRefinement(1000, 2000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(1500, 5000, false, false),
            new VideoOcrTimingRefiner.LineRefinement(2000, 3000, true, false),
        };

        VideoOcrTimingRefiner.ReconcileOverlaps(lines, evidence);

        Assert.Equal(1960, lines[0].EndMs);
        Assert.Equal(1500, lines[1].StartMs);
        Assert.Equal(5000, lines[1].EndMs);
        Assert.Equal(1960, lines[2].StartMs);
    }

    private static VideoOcrLineBuilder.OcrLine Line(double start, double end, int? regionTrackId = null) => new()
    {
        StartMs = start,
        EndMs = end,
        Text = "Text",
        RegionTrackId = regionTrackId,
    };

    [Theory]
    [InlineData(190)]
    [InlineData(0)]
    public void GetSimilarities_UsesTheBoundaryGroupsTextRegionAndIgnoresChangingBackground(int brightnessMinimum)
    {
        using var frames = new BoundaryFrames();
        frames.Write("img000004.jpg", SKColors.Black, withText: true);
        var next = frames.Write("next.png", SKColors.White, withText: true);
        var group = new VideoOcrFrameGroup { StartFrame = 4, EndFrame = 5, OcrRegions = new[] { TextRegion() } };
        var context = frames.Context(new[]
        {
            new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 3, OcrRegions = new[] { TextRegion(0, 0, 40, 30) } },
            group,
        }, brightnessMinimum);

        var reference = VideoOcrTimingRefiner.LoadCoarseMask(context, 4);
        Assert.NotNull(reference);
        Assert.NotNull(reference.RegionMasks);
        Assert.Same(group.OcrRegions, reference.Regions);
        var similarities = VideoOcrTimingRefiner.GetSimilarities(new() { (next, 1040) }, reference, context);

        Assert.True(Assert.Single(similarities).IsSimilar);
    }

    [Theory]
    [InlineData(190)]
    [InlineData(0)]
    public void GetSimilarities_TextDisappearanceIsNotHiddenByTheStaticBrightBackground(int brightnessMinimum)
    {
        using var frames = new BoundaryFrames();
        var coarse = frames.Write("img000004.jpg", SKColors.White, withText: true);
        var gone = frames.Write("gone.png", SKColors.White, withText: false);
        var context = frames.Context(new[]
        {
            new VideoOcrFrameGroup { StartFrame = 4, EndFrame = 5, OcrRegions = new[] { TextRegion() } },
        }, brightnessMinimum);

        var reference = VideoOcrTimingRefiner.LoadCoarseMask(context, 4);
        Assert.NotNull(reference);
        var fullGoneMask = VideoOcrFrameGrouper.MakeThumbnail(gone, context.BrightnessMinimum)!;
        var fullFrameSimilarity = brightnessMinimum > 0
            ? VideoOcrFrameGrouper.GetMaskSimilarityPercent(reference.FullFrameMask!, fullGoneMask)
            : VideoOcrFrameGrouper.GetSimilarityPercent(reference.FullFrameMask!, fullGoneMask);
        Assert.True(fullFrameSimilarity >= context.ImageSimilarityPercent);

        var similarities = VideoOcrTimingRefiner.GetSimilarities(new() { (coarse, 1000), (gone, 1040) }, reference, context);

        Assert.True(similarities[0].IsSimilar);
        Assert.False(similarities[1].IsSimilar);
        Assert.Equal(1040, VideoOcrTimingRefiner.PickTransition(similarities, findStart: false, 40));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetSimilarities_FallsBackToWholeFrameWithoutUsableRegionBoxes(bool invalidBox)
    {
        using var frames = new BoundaryFrames();
        var coarse = frames.Write("img000000.jpg", SKColors.Black, withText: true);
        var context = frames.Context(invalidBox
            ? new[] { new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 0, OcrRegions = new[] { new PaddleOcrTextRegion { Text = "Text" } } } }
            : Array.Empty<VideoOcrFrameGroup>());

        var reference = VideoOcrTimingRefiner.LoadCoarseMask(context, 0);
        Assert.NotNull(reference);
        Assert.Null(reference.RegionMasks);
        Assert.NotNull(reference.FullFrameMask);

        var similarities = VideoOcrTimingRefiner.GetSimilarities(new() { (coarse, 1000) }, reference, context);

        Assert.True(Assert.Single(similarities).IsSimilar);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetSimilarities_UnreadableFramesDoNotProveAppearanceOrDisappearance(bool useRegions)
    {
        using var frames = new BoundaryFrames();
        var coarse = frames.Write("img000000.jpg", SKColors.Black, withText: true);
        var corrupt = Path.Combine(Path.GetDirectoryName(coarse)!, "corrupt.png");
        File.WriteAllText(corrupt, "not an image");
        var context = frames.Context(useRegions
            ? new[] { new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 0, OcrRegions = new[] { TextRegion() } } }
            : Array.Empty<VideoOcrFrameGroup>());
        var reference = VideoOcrTimingRefiner.LoadCoarseMask(context, 0);
        Assert.NotNull(reference);

        var similarities = VideoOcrTimingRefiner.GetSimilarities(
            new() { (corrupt, 1000), (coarse, 1040), (corrupt, 1080) }, reference, context);

        Assert.Equal(1040, Assert.Single(similarities).TimeMs);
        var appearance = VideoOcrTimingRefiner.FindTransition(similarities, findStart: true, 40);
        var disappearance = VideoOcrTimingRefiner.FindTransition(similarities, findStart: false, 40);
        Assert.NotNull(appearance);
        Assert.NotNull(disappearance);
        Assert.False(appearance.Value.IsObserved);
        Assert.False(disappearance.Value.IsObserved);
    }

    [Theory]
    [InlineData(190)]
    [InlineData(0)]
    public void LoadCoarseMask_RegionOverrideIsolatesCaptionTimingFromChangingHud(int brightnessMinimum)
    {
        using var frames = new BoundaryFrames();
        frames.Write("img000000.jpg", SKColors.White, withText: true);
        var changedHud = frames.Write("changed-hud.png", SKColors.Black, withText: true);
        var captionGone = frames.Write("caption-gone.png", SKColors.White, withText: false);
        var caption = TextRegion();
        var context = frames.Context(new[]
        {
            new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 1, OcrRegions = new[] { TextRegion(0, 0, 40, 30), caption } },
        }, brightnessMinimum);
        var line = Line(0, 400, 1);
        line.RegionGroups = new[]
        {
            new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 1, OcrRegions = new[] { caption } },
        };

        var reference = VideoOcrTimingRefiner.LoadCoarseMask(context, 0, line.RegionGroups);

        Assert.NotNull(reference);
        Assert.Null(reference.FullFrameMask);
        Assert.NotNull(reference.RegionMasks);
        Assert.Single(reference.RegionMasks);
        Assert.Same(caption, Assert.Single(reference.Regions!));
        var similarities = VideoOcrTimingRefiner.GetSimilarities(
            new() { (changedHud, 40), (captionGone, 80) }, reference, context);
        Assert.True(similarities[0].IsSimilar);
        Assert.False(similarities[1].IsSimilar);

        // Null remains the legacy whole-frame/group path, where both boxes participate.
        var legacyReference = VideoOcrTimingRefiner.LoadCoarseMask(context, 0, groupsOverride: null);
        Assert.NotNull(legacyReference);
        Assert.NotNull(legacyReference.FullFrameMask);
        Assert.Equal(2, legacyReference.RegionMasks!.Length);
        var legacySimilarities = VideoOcrTimingRefiner.GetSimilarities(new() { (changedHud, 40) }, legacyReference, context);
        Assert.False(Assert.Single(legacySimilarities).IsSimilar);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadCoarseMask_UnavailableRegionOverrideDoesNotFallBackToOtherText(bool invalidBox)
    {
        using var frames = new BoundaryFrames();
        frames.Write("img000000.jpg", SKColors.White, withText: true);
        var context = frames.Context(new[]
        {
            new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 1, OcrRegions = new[] { TextRegion() } },
        });
        var groups = invalidBox
            ? new[] { new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 1, OcrRegions = new[] { new PaddleOcrTextRegion { Text = "Text" } } } }
            : Array.Empty<VideoOcrFrameGroup>();

        Assert.Null(VideoOcrTimingRefiner.LoadCoarseMask(context, 0, groups));
        Assert.NotNull(VideoOcrTimingRefiner.LoadCoarseMask(context, 0));
    }

    [Theory]
    [InlineData(190)]
    [InlineData(0)]
    public void LoadCoarseMask_EmptyRegionReferenceDoesNotUseTheBrightBackground(int brightnessMinimum)
    {
        using var frames = new BoundaryFrames();
        frames.Write("img000000.jpg", SKColors.White, withText: false);
        var groups = new[] { new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 1, OcrRegions = new[] { TextRegion() } } };
        var context = frames.Context(groups, brightnessMinimum);

        Assert.Null(VideoOcrTimingRefiner.LoadCoarseMask(context, 0, groups));
        Assert.NotNull(VideoOcrTimingRefiner.LoadCoarseMask(context, 0));
    }

    private static PaddleOcrTextRegion TextRegion(double left = 200, double top = 260, double right = 400, double bottom = 290) => new()
    {
        Text = "Text",
        BoundingBox = new PaddleOcrBoundingBox(new(left, top), new(right, top), new(right, bottom), new(left, bottom)),
    };

    private sealed class BoundaryFrames : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "vocr_boundary_" + Guid.NewGuid().ToString("N"));

        public BoundaryFrames() => Directory.CreateDirectory(_folder);

        public VideoOcrTimingRefiner.Context Context(IReadOnlyList<VideoOcrFrameGroup> groups, int brightnessMinimum = 190) => new()
        {
            FramesFolder = _folder,
            Groups = groups,
            BrightnessMinimum = brightnessMinimum,
            ImageSimilarityPercent = 92,
        };

        public string Write(string name, SKColor background, bool withText)
        {
            using var bitmap = new SKBitmap(640, 360);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(background);
                using var dark = new SKPaint { Color = SKColors.Black };
                canvas.DrawRect(160, 240, 280, 80, dark);
                if (withText)
                {
                    using var stroke = new SKPaint { Color = SKColors.White };
                    canvas.DrawRect(220, 265, 140, 12, stroke);
                }
            }

            var fileName = Path.Combine(_folder, name);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(fileName, data.ToArray());
            return fileName;
        }

        public void Dispose() => Directory.Delete(_folder, true);
    }
}
