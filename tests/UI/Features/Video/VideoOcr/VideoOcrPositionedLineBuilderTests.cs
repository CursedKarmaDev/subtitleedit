using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrPositionedLineBuilderTests
{
    private static PaddleOcrTextRegion Region(string text, double x, double y, double width = 100, double height = 30)
    {
        return new PaddleOcrTextRegion
        {
            Text = text,
            Confidence = 0.99,
            BoundingBox = new PaddleOcrBoundingBox(
                new PaddleOcrPoint(x, y), new PaddleOcrPoint(x + width, y),
                new PaddleOcrPoint(x + width, y + height), new PaddleOcrPoint(x, y + height)),
        };
    }

    private static VideoOcrFrameGroup Group(int startFrame, int endFrame, params PaddleOcrTextRegion[] regions)
    {
        return new VideoOcrFrameGroup
        {
            StartFrame = startFrame,
            EndFrame = endFrame,
            RepresentativeFileName = $"img{startFrame:000000}.jpg",
            Text = string.Join("\n", regions.Select(region => region.Text)),
            OcrRegions = regions,
            StartsNewTextRegion = startFrame > 0,
        };
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void Build_RealSplitSentenceUsesOneContainingBoxWithoutChangingTheInput(double scale)
    {
        // Native Paddle result at 08:47.8, range_525_532/img000057.jpg. The
        // first character and the rest of the same physical line were detected apart.
        var first = Region("我", 285 * scale, 367 * scale, 28 * scale, 21 * scale);
        first.Confidence = 0.999964714050293;
        var rest = new PaddleOcrTextRegion
        {
            Text = "一早就被盯上了",
            Confidence = 0.95929354429245,
            BoundingBox = new PaddleOcrBoundingBox(
                new PaddleOcrPoint(315 * scale, 359 * scale), new PaddleOcrPoint(436 * scale, 363 * scale),
                new PaddleOcrPoint(435 * scale, 395 * scale), new PaddleOcrPoint(314 * scale, 390 * scale)),
        };
        var group = Group(56, 57, rest, first); // Detection order must not become reading order.
        group.Text = "我 一早就被盯上了";
        group.OffsetMs = 525000;

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 0));

        Assert.Equal("我 一早就被盯上了", line.Text);
        Assert.Equal((527800d, 527900d), (line.StartMs, line.EndMs));
        var observation = Assert.Single(line.RegionGroups!);
        var merged = Assert.Single(observation.OcrRegions!);
        Assert.Equal(new PaddleOcrPoint(285 * scale, 359 * scale), merged.BoundingBox.TopLeft);
        Assert.Equal(new PaddleOcrPoint(436 * scale, 395 * scale), merged.BoundingBox.BottomRight);
        Assert.Equal(360.5 * scale, observation.OcrCenterX);
        Assert.Equal(377 * scale, observation.OcrCenterY);
        Assert.Equal(0.9796291291713715, observation.Confidence, 12);
        Assert.Equal(observation.Confidence, merged.Confidence);
        Assert.Equal(group.RepresentativeFileName, observation.RepresentativeFileName);
        Assert.Equal(2, group.OcrRegions!.Count);
        Assert.Same(rest, group.OcrRegions[0]);
        Assert.Same(first, group.OcrRegions[1]);
        Assert.Equal("我", first.Text);
        Assert.Equal("一早就被盯上了", rest.Text);
        Assert.Equal(new PaddleOcrPoint(315 * scale, 359 * scale), rest.BoundingBox.TopLeft);
        Assert.Null(group.OcrCenterX);
    }

    [Fact]
    public void Build_AlternatingSplitAndWholeDetectionsKeepTheFullSentenceDuration()
    {
        const string text = "我一早就被盯上了";
        var groups = new[]
        {
            Group(0, 1, Region(text, 285, 365, 150, 25)),
            Group(2, 3, Region("我", 285, 367, 28, 21), Region("一早就被盯上了", 315, 363, 120, 29)),
            Group(4, 5, Region(text, 285, 365, 150, 25)),
        };

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250));

        Assert.Equal(text, line.Text);
        Assert.Equal((0d, 300d), (line.StartMs, line.EndMs));
        Assert.Equal(3, line.RegionGroups!.Count);
        Assert.All(line.RegionGroups, group => Assert.Single(group.OcrRegions!));
    }

    [Fact]
    public void Build_RealSideSignsAndDialogueKeepFiveIndependentRegions()
    {
        // Native result near 03:16: two nameplates, their repeated affiliation,
        // and the spoken dialogue. A vertical-overlap-only join combines these.
        var group = Group(0, 5,
            Region("北村广野", 508, 293, 138, 34),
            Region("北村稚鸟", 70, 317, 139, 37),
            Region("[神集主战派]", 509, 330, 135, 23),
            Region("[神集主战派]", 73, 354, 136, 24),
            Region("这到底是谁干的", 294, 366, 130, 23));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(5, lines.Count);
        Assert.Equal(5, lines.Select(line => line.RegionTrackId).Distinct().Count());
        var signs = lines.Where(line => line.Text == "[神集主战派]").ToList();
        Assert.Equal(2, signs.Count);
        Assert.Equal(new[] { 141d, 576.5 }, signs.Select(line =>
            Assert.Single(line.RegionGroups!).OcrCenterX!.Value).Order());
        for (var i = 0; i < lines.Count; i++)
        {
            var retained = Assert.Single(Assert.Single(lines[i].RegionGroups!).OcrRegions!);
            Assert.Equal(group.OcrRegions![i].Text, retained.Text);
            Assert.Same(group.OcrRegions[i].BoundingBox, retained.BoundingBox);
        }
    }

    [Fact]
    public void Build_TwoSimultaneousScoreBoxesRemainSeparateFromEachOtherAndDialogue()
    {
        // Native +999 geometry near 03:02: the two score boxes partly overlap
        // vertically, but belong to different rows and must not become one text run.
        var group = Group(0, 5,
            Region("+999", 403, 134, 234, 100),
            Region("+999", 397, 226, 200, 83),
            Region("原来家里", 320, 364, 78, 24));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(3, lines.Count);
        Assert.Equal(2, lines.Count(line => line.Text == "+999"));
        Assert.Equal(new[] { 184d, 267.5 }, lines.Where(line => line.Text == "+999")
            .Select(line => Assert.Single(line.RegionGroups!).OcrCenterY!.Value).Order());
    }

    [Theory]
    [InlineData(230, 100, 100, 30)] // Same row, but too far from the first box.
    [InlineData(205, 120, 100, 30)] // Nearby X, different text row.
    [InlineData(190, 100, 100, 30)] // Substantial overlapping detections, not adjacent words.
    [InlineData(205, 80, 100, 70)]  // A much taller independent region.
    public void Build_NearbyIndependentBoxesAreNotJoined(double x, double y, double width, double height)
    {
        var group = Group(0, 5, Region("Left", 100, 100), Region("Right", x, y, width, height));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(new[] { "Left", "Right" }, lines.Select(line => line.Text));
    }

    [Fact]
    public void Build_AdjacentVerticalColumnsAreNotJoined()
    {
        var group = Group(0, 5, Region("第一列", 100, 100, 25, 100), Region("第二列", 130, 100, 25, 100));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(new[] { "第一列", "第二列" }, lines.Select(line => line.Text));
    }

    [Fact]
    public void Build_AnAmbiguousNeighbourDoesNotChooseOneOfTwoOverlappingRows()
    {
        var group = Group(0, 5,
            Region("First", 100, 100), Region("Second", 100, 105), Region("Next", 205, 102));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(new[] { "First", "Second", "Next" }, lines.Select(line => line.Text));
    }

    [Fact]
    public void Build_AChainOfAdjacentBoxesCannotDriftIntoAnotherRow()
    {
        var group = Group(0, 5,
            Region("One", 0, 0, 30, 20), Region("Two", 34, 5, 30, 20), Region("Three", 68, 10, 30, 20));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(new[] { "One Two", "Three" }, lines.Select(line => line.Text));
    }

    [Fact]
    public void Build_TheSmallestBoxLimitsTheGapThroughoutAChain()
    {
        var group = Group(0, 5,
            Region("One", 0, 15, 20, 10), Region("Two", 25, 10, 25, 20), Region("Three", 61, 10, 25, 20));

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250);

        Assert.Equal(new[] { "One Two", "Three" }, lines.Select(line => line.Text));
    }

    [Fact]
    public void Build_JoiningReusesTheEnginesRightToLeftOrder()
    {
        var group = Group(0, 5, Region("يسار", 100, 100), Region("يمين", 205, 100));
        group.Text = "يمين يسار";

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250));

        Assert.Equal("يمين يسار", line.Text);
    }

    [Fact]
    public void Build_JoiningKeepsTheExistingSpacingPunctuationAndNumbers()
    {
        var group = Group(0, 5, Region("Hello,", 100, 100), Region("42!", 205, 100));

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250));

        Assert.Equal("Hello, 42!", line.Text);
    }

    [Fact]
    public void Build_JoiningNeverImportsFallbackTextOrUnusableRegions()
    {
        var group = Group(0, 5,
            Region("我", 285, 367, 28, 21), Region("", 315, 367, 28, 21),
            Region("You are an OCR engine", 345, 367, 100, 21),
            new PaddleOcrTextRegion { Text = "unknown location" });
        group.Text = "我 extra fallback text";

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(new[] { group }, 20, 80, 250, 250));

        Assert.Equal("我", line.Text);
        Assert.Equal(299, Assert.Single(line.RegionGroups!).OcrCenterX);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Build_ChangingHudCannotEraseAContinuousDialogue(int framesPerGroup)
    {
        const string dialogue = "以往这动手双方都毫不留情啊";
        var groups = Enumerable.Range(0, 20 / framesPerGroup)
            .Select(i => Group(i * framesPerGroup, (i + 1) * framesPerGroup - 1,
                Region(dialogue, 400, 900), Region((i % 10).ToString(), 20, 20)))
            .ToList();

        // The aggregate text changes every 50/100 ms, so the old ordering removes all
        // groups before the uninterrupted dialogue region can become a subtitle.
        Assert.Empty(VideoOcrLineBuilder.Build(groups, 20, 80, 250, 250));

        var lines = VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250);

        var line = Assert.Single(lines);
        Assert.Equal(dialogue, line.Text);
        Assert.Equal(0, line.StartMs);
        Assert.Equal(1000, line.EndMs);
        Assert.NotNull(line.RegionTrackId);
        Assert.NotNull(line.RegionGroups);
        Assert.Equal(groups.Count, line.RegionGroups.Count);
        Assert.All(line.RegionGroups, observation => Assert.Equal(dialogue, Assert.Single(observation.OcrRegions!).Text));
    }

    [Fact]
    public void Build_ValidDialogueKeepsEveryShortPositionSegment()
    {
        const string dialogue = "Stable dialogue";
        var groups = Enumerable.Range(0, 10)
            .Select(i => Group(i * 2, i * 2 + 1,
                Region(dialogue, 400, 900 + i % 2 * 3), Region(i.ToString(), 20, 20)))
            .ToList();

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250));

        Assert.Equal(0, line.StartMs);
        Assert.Equal(1000, line.EndMs);
        Assert.NotNull(line.RegionGroups);
        Assert.Equal(10, line.RegionGroups.Count);
        for (var i = 0; i < line.RegionGroups.Count; i++)
        {
            var observation = line.RegionGroups[i];
            Assert.Equal(i * 100, observation.GetStartMs(20));
            Assert.Equal((i + 1) * 100, observation.GetEndMs(20));
            Assert.Equal(915 + i % 2 * 3, Assert.Single(observation.OcrRegions!).BoundingBox.Center.Y);
            Assert.Equal(groups[i].RepresentativeFileName, observation.RepresentativeFileName);
        }
    }

    [Fact]
    public void Build_TheSameSingleCharacterInTwoZonesRemainsTwoTracks()
    {
        var groups = Enumerable.Range(0, 3).Select(i => i % 2 == 0
            ? Group(i * 2, i * 2 + 1, Region("好", 100, 100), Region("好", 500, 100))
            : Group(i * 2, i * 2 + 1, Region("好", 500, 100), Region("好", 100, 100))).ToList();

        var lines = VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250);

        Assert.Equal(2, lines.Count);
        Assert.Equal(2, lines.Select(line => line.RegionTrackId).Distinct().Count());
        Assert.All(lines, line =>
        {
            Assert.Equal("好", line.Text);
            Assert.Equal(0, line.StartMs);
            Assert.Equal(300, line.EndMs);
            Assert.Equal(3, line.RegionGroups!.Count);
            Assert.Single(line.RegionGroups.Select(group => Assert.Single(group.OcrRegions!).BoundingBox.Center.X).Distinct());
        });
        Assert.Equal(new[] { 150d, 550d }, lines.Select(line => Assert.Single(line.RegionGroups![0].OcrRegions!).BoundingBox.Center.X).Order());
    }

    [Fact]
    public void Build_AmbiguousGeometryAndTextDoNotPickAnArbitraryTrack()
    {
        var groups = new[]
        {
            Group(0, 1, Region("Same", 0, 100), Region("Same", 50, 100)),
            Group(2, 3, Region("Same", 25, 100), Region("Same", 35, 100)),
        };

        var lines = VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 0);

        Assert.Equal(4, lines.Count);
        Assert.Equal(4, lines.Select(line => line.RegionTrackId).Distinct().Count());
        Assert.All(lines, line =>
        {
            Assert.Equal(100, line.EndMs - line.StartMs);
            Assert.Single(line.RegionGroups!);
        });
    }

    [Fact]
    public void Build_UniqueTextResolvesOtherwiseAmbiguousOverlappingBoxes()
    {
        var groups = new[]
        {
            Group(0, 1, Region("Left", 0, 100), Region("Right", 50, 100)),
            Group(2, 3, Region("Right", 35, 100), Region("Left", 25, 100)),
        };

        var lines = VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 150);

        Assert.Equal(2, lines.Count);
        Assert.Equal(new[] { "Left", "Right" }, lines.Select(line => line.Text).Order());
        Assert.All(lines, line =>
        {
            Assert.Equal(200, line.EndMs - line.StartMs);
            Assert.Equal(2, line.RegionGroups!.Count);
            Assert.All(line.RegionGroups, observation => Assert.Equal(line.Text, observation.Text));
        });
    }

    [Fact]
    public void Build_OneChangedCharacterAtAVisualBoundaryKeepsTwoBattutes()
    {
        const string first = "今天下雨了";
        const string second = "今天下雪了";
        var groups = new[]
        {
            Group(0, 5, Region(first, 400, 900)),
            Group(6, 11, Region(second, 400, 900)),
        };
        Assert.True(VideoOcrLineBuilder.GetTextSimilarityPercent(first, second) >= 80);

        var lines = VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250);

        Assert.Equal(2, lines.Count);
        Assert.Equal(first, lines[0].Text);
        Assert.Equal(second, lines[1].Text);
        Assert.Equal(lines[0].RegionTrackId, lines[1].RegionTrackId);
        Assert.Equal((0d, 300d), (lines[0].StartMs, lines[0].EndMs));
        Assert.Equal((300d, 600d), (lines[1].StartMs, lines[1].EndMs));
        Assert.All(lines, line => Assert.Equal(line.Text, Assert.Single(line.RegionGroups!).Text));
    }

    [Fact]
    public void Build_SameTextInNonOverlappingLocationsKeepsSeparateTracks()
    {
        var groups = new[]
        {
            Group(0, 5, Region("Same", 100, 100)),
            Group(6, 11, Region("Same", 500, 100)),
        };

        var lines = VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250);

        Assert.Equal(2, lines.Count);
        Assert.NotEqual(lines[0].RegionTrackId, lines[1].RegionTrackId);
        Assert.Equal(150, Assert.Single(lines[0].RegionGroups![0].OcrRegions!).BoundingBox.Center.X);
        Assert.Equal(550, Assert.Single(lines[1].RegionGroups![0].OcrRegions!).BoundingBox.Center.X);
    }

    [Fact]
    public void Build_PreservesOffsetsAndSourceObjectsWhileCloningSingleRegions()
    {
        var region = Region("**好**", 400, 900);
        var groups = new[] { Group(10, 11, region), Group(12, 13, region) };
        foreach (var group in groups)
        {
            group.OffsetMs = 30000;
            group.Confidence = 0.2;
            group.OcrCenterX = -123;
        }

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 150));

        Assert.Equal("好", line.Text);
        Assert.Equal((30500d, 30700d), (line.StartMs, line.EndMs));
        Assert.Equal(2, line.RegionGroups!.Count);
        for (var i = 0; i < groups.Length; i++)
        {
            var source = groups[i];
            var copy = line.RegionGroups[i];
            Assert.NotSame(source, copy);
            Assert.Equal("**好**", source.Text);
            Assert.Equal("**好**", region.Text);
            Assert.Same(region, Assert.Single(source.OcrRegions!));
            Assert.NotSame(region, Assert.Single(copy.OcrRegions!));
            Assert.Equal(source.StartFrame, copy.StartFrame);
            Assert.Equal(source.EndFrame, copy.EndFrame);
            Assert.Equal(30000, copy.OffsetMs);
            Assert.Equal(-123, source.OcrCenterX);
            Assert.Equal(450, copy.OcrCenterX);
            Assert.Equal(0.2, source.Confidence);
            Assert.Equal(0.99, copy.Confidence);
            Assert.Equal("好", copy.Text);
        }
    }

    [Fact]
    public void Build_DifferentScanOffsetsDoNotMergeAcrossRanges()
    {
        var first = Group(0, 9, Region("Same", 100, 100));
        var second = Group(0, 9, Region("Same", 100, 100));
        second.OffsetMs = 500;

        var lines = VideoOcrPositionedLineBuilder.Build(new[] { first, second }, 20, 80, 250, 250);

        Assert.Equal(2, lines.Count);
        Assert.NotEqual(lines[0].RegionTrackId, lines[1].RegionTrackId);
        Assert.Equal((0d, 500d), (lines[0].StartMs, lines[0].EndMs));
        Assert.Equal((500d, 1000d), (lines[1].StartMs, lines[1].EndMs));
        Assert.Equal(0, Assert.Single(lines[0].RegionGroups!).OffsetMs);
        Assert.Equal(500, Assert.Single(lines[1].RegionGroups!).OffsetMs);
    }

    [Fact]
    public void Build_WithoutUsableBoxesUsesLegacyLineBuilding()
    {
        var groups = new[]
        {
            new VideoOcrFrameGroup { StartFrame = 0, EndFrame = 5, Text = "T" },
            new VideoOcrFrameGroup { StartFrame = 6, EndFrame = 11, Text = "T" },
        };

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250));

        Assert.Equal("T", line.Text);
        Assert.Equal((0d, 600d), (line.StartMs, line.EndMs));
        Assert.Null(line.RegionTrackId);
        Assert.Null(line.RegionGroups);
    }
}
