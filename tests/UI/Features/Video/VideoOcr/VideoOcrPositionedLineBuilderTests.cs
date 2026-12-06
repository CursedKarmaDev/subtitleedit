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
