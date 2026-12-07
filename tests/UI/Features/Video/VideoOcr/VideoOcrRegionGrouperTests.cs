using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using SkiaSharp;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrRegionGrouperTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vocr_regions_" + Guid.NewGuid().ToString("N"));
    private static readonly SKRect TextArea = new(250, 120, 430, 162);

    public VideoOcrRegionGrouperTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, true);

    private string FramePath(int index) => Path.Combine(_folder, $"img{index:000000}.jpg");

    private string WriteFrame(int index, SKColor background, Action<SKCanvas> draw)
    {
        using var bitmap = new SKBitmap(720, 180);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(background);
            draw(canvas);
        }

        // The extraction names are JPEGs, but lossless fixture bytes keep comparisons reproducible.
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        var path = FramePath(index);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static void DrawText(SKCanvas canvas, SKRect bounds, int variant)
    {
        using var background = new SKPaint { Color = SKColors.Black };
        using var glyph = new SKPaint { Color = SKColors.White };
        // Keep the text outline's immediate margin stable; only scenery beyond it changes.
        canvas.DrawRect(bounds.Left - 4, bounds.Top - 4, bounds.Width + 8, bounds.Height + 8, background);
        for (var column = 0; column < 3; column++)
        {
            canvas.DrawRect(bounds.Left + 8 + variant * 22 + column * 10,
                bounds.Top + 6, 5, bounds.Height - 12, glyph);
        }
    }

    private static PaddleOcrTextRegion Region(SKRect bounds, string text = "subtitle") => new()
    {
        Text = text,
        Confidence = 0.99,
        BoundingBox = new PaddleOcrBoundingBox(
            new PaddleOcrPoint(bounds.Left, bounds.Top),
            new PaddleOcrPoint(bounds.Right, bounds.Top),
            new PaddleOcrPoint(bounds.Right, bounds.Bottom),
            new PaddleOcrPoint(bounds.Left, bounds.Bottom)),
    };

    private VideoOcrFrameGroup Group(int start, int end, int representative,
        IReadOnlyList<PaddleOcrTextRegion>? regions, string text = "subtitle") => new()
    {
        StartFrame = start,
        EndFrame = end,
        RepresentativeFileName = FramePath(representative),
        Text = text,
        OcrRegions = regions,
    };

    [Fact]
    public void FilterTextRegions_KeepsUnreportedConfidenceAlongsideConfidentText()
    {
        var unknown = Region(TextArea, "unknown confidence");
        unknown.Confidence = 0;
        var confident = Region(TextArea, "confident");

        var result = VideoOcrRegionGrouper.FilterTextRegions([unknown, confident], 75);

        Assert.Equal(new[] { "unknown confidence", "confident" }, result.Select(region => region.Text));
    }

    [Fact]
    public void FilterTextRegions_DropsLowConfidenceClutterWhenConfidentTextExists()
    {
        var clutter = Region(TextArea, "clutter");
        clutter.Confidence = 0.60;
        var confident = Region(TextArea, "dialogue");

        var result = VideoOcrRegionGrouper.FilterTextRegions([clutter, confident], 75);

        Assert.Equal("dialogue", Assert.Single(result).Text);
    }

    [Fact]
    public void FilterTextRegions_PreservesTextWhenEveryConfidenceIsBelowThreshold()
    {
        var first = Region(TextArea, "Wait");
        first.Confidence = 0.60;
        var second = Region(TextArea, "Please");
        second.Confidence = 0.70;

        var result = VideoOcrRegionGrouper.FilterTextRegions([first, second], 75);

        Assert.Equal(new[] { "Wait", "Please" }, result.Select(region => region.Text));
    }

    [Fact]
    public void CreateMasks_MissingAndOffImageGeometryDoesNotDiscardOtherValidRegions()
    {
        var file = WriteFrame(0, SKColors.Black, canvas => DrawText(canvas, TextArea, 0));
        var missing = new PaddleOcrTextRegion { Text = "No polygon", Confidence = 0.99 };
        var outside = Region(new SKRect(800, 250, 900, 300), "Outside image");

        Assert.Null(VideoOcrRegionGrouper.CreateMasks(file, [missing, outside], 190));
        var masks = VideoOcrRegionGrouper.CreateMasks(file, [missing, Region(TextArea), outside], 190);
        Assert.NotNull(masks);
        Assert.Contains((byte)255, Assert.Single(masks));
    }

    [Fact]
    public void Split_BrightBackgroundCannotHideAChangedSubtitle()
    {
        for (var i = 0; i < 4; i++)
        {
            var variant = i < 2 ? 0 : 1;
            WriteFrame(i, SKColors.White, canvas => DrawText(canvas, TextArea, variant));
        }

        var before = VideoOcrFrameGrouper.MakeThumbnail(FramePath(0), 190)!;
        var after = VideoOcrFrameGrouper.MakeThumbnail(FramePath(2), 190)!;
        Assert.True(VideoOcrFrameGrouper.GetMaskSimilarityPercent(before, after) >= 92,
            "The bright whole-frame mask must reproduce the missed text transition.");

        var group = Group(0, 3, 2, [Region(TextArea)], "second subtitle");
        var result = VideoOcrRegionGrouper.Split(group, 190, 92, CancellationToken.None);

        Assert.Equal(new[] { (0, 1), (2, 3) }, result.Select(g => (g.StartFrame, g.EndFrame)));
        Assert.Equal(string.Empty, result[0].Text);
        Assert.Null(result[0].OcrRegions);
        Assert.Equal("second subtitle", result[1].Text);
    }

    [Fact]
    public void Split_StableTextIgnoresChangingBackgroundOutsideItsRegion()
    {
        for (var i = 0; i < 6; i++)
        {
            WriteFrame(i, i % 2 == 0 ? SKColors.White : SKColors.DarkBlue,
                canvas => DrawText(canvas, TextArea, 0));
        }

        var group = Group(0, 5, 3, [Region(TextArea)]);
        var result = VideoOcrRegionGrouper.Split(group, 190, 92, CancellationToken.None);

        var only = Assert.Single(result);
        Assert.Equal((0, 5), (only.StartFrame, only.EndFrame));
        Assert.Equal(group.Text, only.Text);
        Assert.Equal(group.RepresentativeFileName, only.RepresentativeFileName);
    }

    [Fact]
    public void Split_LargeStaticRegionCannotOutvoteASmallChangingRegion()
    {
        var large = new SKRect(10, 10, 700, 100);
        var small = new SKRect(300, 120, 420, 162);
        for (var i = 0; i < 4; i++)
        {
            var variant = i < 2 ? 0 : 1;
            WriteFrame(i, SKColors.Black, canvas =>
            {
                using var paint = new SKPaint { Color = SKColors.White };
                canvas.DrawRect(large, paint);
                DrawText(canvas, small, variant);
            });
        }

        var group = Group(0, 3, 2, [Region(large, "static sign"), Region(small, "dialogue")]);
        var result = VideoOcrRegionGrouper.Split(group, 190, 92, CancellationToken.None);

        Assert.Equal(new[] { (0, 1), (2, 3) }, result.Select(g => (g.StartFrame, g.EndFrame)));
    }

    [Fact]
    public void Split_PreservesRangeClockAndOnlyReusesTheFrameActuallyRecognized()
    {
        for (var i = 10; i <= 18; i++)
        {
            var variant = i < 12 ? 0 : i < 16 ? 1 : 2;
            WriteFrame(i, SKColors.White, canvas => DrawText(canvas, TextArea, variant));
        }

        // Frame 13 is inside the middle segment but is not that segment's default middle frame.
        var group = Group(10, 18, 13, [Region(TextArea)], "middle text");
        group.OffsetMs = 960_000;
        group.Confidence = 0.87;
        group.OcrCenterX = TextArea.MidX;
        group.OcrCenterY = TextArea.MidY;

        var result = VideoOcrRegionGrouper.Split(group, 190, 92, CancellationToken.None);

        Assert.Equal(new[] { (10, 11), (12, 15), (16, 18) }, result.Select(g => (g.StartFrame, g.EndFrame)));
        Assert.Equal(Enumerable.Range(10, 9),
            result.SelectMany(g => Enumerable.Range(g.StartFrame, g.EndFrame - g.StartFrame + 1)));
        Assert.All(result, g => Assert.Equal(960_000, g.OffsetMs));
        Assert.Equal(group.GetStartMs(20), result[0].GetStartMs(20));
        Assert.Equal(group.GetEndMs(20), result[^1].GetEndMs(20));

        Assert.Equal("middle text", result[1].Text);
        Assert.Equal(FramePath(13), result[1].RepresentativeFileName);
        Assert.Equal(0.87, result[1].Confidence);
        Assert.Equal(group.OcrCenterX, result[1].OcrCenterX);
        Assert.Equal(group.OcrCenterY, result[1].OcrCenterY);
        foreach (var unrecognized in new[] { result[0], result[2] })
        {
            Assert.Empty(unrecognized.Text);
            Assert.Null(unrecognized.OcrRegions);
        }
    }

    [Fact]
    public void Split_WithoutDetectedRegionsKeepsRecognizedTextAndTiming()
    {
        var group = Group(4, 17, 10, regions: null, text: "Text without geometry");
        group.OffsetMs = 42_000;

        var result = VideoOcrRegionGrouper.Split(group, 190, 92, CancellationToken.None);

        var only = Assert.Single(result);
        Assert.Equal((4, 17), (only.StartFrame, only.EndFrame));
        Assert.Equal(42_000, only.OffsetMs);
        Assert.Equal("Text without geometry", only.Text);
    }

    [Fact]
    public void Split_CancelledScanStopsBeforeProcessingFrames()
    {
        var group = Group(0, 3, 2, [Region(TextArea)]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            VideoOcrRegionGrouper.Split(group, 190, 92, cancellation.Token));
    }

    [Fact]
    public async Task RefineAsync_NewOcrCoordinatesRevealFurtherTextChangesWithoutRereadingStableGroups()
    {
        var firstArea = new SKRect(60, 110, 180, 152);
        var nextArea = new SKRect(480, 110, 600, 152);
        var text = new[] { "这是第一句话", "这是第二句话", "这是第三句话" };
        for (var i = 0; i < 6; i++)
        {
            var segment = i / 2;
            WriteFrame(i, SKColors.Black, canvas =>
                DrawText(canvas, segment == 0 ? firstArea : nextArea, segment));
        }

        var original = Group(0, 5, 1, [Region(firstArea, text[0])], text[0]);
        original.OffsetMs = 5_000;
        var range = new List<VideoOcrFrameGroup> { original };
        var batches = new List<int[]>();
        using var cancellation = new CancellationTokenSource();

        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken ct)
        {
            Assert.Equal(cancellation.Token, ct);
            var read = new List<int>();
            foreach (var group in pending)
            {
                Assert.Empty(group.Text);
                var name = Path.GetFileNameWithoutExtension(group.RepresentativeFileName);
                var index = int.Parse(name[3..]);
                Assert.InRange(index, 2, 5); // the original first segment is already recognized
                read.Add(index);
                group.Text = text[index / 2];
                group.OcrRegions = [Region(nextArea, group.Text)];
                group.Confidence = 0.99;
            }
            batches.Add(read.ToArray());
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, cancellation.Token);

        // The caller's range list must be replaced in place, not only a flattened temporary copy.
        Assert.Equal(new[] { (0, 1), (2, 3), (4, 5) }, range.Select(g => (g.StartFrame, g.EndFrame)));
        Assert.Equal(text, range.Select(g => g.Text));
        Assert.All(range, g => Assert.Equal(5_000, g.OffsetMs));
        Assert.Equal(2, batches.Count);
        Assert.Equal(2, batches.Sum(batch => batch.Length));

        // The second pass is meaningful only if the downstream 80% similarity merge respects
        // the observed transition: these six-character lines differ by just one character.
        var lines = VideoOcrLineBuilder.Build(range, 20, 80, 250, 0);
        Assert.Equal(text, lines.Select(line => line.Text));
        Assert.Equal(new[] { (5_000d, 5_100d), (5_100d, 5_200d), (5_200d, 5_300d) },
            lines.Select(line => (line.StartMs, line.EndMs)));
    }

    [Fact]
    public async Task RefineAsync_RangesWithIdenticalFrameNamesKeepTheirOwnResultsAndOffsets()
    {
        var firstFolder = Path.Combine(_folder, "range000");
        var secondFolder = Path.Combine(_folder, "range001");
        Directory.CreateDirectory(firstFolder);
        Directory.CreateDirectory(secondFolder);
        for (var i = 0; i < 4; i++)
        {
            var firstVariant = i < 2 ? 0 : 1;
            var firstFile = WriteFrame(i, SKColors.White, canvas => DrawText(canvas, TextArea, firstVariant));
            File.Copy(firstFile, Path.Combine(firstFolder, Path.GetFileName(firstFile)));

            var secondVariant = i < 2 ? 1 : 2;
            var secondFile = WriteFrame(i, SKColors.Black, canvas => DrawText(canvas, TextArea, secondVariant));
            File.Copy(secondFile, Path.Combine(secondFolder, Path.GetFileName(secondFile)));
        }

        var first = Group(0, 3, 1, [Region(TextArea)], "First range, first text");
        first.RepresentativeFileName = Path.Combine(firstFolder, "img000001.jpg");
        first.OffsetMs = 1_000;
        var second = Group(0, 3, 1, [Region(TextArea)], "Second range, first text");
        second.RepresentativeFileName = Path.Combine(secondFolder, "img000001.jpg");
        second.OffsetMs = 9_000;
        var firstRange = new List<VideoOcrFrameGroup> { first };
        var secondRange = new List<VideoOcrFrameGroup> { second };
        var batches = 0;

        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken ct)
        {
            batches++;
            Assert.Equal(2, pending.Count);
            Assert.Equal(2, pending.Select(group => group.RepresentativeFileName).Distinct().Count());
            Assert.Single(pending.Select(group => Path.GetFileName(group.RepresentativeFileName)).Distinct());
            foreach (var group in pending)
            {
                var inFirstRange = Path.GetDirectoryName(group.RepresentativeFileName) == firstFolder;
                group.Text = inFirstRange ? "First range, second text" : "Second range, second text";
                group.OcrRegions = [Region(TextArea, group.Text)];
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([firstRange, secondRange], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal(1, batches);
        Assert.Equal(new[] { "First range, first text", "First range, second text" }, firstRange.Select(group => group.Text));
        Assert.Equal(new[] { "Second range, first text", "Second range, second text" }, secondRange.Select(group => group.Text));
        Assert.Equal(new[] { (1_000d, 1_100d), (1_100d, 1_200d) },
            firstRange.Select(group => (group.GetStartMs(20), group.GetEndMs(20))));
        Assert.Equal(new[] { (9_000d, 9_100d), (9_100d, 9_200d) },
            secondRange.Select(group => (group.GetStartMs(20), group.GetEndMs(20))));
    }
}
