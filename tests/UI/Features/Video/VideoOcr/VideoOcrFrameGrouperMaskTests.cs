using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using SkiaSharp;

namespace UITests.Features.Video.VideoOcr;

/// <summary>
/// Regression tests for the brightness mask: it must be thresholded at a resolution where
/// thin glyph strokes survive. Thresholding a small (96px) thumbnail directly averaged the
/// anti-aliased white strokes with their dark outlines to below the brightness minimum, so
/// frames with perfectly legible subtitles were classified blank and never OCR'ed.
/// </summary>
public class VideoOcrFrameGrouperMaskTests
{
    /// <summary>
    /// Writes a video-frame-crop-like JPEG: dark background with (optionally) thin white
    /// glyph-stroke-like lines bordered by black outlines, mimicking rendered subtitle text.
    /// </summary>
    private static string WriteFrame(string folder, string name, bool withText)
    {
        using var bitmap = new SKBitmap(720, 120);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(60, 70, 60)); // dark-ish video background

            if (withText)
            {
                // Rows of 2px-tall white strokes with 1px black outlines, spread like two
                // text lines - thin enough that a 7.5x downscale blends them to gray.
                using var outline = new SKPaint { Color = SKColors.Black };
                using var stroke = new SKPaint { Color = SKColors.White };
                foreach (var y in new[] { 40, 70 })
                {
                    for (var x = 150; x < 570; x += 14)
                    {
                        canvas.DrawRect(x - 1, y - 1, 12, 4, outline);
                        canvas.DrawRect(x, y, 10, 2, stroke);
                    }
                }
            }
        }

        var fileName = Path.Combine(folder, name);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        File.WriteAllBytes(fileName, data.ToArray());
        return fileName;
    }

    [Fact]
    public void Group_ThinBrightStrokes_AreNotBlank()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vocr_mask_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var frames = new List<string>
            {
                WriteFrame(folder, "img000000.jpg", withText: true),
                WriteFrame(folder, "img000001.jpg", withText: true),
                WriteFrame(folder, "img000002.jpg", withText: true),
            };

            var groups = VideoOcrFrameGrouper.Group(frames, 190, 92, null, CancellationToken.None);

            Assert.True(groups.Count >= 1);
            Assert.All(groups, g => Assert.False(g.IsBlank));

            // Identical frames must also land in a single group (one OCR call).
            Assert.Single(groups);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Group_NoText_IsBlank()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vocr_mask_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var frames = new List<string>
            {
                WriteFrame(folder, "img000000.jpg", withText: false),
                WriteFrame(folder, "img000001.jpg", withText: false),
            };

            var groups = VideoOcrFrameGrouper.Group(frames, 190, 92, null, CancellationToken.None);

            Assert.Single(groups);
            Assert.True(groups[0].IsBlank);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Group_TextAppears_SplitsIntoBlankAndTextGroups()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vocr_mask_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var frames = new List<string>
            {
                WriteFrame(folder, "img000000.jpg", withText: false),
                WriteFrame(folder, "img000001.jpg", withText: false),
                WriteFrame(folder, "img000002.jpg", withText: true),
                WriteFrame(folder, "img000003.jpg", withText: true),
            };

            var groups = VideoOcrFrameGrouper.Group(frames, 190, 92, null, CancellationToken.None);

            Assert.Equal(2, groups.Count);
            Assert.True(groups[0].IsBlank);
            Assert.False(groups[1].IsBlank);
            Assert.Equal(2, groups[1].StartFrame);
            Assert.Equal(3, groups[1].EndFrame);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData(190)]
    [InlineData(0)]
    public void Group_GradualDriftCannotJoinDissimilarFramesThroughTheirNeighbors(int brightnessMinimum)
    {
        const int threshold = 92;
        var folder = Path.Combine(Path.GetTempPath(), "vocr_drift_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var frames = new List<string>();
            for (var x = 0; x <= 60; x++)
            {
                using var bitmap = new SKBitmap(96, 54);
                using (var canvas = new SKCanvas(bitmap))
                {
                    canvas.Clear(SKColors.Black);
                    using var paint = new SKPaint { Color = SKColors.White };
                    canvas.DrawRect(x, 20, 30, 12, paint);
                }

                var fileName = Path.Combine(folder, $"img{x:000000}.png");
                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(fileName, data.ToArray());
                frames.Add(fileName);
            }

            var masks = frames.Select(path => VideoOcrFrameGrouper.MakeThumbnail(path, brightnessMinimum)!).ToList();
            int Similarity(byte[] a, byte[] b) => brightnessMinimum > 0
                ? VideoOcrFrameGrouper.GetMaskSimilarityPercent(a, b)
                : VideoOcrFrameGrouper.GetSimilarityPercent(a, b);

            // Every adjacent pair passes the threshold, while the first and last do not.
            // Comparing neighbors alone therefore used to produce one 61-frame group.
            for (var i = 1; i < masks.Count; i++)
            {
                Assert.True(Similarity(masks[i - 1], masks[i]) >= threshold);
            }
            Assert.True(Similarity(masks[0], masks[^1]) < threshold);

            var groups = VideoOcrFrameGrouper.Group(frames, brightnessMinimum, threshold, null, CancellationToken.None);

            Assert.True(groups.Count > 1);
            var nextFrame = 0;
            foreach (var group in groups)
            {
                Assert.False(group.IsBlank);
                Assert.Equal(nextFrame, group.StartFrame);
                Assert.InRange(group.EndFrame, group.StartFrame, frames.Count - 1);
                Assert.Equal(frames[group.StartFrame + (group.EndFrame - group.StartFrame + 1) / 2],
                    group.RepresentativeFileName);
                for (var frame = group.StartFrame; frame <= group.EndFrame; frame++)
                {
                    Assert.True(Similarity(masks[group.StartFrame], masks[frame]) >= threshold);
                }
                nextFrame = group.EndFrame + 1;
            }
            Assert.Equal(frames.Count, nextFrame);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Group_BlankAndUnreadableFramesKeepTheirBoundariesAndProgress()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vocr_unreadable_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var blank = WriteFrame(folder, "blank.jpg", withText: false);
            var text = WriteFrame(folder, "text.jpg", withText: true);
            var unreadable = Path.Combine(folder, "missing.jpg");
            var frames = new[] { unreadable, blank, blank, text, unreadable, text, unreadable, blank };
            var progress = new List<(int Current, int Total)>();

            var groups = VideoOcrFrameGrouper.Group(frames, 190, 92,
                (current, total) => progress.Add((current, total)), CancellationToken.None);

            Assert.Equal(3, groups.Count);
            Assert.True(groups[0].IsBlank);
            Assert.Equal((1, 2), (groups[0].StartFrame, groups[0].EndFrame));
            Assert.False(groups[1].IsBlank);
            Assert.Equal((3, 6), (groups[1].StartFrame, groups[1].EndFrame));
            Assert.Equal(text, groups[1].RepresentativeFileName);
            Assert.True(groups[2].IsBlank);
            Assert.Equal((7, 7), (groups[2].StartFrame, groups[2].EndFrame));
            Assert.Equal(Enumerable.Range(1, frames.Length).Select(i => (i, frames.Length)), progress);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Group_CancellationStopsBeforeTheNextFrame()
    {
        using var cancellation = new CancellationTokenSource();
        var progress = new List<int>();
        var frames = new[] { "missing-1.jpg", "missing-2.jpg", "missing-3.jpg" };

        Assert.Throws<OperationCanceledException>(() => VideoOcrFrameGrouper.Group(frames, 190, 92,
            (current, _) =>
            {
                progress.Add(current);
                if (current == 2)
                {
                    cancellation.Cancel();
                }
            }, cancellation.Token));

        Assert.Equal(new[] { 1, 2 }, progress);
    }
}
