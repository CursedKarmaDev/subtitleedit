using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrPositionedLineFormatterTests
{
    private static VideoOcrFrameGroup Observation(int first, int last, double x, double y, double offset = 0) => new()
    {
        StartFrame = first,
        EndFrame = last,
        OffsetMs = offset,
        Text = "Stable dialogue",
        OcrRegions = new[]
        {
            new PaddleOcrTextRegion
            {
                Text = "Stable dialogue",
                Confidence = 0.99,
                BoundingBox = new PaddleOcrBoundingBox(new(x - 50, y - 10), new(x + 50, y - 10),
                    new(x + 50, y + 10), new(x - 50, y + 10)),
            },
        },
    };

    [Fact]
    public void Project_KeepsShortPositionSegmentsOfAValidLongSubtitle()
    {
        var groups = Enumerable.Range(0, 10)
            .Select(i => Observation(i * 2, i * 2 + 1, 100, i % 2 == 0 ? 100 : 103))
            .ToList();
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 1000, Text = "Stable dialogue", RegionTrackId = 0, RegionGroups = groups,
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(10, parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.Equal(i * 100, parts[i].StartMs);
            Assert.Equal((i + 1) * 100, parts[i].EndMs);
            Assert.Equal($@"{{\an5\pos(100,{(i % 2 == 0 ? 85 : 88)})}}", parts[i].Tag);
            Assert.Equal(line.Text, parts[i].Text);
        }
    }

    [Fact]
    public void Project_MergesOnlyIdenticalPositionsAndKeepsRefinedBoundaries()
    {
        var groups = new[]
        {
            Observation(10, 11, 100, 100, 5000),
            Observation(12, 13, 100, 100, 5000),
            Observation(14, 15, 100, 103, 5000),
            Observation(16, 17, 100, 103, 5000),
        };
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 5480, EndMs = 5875, Text = "Stable dialogue", RegionGroups = groups,
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(2, parts.Count);
        Assert.Equal((5480d, 5700d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((5700d, 5875d), (parts[1].StartMs, parts[1].EndMs));
        Assert.NotEqual(parts[0].Tag, parts[1].Tag);
    }

    [Fact]
    public void Project_AppliesCropScaleAndAssOffsetToEachOriginalPosition()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 500, Text = "Text",
            RegionGroups = new[] { Observation(0, 9, 100, 80) },
        };

        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, 20, 200, 300, 2, 3840, 2160));

        Assert.Equal(@"{\an5\pos(400,445)}", part.Tag);
        Assert.Equal((0d, 500d), (part.StartMs, part.EndMs));
    }

    [Fact]
    public void Project_TrimsPositionsOutsideRefinedLineWithoutCreatingNegativeSegments()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 75, EndMs = 160, Text = "Text",
            RegionGroups = new[]
            {
                Observation(0, 1, 100, 100), Observation(2, 3, 110, 100), Observation(4, 5, 120, 100),
            },
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(2, parts.Count);
        Assert.Equal((75d, 100d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((100d, 160d), (parts[1].StartMs, parts[1].EndMs));
    }
}
