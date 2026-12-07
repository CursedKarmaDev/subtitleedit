using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using SkiaSharp;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrVisualPositionStabilizerTests : IDisposable
{
    private const int Width = 320;
    private const int Height = 180;
    private const double Fps = 20;
    private const string Caption = "Stable caption";
    private static readonly SKRect TextArea = new(60, 100, 260, 130);
    private static readonly SKRect PartialArea = new(100, 100, 260, 130);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vocr_position_evidence_" + Guid.NewGuid().ToString("N"));

    public VideoOcrVisualPositionStabilizerTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private string FramePath(int frame) => Path.Combine(_folder, $"img{frame:000000}.jpg");

    private void WriteFrame(int frame, Action<SKCanvas>? draw = null, SKColor? background = null, int width = Width)
    {
        using var bitmap = new SKBitmap(width, Height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(background ?? SKColors.DarkBlue);
            draw?.Invoke(canvas);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(FramePath(frame), data.ToArray());
    }

    private static void DrawGlyphs(SKCanvas canvas, SKRect area, bool darkPanel = true)
    {
        using var black = new SKPaint { Color = SKColors.Black, IsAntialias = false };
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = false };
        if (darkPanel)
        {
            canvas.DrawRect(area.Left - 3, area.Top - 3, area.Width + 6, area.Height + 6, black);
        }

        // Thin, outlined H-like glyphs distributed across the complete text box.
        // No font dependency, and broad bright scenery remains distinct from strokes.
        for (var x = area.Left + 4; x <= area.Right - 12; x += 18)
        {
            canvas.DrawRect(x - 1, area.Top + 3, 3, area.Height - 6, black);
            canvas.DrawRect(x + 7, area.Top + 3, 3, area.Height - 6, black);
            canvas.DrawRect(x - 1, area.Top + area.Height / 2 - 1, 11, 3, black);
            canvas.DrawRect(x, area.Top + 4, 1, area.Height - 8, white);
            canvas.DrawRect(x + 8, area.Top + 4, 1, area.Height - 8, white);
            canvas.DrawRect(x, area.Top + area.Height / 2, 9, 1, white);
        }
    }

    private void WriteStaticFrames(int count = 6)
    {
        for (var frame = 0; frame < count; frame++)
        {
            WriteFrame(frame, canvas => DrawGlyphs(canvas, TextArea),
                frame % 2 == 0 ? SKColors.White : SKColors.DarkBlue);
        }
    }

    private static PaddleOcrTextRegion Region(SKRect area, string text = Caption) => new()
    {
        Text = text,
        Confidence = 0.99,
        BoundingBox = new PaddleOcrBoundingBox(
            new PaddleOcrPoint(area.Left, area.Top), new PaddleOcrPoint(area.Right, area.Top),
            new PaddleOcrPoint(area.Right, area.Bottom), new PaddleOcrPoint(area.Left, area.Bottom)),
    };

    private VideoOcrFrameGroup Group(int first, int last, int representative, PaddleOcrTextRegion region) => new()
    {
        StartFrame = first,
        EndFrame = last,
        RepresentativeFileName = FramePath(representative),
        Text = region.Text,
        OcrRegions = new[] { region },
    };

    private static VideoOcrLineBuilder.OcrLine Line(params VideoOcrFrameGroup[] groups) => new()
    {
        Text = Caption,
        StartMs = groups[0].GetStartMs(Fps),
        EndMs = groups[^1].GetEndMs(Fps),
        RegionGroups = groups,
    };

    private VideoOcrLineBuilder.OcrLine PartialDetectionLine() => Line(
        Group(0, 2, 0, Region(TextArea)), Group(3, 5, 5, Region(PartialArea, "caption")));

    private static Dictionary<VideoOcrLineBuilder.OcrLine, PaddleOcrTextRegion> Find(
        params VideoOcrLineBuilder.OcrLine[] lines) =>
        VideoOcrVisualPositionStabilizer.FindStableAnchors(lines, Fps, 0, 0, 1, Width, Height, CancellationToken.None);

    [Fact]
    public void Find_StableGlyphsIgnoreMovingSceneryAndPartialOcrBoxes()
    {
        WriteStaticFrames();
        var line = PartialDetectionLine();
        var originalGroups = line.RegionGroups!.ToArray();
        var originalRegion = Assert.Single(originalGroups[0].OcrRegions!);
        Assert.Equal(2, VideoOcrPositionedLineFormatter.Project(line, Fps, 0, 0, 1, Width, Height).Count);

        var anchors = Find(line);

        Assert.Same(originalRegion, anchors[line]);
        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, Fps, 0, 0, 1, Width, Height, anchors[line]));
        Assert.Equal(Caption, part.Text);
        Assert.Equal((0d, 300d), (part.StartMs, part.EndMs));
        Assert.Equal("{\\an5\\pos(160,100)}", part.Tag);
        Assert.Equal(originalGroups, line.RegionGroups);
        Assert.Equal("caption", originalGroups[1].Text);
        Assert.Equal(PartialArea.Left, Assert.Single(originalGroups[1].OcrRegions!).BoundingBox.TopLeft.X);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_MovementOnlyBetweenRepresentativeFramesCannotBeHidden(bool brightBackground)
    {
        for (var frame = 0; frame < 6; frame++)
        {
            var area = TextArea;
            if (frame == 1)
            {
                area.Offset(6, 0); // Both OCR representative frames still look unchanged.
            }
            WriteFrame(frame, canvas => DrawGlyphs(canvas, area, darkPanel: !brightBackground),
                brightBackground ? SKColors.White : SKColors.Black);
        }

        Assert.Empty(Find(PartialDetectionLine()));
    }

    [Fact]
    public void Find_BroadBrightSceneryAloneCannotCertifyAStableCaption()
    {
        for (var frame = 0; frame < 6; frame++)
        {
            WriteFrame(frame, background: SKColors.White);
        }

        Assert.Empty(Find(PartialDetectionLine()));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("blank")]
    [InlineData("size")]
    public void Find_EveryIntermediateSampleMustProvideReadableTextEvidence(string failure)
    {
        WriteStaticFrames();
        switch (failure)
        {
            case "missing": File.Delete(FramePath(1)); break;
            case "unreadable": File.WriteAllBytes(FramePath(1), new byte[] { 1, 2, 3 }); break;
            case "blank": WriteFrame(1, background: SKColors.Black); break;
            case "size": WriteFrame(1, canvas => DrawGlyphs(canvas, TextArea), width: Width - 1); break;
        }

        Assert.Empty(Find(PartialDetectionLine()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_AnOcrGapCanBeCertifiedOnlyWhenItsFramesStillExist(bool missingGapFrame)
    {
        WriteStaticFrames();
        var line = Line(Group(0, 1, 0, Region(TextArea)), Group(4, 5, 5, Region(PartialArea, "caption")));
        if (missingGapFrame)
        {
            File.Delete(FramePath(2));
        }

        var anchors = Find(line);

        Assert.Equal(!missingGapFrame, anchors.ContainsKey(line));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_OnlySpatiallyOverlappingSimultaneousRegionsPreventCertification(bool overlap)
    {
        WriteStaticFrames();
        var line = PartialDetectionLine();
        var otherArea = overlap ? new SKRect(90, 105, 150, 125) : new SKRect(10, 20, 90, 45);
        var other = Line(Group(0, 5, 0, Region(otherArea, "other sign")));
        other.Text = "other sign";

        var anchors = Find(line, other);

        Assert.Equal(!overlap, anchors.ContainsKey(line));
    }

    [Fact]
    public void Find_TrimmedTimingUsesOnlyInsideFramesAndAnInsideOcrAnchor()
    {
        WriteStaticFrames();
        File.Delete(FramePath(0));
        File.Delete(FramePath(1));
        var outside = Region(new SKRect(58, 100, 260, 130));
        var inside = Region(TextArea);
        var line = Line(Group(0, 1, 0, outside), Group(2, 3, 2, Region(PartialArea, "caption")), Group(4, 5, 5, inside));
        line.StartMs = 100;

        var anchors = Find(line);

        Assert.Same(inside, anchors[line]);
        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, Fps, 0, 0, 1, Width, Height, anchors[line]));
        Assert.Equal((100d, 300d), (part.StartMs, part.EndMs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_ExtendedTimingRequiresEvidenceBeyondTheLastOcrGroup(bool extendedFrameHasText)
    {
        WriteStaticFrames(4);
        WriteFrame(4, extendedFrameHasText ? canvas => DrawGlyphs(canvas, TextArea) : null);
        var line = Line(Group(0, 1, 0, Region(TextArea)), Group(2, 3, 2, Region(PartialArea, "caption")));
        line.EndMs = 250;

        var anchors = Find(line);

        Assert.Equal(extendedFrameHasText, anchors.ContainsKey(line));
    }

    [Fact]
    public void Find_FullTextMatchingIgnoresOcrWordSpacing()
    {
        WriteStaticFrames();
        var complete = Region(TextArea, "我 一早就被盯上了");
        var line = Line(Group(0, 2, 0, complete), Group(3, 5, 5, Region(PartialArea, "一早就被盯上了")));
        line.Text = "我一早就被盯上了";

        Assert.Same(complete, Find(line)[line]);
    }

    [Fact]
    public void Find_DifferentScanOffsetsCannotShareAVisualProof()
    {
        WriteStaticFrames();
        var line = PartialDetectionLine();
        line.RegionGroups![1].OffsetMs = 50;

        Assert.Empty(Find(line));
    }

    [Fact]
    public void Find_CancellationStopsBeforeReadingFrames()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => VideoOcrVisualPositionStabilizer.FindStableAnchors(
            new[] { PartialDetectionLine() }, Fps, 0, 0, 1, Width, Height, cancellation.Token));
    }

    [Fact]
    public void Project_CannotUseAnAnchorBorrowedFromAnotherLine()
    {
        var line = PartialDetectionLine();
        var outsideRegion = Region(TextArea);

        var parts = VideoOcrPositionedLineFormatter.Project(line, Fps, 0, 0, 1, Width, Height, outsideRegion);

        Assert.Equal(2, parts.Count);
    }
}
