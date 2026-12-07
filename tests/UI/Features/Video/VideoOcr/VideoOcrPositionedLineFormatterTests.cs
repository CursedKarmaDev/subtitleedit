using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrPositionedLineFormatterTests
{
    private static VideoOcrFrameGroup Observation(int first, int last, double x, double y, double offset = 0,
        double width = 100, double height = 20) => new()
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
                BoundingBox = new PaddleOcrBoundingBox(new(x - width / 2, y - height / 2),
                    new(x + width / 2, y - height / 2), new(x + width / 2, y + height / 2),
                    new(x - width / 2, y + height / 2)),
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

    [Fact]
    public void Project_StabilizesSmallDetectorJitterInTheUsers4KDialogueBand()
    {
        // The OCR input is 720px wide: these subpixel variations become roughly
        // 5-11px jumps on a 3840px canvas if every detection is exported separately.
        var groups = new[]
        {
            Observation(0, 0, 357.1, 376.8, height: 26),
            Observation(1, 10, 358.5, 377.6, height: 26),
            Observation(11, 11, 359, 378.5, height: 26),
            Observation(12, 19, 358.3, 377.5, height: 26),
        };
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 1000, Text = "Stable dialogue", RegionGroups = groups,
        };

        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 3840d / 720, 3840, 2160));

        Assert.Equal((0d, 1000d), (part.StartMs, part.EndMs));
        Assert.Equal(line.Text, part.Text);
        Assert.Equal(VideoOcrPositionedLineFormatter.MakePositionTag(groups[1].OcrRegions![0],
            0, 0, 3840d / 720, 3840, 2160), part.Tag);
    }

    [Theory]
    [InlineData(0.25)]
    [InlineData(1)]
    [InlineData(4)]
    public void Project_StabilizationIsIndependentOfOcrImageScaleAndCrop(double inputScale)
    {
        VideoOcrFrameGroup At(int first, int last, double x, double y) =>
            Observation(first, last, x * inputScale, y * inputScale,
                width: 100 * inputScale, height: 20 * inputScale);
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 500, Text = "Same subtitle",
            RegionGroups = new[] { At(0, 5, 100, 200), At(6, 7, 100.8, 199.8), At(8, 9, 101.2, 200.8) },
        };

        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, 20,
            400, 500, 1 / inputScale, 3840, 2160));

        Assert.Equal(@"{\an5\pos(500,685)}", part.Tag);
        Assert.Equal((0d, 500d), (part.StartMs, part.EndMs));
    }

    [Fact]
    public void Project_WeightsObservedAnchorByDurationInsteadOfNumberOfFragments()
    {
        var groups = new List<VideoOcrFrameGroup> { Observation(0, 39, 101.5, 100) };
        groups.AddRange(Enumerable.Range(40, 5).Select(frame => Observation(frame, frame, 100, 100)));
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 2250, Text = "Stable dialogue", RegionGroups = groups,
        };

        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 2, 3840, 2160));

        Assert.Equal(@"{\an5\pos(203,185)}", part.Tag);
        Assert.Equal((0d, 2250d), (part.StartMs, part.EndMs));
    }

    [Fact]
    public void Project_PreservesSlowRealMovementEvenWhenEveryIndividualStepIsSmall()
    {
        var groups = Enumerable.Range(0, 10)
            .Select(i => Observation(i * 2, i * 2 + 1, 100 + i, 100 + i))
            .ToList();
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 1000, Text = "Moving note", RegionGroups = groups,
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(10, parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.Equal((i * 100d, (i + 1) * 100d), (parts[i].StartMs, parts[i].EndMs));
            Assert.Equal($@"{{\an5\pos({100 + i},{85 + i})}}", parts[i].Tag);
        }
    }

    [Fact]
    public void Project_KeepsIdenticalSimultaneousTextInSeparateRegions()
    {
        var upper = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 500, Text = "+999", RegionTrackId = 0,
            RegionGroups = new[] { Observation(0, 5, 100, 100), Observation(6, 9, 101, 100) },
        };
        var lower = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 500, Text = "+999", RegionTrackId = 1,
            RegionGroups = new[] { Observation(0, 5, 500, 315), Observation(6, 9, 501, 315) },
        };

        var upperPart = Assert.Single(VideoOcrPositionedLineFormatter.Project(upper, 20, 0, 0, 1, 3840, 2160));
        var lowerPart = Assert.Single(VideoOcrPositionedLineFormatter.Project(lower, 20, 0, 0, 1, 3840, 2160));

        Assert.Equal(@"{\an5\pos(100,85)}", upperPart.Tag);
        Assert.Equal(@"{\an5\pos(500,300)}", lowerPart.Tag);
        Assert.Equal((0d, 500d), (upperPart.StartMs, upperPart.EndMs));
        Assert.Equal((0d, 500d), (lowerPart.StartMs, lowerPart.EndMs));
    }

    [Fact]
    public void Project_DoesNotBorrowAnAnchorOrBridgeAPauseBetweenTextRuns()
    {
        var first = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 500, Text = "Again", RegionTrackId = 0,
            RegionGroups = new[] { Observation(0, 5, 100, 100), Observation(6, 9, 101, 100) },
        };
        var second = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 800, EndMs = 1300, Text = "Again", RegionTrackId = 0,
            RegionGroups = new[] { Observation(16, 21, 200, 200), Observation(22, 25, 201, 200) },
        };

        var firstPart = Assert.Single(VideoOcrPositionedLineFormatter.Project(first, 20, 0, 0, 1, 3840, 2160));
        var secondPart = Assert.Single(VideoOcrPositionedLineFormatter.Project(second, 20, 0, 0, 1, 3840, 2160));

        Assert.Equal((0d, 500d), (firstPart.StartMs, firstPart.EndMs));
        Assert.Equal((800d, 1300d), (secondPart.StartMs, secondPart.EndMs));
        Assert.Equal(@"{\an5\pos(100,85)}", firstPart.Tag);
        Assert.Equal(@"{\an5\pos(200,185)}", secondPart.Tag);
    }

    [Fact]
    public void Project_StabilizesOnlyPositionsInsideRefinedBoundaries()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 150, EndMs = 375, Text = "Trimmed subtitle",
            RegionGroups = new[]
            {
                Observation(0, 1, 500, 500), Observation(2, 3, 100, 100),
                Observation(4, 7, 101, 100), Observation(8, 9, 600, 600),
            },
        };

        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160));

        Assert.Equal((150d, 375d), (part.StartMs, part.EndMs));
        Assert.Equal(@"{\an5\pos(101,85)}", part.Tag);
    }

    [Fact]
    public void Project_BridgedTextRunKeepsSmallPositionChangesAcrossUnobservedFrames()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 12, EndMs = 485, Text = "Continuous text",
            RegionGroups = new[] { Observation(0, 2, 100, 100), Observation(8, 9, 101, 100) },
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(2, parts.Count);
        Assert.Equal((12d, 400d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((400d, 485d), (parts[1].StartMs, parts[1].EndMs));
        Assert.Equal(@"{\an5\pos(100,85)}", parts[0].Tag);
        Assert.Equal(@"{\an5\pos(101,85)}", parts[1].Tag);
    }

    [Fact]
    public void Project_MissingGeometryCannotCertifyPositionContinuity()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 500, Text = "Partially positioned text",
            RegionGroups = new[]
            {
                Observation(0, 3, 100, 100),
                new VideoOcrFrameGroup { StartFrame = 4, EndFrame = 5, Text = "Partially positioned text" },
                Observation(6, 9, 101, 100),
            },
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(2, parts.Count);
        Assert.Equal((0d, 300d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((300d, 500d), (parts[1].StartMs, parts[1].EndMs));
        Assert.Equal(@"{\an5\pos(100,85)}", parts[0].Tag);
        Assert.Equal(@"{\an5\pos(101,85)}", parts[1].Tag);
    }

    [Fact]
    public void Project_OversizedDetectionDoesNotMakeRealMovementEligibleForStabilization()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 1000, Text = "Changing detector bounds",
            RegionGroups = new[]
            {
                Observation(0, 9, 100, 100), Observation(10, 19, 100, 110, width: 500, height: 200),
            },
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(2, parts.Count);
        Assert.Equal((0d, 500d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((500d, 1000d), (parts[1].StartMs, parts[1].EndMs));
        Assert.NotEqual(parts[0].Tag, parts[1].Tag);
    }

    [Theory]
    [InlineData(3840, 2160, 4)]
    [InlineData(1920, 1080, 2)]
    public void Project_PreservesVisibleMovementOfLargeSignsRelativeToVideoResolution(
        int videoWidth, int videoHeight, double scale)
    {
        // Both boxes are large enough for a ten-percent box threshold to hide this
        // move. Its screen distance is 20px at 4K or 10px at 1080p, so retain it.
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 0, EndMs = 1000, Text = "Moving large sign",
            RegionGroups = new[]
            {
                Observation(0, 9, 100, 100, width: 200, height: 100),
                Observation(10, 19, 105, 100, width: 200, height: 100),
            },
        };

        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, scale, videoWidth, videoHeight);

        Assert.Equal(2, parts.Count);
        Assert.Equal((0d, 500d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((500d, 1000d), (parts[1].StartMs, parts[1].EndMs));
        Assert.NotEqual(parts[0].Tag, parts[1].Tag);
    }

    [Fact]
    public void Project_LeavesGeometryFreeLinesToTheExistingFallback()
    {
        var line = new VideoOcrLineBuilder.OcrLine
        {
            StartMs = 10, EndMs = 510, Text = "No bounding box",
            RegionGroups = new[] { new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 9, Text = "No bounding box" } },
        };

        Assert.Empty(VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160));
    }
}
