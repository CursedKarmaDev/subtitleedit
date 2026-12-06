using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using SkiaSharp;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrRegionRecoveryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vocr_recovery_" + Guid.NewGuid().ToString("N"));
    private static readonly SKRect Sign = new(25, 30, 165, 70);
    private static readonly SKRect Bottom = new(245, 120, 425, 162);
    private static readonly SKRect Top = new(320, 10, 410, 52);

    public VideoOcrRegionRecoveryTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, true);
    private string FileName(int frame) => Path.Combine(_folder, $"img{frame:000000}.jpg");
    private static int Frame(VideoOcrFrameGroup group) => int.Parse(Path.GetFileNameWithoutExtension(group.RepresentativeFileName)[3..]);

    private void WriteFrame(int frame, params (SKRect Area, int Variant)[] texts)
    {
        using var bitmap = new SKBitmap(720, 180);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var background = new SKPaint { Color = SKColors.Black };
            using var glyph = new SKPaint { Color = SKColors.White };
            foreach (var (area, variant) in texts)
            {
                canvas.DrawRect(area.Left - 4, area.Top - 4, area.Width + 8, area.Height + 8, background);
                for (var column = 0; column < 3; column++)
                {
                    canvas.DrawRect(area.Left + 8 + variant * 12 + column * 10, area.Top + 6, 5, area.Height - 12, glyph);
                }
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(FileName(frame), data.ToArray());
    }

    private static PaddleOcrTextRegion Region(SKRect area, string text) => new()
    {
        Text = text,
        Confidence = 0.99,
        BoundingBox = new PaddleOcrBoundingBox(new(area.Left, area.Top), new(area.Right, area.Top),
            new(area.Right, area.Bottom), new(area.Left, area.Bottom)),
    };

    private VideoOcrFrameGroup Group(int start, int end, int representative, params PaddleOcrTextRegion[] regions) => new()
    {
        StartFrame = start,
        EndFrame = end,
        OffsetMs = 218_750,
        RepresentativeFileName = FileName(representative),
        Text = string.Join(Environment.NewLine, regions.Select(region => region.Text)),
        OcrRegions = regions,
    };

    private static void SetRead(VideoOcrFrameGroup group, params PaddleOcrTextRegion[] regions)
    {
        group.OcrRegions = regions;
        group.Text = string.Join(Environment.NewLine, regions.Select(region => region.Text));
        group.Confidence = 0.99;
    }

    [Fact]
    public async Task RefineAsync_RecoversStableMissingCaptionWithoutCopyingNeighborTextAndKeepsOmittedSign()
    {
        for (var frame = 0; frame < 12; frame++)
        {
            // The neighboring caption has different strokes and different text. Geometry
            // is still useful, but a neighboring text/mask match cannot be required.
            WriteFrame(frame, (Sign, 0), (Bottom, frame < 10 ? 0 : 1));
        }
        var original = Group(0, 9, 5, Region(Sign, "sign"));
        var range = new List<VideoOcrFrameGroup> { original, Group(10, 11, 10, Region(Sign, "sign"), Region(Bottom, "neighbor")) };
        var read = new List<string>();
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                Assert.DoesNotContain(group.RepresentativeFileName, read);
                read.Add(group.RepresentativeFileName);
                Assert.InRange(Frame(group), 0, 9);
                SetRead(group, Region(Bottom, "稍安勿躁")); // this read misses the known sign
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Single(read);
        Assert.Equal(2, range.Count);
        Assert.Equal((0, 9), (range[0].StartFrame, range[0].EndFrame));
        Assert.Equal(original.RepresentativeFileName, range[0].RepresentativeFileName);
        Assert.Equal(new[] { "sign", "稍安勿躁" }, range[0].OcrRegions!.Select(region => region.Text));
        Assert.DoesNotContain("neighbor", range[0].Text);
        Assert.Equal(Bottom.MidX, range[0].OcrRegions![1].BoundingBox.Center.X);
        Assert.Equal(218_750, range[0].GetStartMs(20));
    }

    [Fact]
    public async Task RefineAsync_NewTopCaptionStartsAtItsActualRunAndDoesNotEraseBottomCaption()
    {
        for (var frame = 0; frame < 22; frame++)
        {
            WriteFrame(frame, frame < 15 ? [(Bottom, 0)] : [(Bottom, 0), (Top, 0)]);
        }
        var range = new List<VideoOcrFrameGroup>
        {
            Group(0, 19, 10, Region(Bottom, "bottom")),
            Group(20, 21, 20, Region(Bottom, "bottom"), Region(Top, "报告")),
        };
        var read = new List<string>();
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                Assert.DoesNotContain(group.RepresentativeFileName, read);
                read.Add(group.RepresentativeFileName);
                Assert.InRange(Frame(group), 15, 19);
                SetRead(group, Region(Top, "报告")); // bottom must survive this omission
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal(new[] { (0, 14), (15, 19), (20, 21) }, range.Select(group => (group.StartFrame, group.EndFrame)));
        Assert.Single(read);
        Assert.DoesNotContain(range[0].OcrRegions!, region => region.Text == "报告");
        Assert.Contains(range[1].OcrRegions!, region => region.Text == "报告");
        Assert.All(range, group => Assert.Contains(group.OcrRegions!, region => region.Text == "bottom"));
        Assert.All(range, group => Assert.InRange(Frame(group), group.StartFrame, group.EndFrame));
        Assert.All(range, group => Assert.Equal(218_750, group.OffsetMs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefineAsync_IntervalWithoutAnObservedRepresentativeGetsItsOwnRead(bool childReadsOnlyClutter)
    {
        for (var frame = 0; frame < 13; frame++)
        {
            WriteFrame(frame, frame is >= 4 and <= 6 or >= 11 ? [(Bottom, 0), (Top, 0)] : [(Bottom, 0)]);
        }
        var range = new List<VideoOcrFrameGroup>
        {
            Group(0, 10, 9, Region(Bottom, "bottom")),
            Group(11, 12, 11, Region(Bottom, "bottom"), Region(Top, "top")),
        };
        var read = new List<int>();
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                var frame = Frame(group);
                Assert.DoesNotContain(frame, read);
                read.Add(frame);
                var clutter = Region(Sign, "clutter");
                clutter.Confidence = 0.44;
                SetRead(group, frame is >= 4 and <= 6
                    ? [Region(Bottom, "bottom"), Region(Top, "top")]
                    : childReadsOnlyClutter ? [clutter] : [Region(Bottom, "bottom")]);
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal(new[] { (0, 3), (4, 6), (7, 10), (11, 12) }, range.Select(group => (group.StartFrame, group.EndFrame)));
        Assert.Equal(2, read.Count);
        Assert.Contains(read, frame => frame >= 0 && frame <= 3);
        Assert.Contains(read, frame => frame >= 4 && frame <= 6);
        Assert.All(range, group => Assert.InRange(Frame(group), group.StartFrame, group.EndFrame));
        Assert.DoesNotContain(range[0].OcrRegions!, region => region.Text == "top");
        Assert.DoesNotContain(range[2].OcrRegions!, region => region.Text == "top");
        Assert.All(range, group => Assert.Contains(group.OcrRegions!, region => region.Text == "bottom"));
        Assert.DoesNotContain(range.SelectMany(group => group.OcrRegions!), region => region.Text == "clutter");
    }

    [Fact]
    public async Task RefineAsync_ResidualSceneryCannotCopyTheNeighborsRecognizedText()
    {
        for (var frame = 0; frame < 12; frame++)
        {
            WriteFrame(frame, (Sign, 0), (Bottom, 0));
        }
        var original = Group(0, 9, 5, Region(Sign, "sign"));
        var range = new List<VideoOcrFrameGroup> { original, Group(10, 11, 10, Region(Sign, "sign"), Region(Bottom, "neighbor")) };
        var count = 0;
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            count += pending.Count;
            foreach (var group in pending)
            {
                SetRead(group, Region(Sign, "sign")); // no newly recognized caption
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Same(original, range[0]);
        Assert.Equal("sign", range[0].Text);
    }

    [Fact]
    public async Task RefineAsync_NeverUsesGeometryFromADifferentTimeRange()
    {
        for (var frame = 0; frame < 4; frame++)
        {
            WriteFrame(frame, (Sign, 0), (Bottom, 0));
        }
        var firstRange = new List<VideoOcrFrameGroup> { Group(0, 3, 1, Region(Sign, "sign")) };
        var secondRange = new List<VideoOcrFrameGroup> { Group(0, 3, 2, Region(Bottom, "unrelated range")) };
        secondRange[0].OffsetMs = 500_000;
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token) => throw new InvalidOperationException("No cross-range discovery allowed");

        await VideoOcrRegionGrouper.RefineAsync([firstRange, secondRange], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal("sign", Assert.Single(firstRange).Text);
        Assert.Equal("unrelated range", Assert.Single(secondRange).Text);
    }

    [Fact]
    public async Task RefineAsync_DiscoveryBudgetBelongsToCoarseGroupEvenAfterManyKnownRegionSplits()
    {
        for (var frame = 0; frame < 14; frame++)
        {
            WriteFrame(frame, (Sign, frame < 12 ? frame / 2 % 3 : 0), (Bottom, 0));
        }
        var range = new List<VideoOcrFrameGroup>
        {
            Group(0, 11, 5, Region(Sign, "sign2")),
            Group(12, 13, 12, Region(Sign, "sign0"), Region(Bottom, "caption")),
        };
        var files = new HashSet<string> { FileName(5), FileName(12) };
        var discovery = new List<int>();
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                Assert.True(files.Add(group.RepresentativeFileName), "Every actual OCR file must be unique");
                var frame = Frame(group);
                if (group.StartFrame == group.EndFrame)
                {
                    discovery.Add(frame);
                    SetRead(group, Region(Sign, "sign" + frame / 2 % 3), Region(Bottom, "caption"));
                }
                else
                {
                    SetRead(group, Region(Sign, "sign" + frame / 2 % 3));
                }
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal(VideoOcrRegionRecovery.MaximumDiscoveryReadsPerInitialGroup, discovery.Count);
        Assert.True(range.Count >= 7);
        Assert.All(discovery, frame => Assert.InRange(frame, 0, 11));
        Assert.All(range, group => Assert.InRange(Frame(group), group.StartFrame, group.EndFrame));
    }

    [Fact]
    public async Task RecoverAsync_UsesTheLastUnreadFrameOfAnEvenLengthRun()
    {
        for (var frame = 0; frame < 6; frame++)
        {
            WriteFrame(frame, (Sign, 0), (Bottom, 0));
        }
        var target = Group(0, 3, 1, Region(Sign, "sign"));
        var neighbor = Group(4, 5, 4, Region(Sign, "sign"), Region(Bottom, "caption"));
        var range = new List<VideoOcrFrameGroup> { target, neighbor };
        var initial = range.ToList();
        var reads = new Dictionary<string, VideoOcrFrameGroup>
        {
            [FileName(0)] = Group(0, 0, 0, Region(Sign, "sign")),
            [FileName(1)] = target,
            [FileName(2)] = Group(2, 2, 2, Region(Sign, "sign")),
            [FileName(4)] = neighbor,
        };
        var calls = new List<int>();
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                Assert.False(reads.ContainsKey(group.RepresentativeFileName));
                calls.Add(Frame(group));
                SetRead(group, Region(Bottom, "caption"));
                reads.Add(group.RepresentativeFileName, group);
            }
            return Task.CompletedTask;
        }

        var changed = await VideoOcrRegionRecovery.RecoverAsync([range], [initial], reads, 190, 92, Ocr, CancellationToken.None);

        Assert.True(changed);
        Assert.Equal(new[] { 3 }, calls);
        Assert.Equal(new[] { "sign", "caption" }, range[0].OcrRegions!.Select(region => region.Text));
    }

    [Fact]
    public async Task RecoverAsync_DoesNotCarryAKnownSignWhenItsPixelsAreAbsentAtTheProbe()
    {
        for (var frame = 0; frame < 12; frame++)
        {
            WriteFrame(frame, frame < 5 ? [(Sign, 0)] : [(Bottom, 0)]);
        }
        // Exercise the preservation guard directly: the normal known-region pass would
        // already split this changing sign, but recovery must not assume it is present.
        var target = Group(0, 9, 2, Region(Sign, "sign"));
        var neighbor = Group(10, 11, 10, Region(Bottom, "caption"));
        var range = new List<VideoOcrFrameGroup> { target, neighbor };
        var initial = range.ToList();
        var reads = new Dictionary<string, VideoOcrFrameGroup>
        {
            [target.RepresentativeFileName] = target,
            [neighbor.RepresentativeFileName] = neighbor,
        };
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                SetRead(group, Region(Bottom, "caption"));
                reads.Add(group.RepresentativeFileName, group);
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionRecovery.RecoverAsync([range], [initial], reads, 190, 92, Ocr, CancellationToken.None);

        Assert.Equal(new[] { (0, 4), (5, 9), (10, 11) }, range.Select(group => (group.StartFrame, group.EndFrame)));
        Assert.Equal("sign", Assert.Single(range[0].OcrRegions!).Text);
        Assert.Equal("caption", Assert.Single(range[1].OcrRegions!).Text);
    }

    [Theory]
    [InlineData(0.44)]
    [InlineData(0.749)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task RefineAsync_RejectsUncertainNewRegionAndPreservesOriginalFallback(double newConfidence)
    {
        for (var frame = 0; frame < 12; frame++)
        {
            WriteFrame(frame, (Sign, 0), (Bottom, 0));
        }
        var known = Region(Sign, "original fallback");
        known.Confidence = 0.40;
        var original = Group(0, 9, 5, known);
        var range = new List<VideoOcrFrameGroup> { original, Group(10, 11, 10, Region(Bottom, "hint")) };
        var calls = 0;
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            calls += pending.Count;
            foreach (var group in pending)
            {
                var clutter = Region(Bottom, "富");
                clutter.Confidence = newConfidence;
                SetRead(group, clutter);
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.True(calls > 0);
        Assert.Same(original, range[0]);
        Assert.Equal("original fallback", range[0].Text);
        Assert.Equal(0.40, Assert.Single(range[0].OcrRegions!).Confidence);
        Assert.DoesNotContain(range.SelectMany(group => group.OcrRegions!), region => region.Text == "富");
    }

    [Fact]
    public async Task RefineAsync_LargerNewBoxCannotEraseAVisuallyConfirmedKnownSign()
    {
        for (var frame = 0; frame < 22; frame++)
        {
            WriteFrame(frame, frame < 10 ? [(Sign, 0)] : [(Sign, 0), (Bottom, 0)]);
        }
        var range = new List<VideoOcrFrameGroup>
        {
            Group(0, 19, 3, Region(Sign, "known sign")),
            Group(20, 21, 20, Region(Sign, "known sign"), Region(Bottom, "新字幕")),
        };
        Task Ocr(List<VideoOcrFrameGroup> pending, CancellationToken token)
        {
            foreach (var group in pending)
            {
                // A detector may enclose the known sign but read only the new caption.
                SetRead(group, Region(new SKRect(20, 25, 430, 165), "新字幕"));
            }
            return Task.CompletedTask;
        }

        await VideoOcrRegionGrouper.RefineAsync([range], 190, 92, Ocr, null, CancellationToken.None);

        Assert.Equal(new[] { (0, 9), (10, 19), (20, 21) }, range.Select(group => (group.StartFrame, group.EndFrame)));
        Assert.All(range, group => Assert.Contains(group.OcrRegions!, region => region.Text == "known sign"));
        Assert.Contains(range[1].OcrRegions!, region => region.Text == "新字幕");
        Assert.Equal(Sign.MidX, range[1].OcrRegions!.Single(region => region.Text == "known sign").BoundingBox.Center.X);
    }
}
