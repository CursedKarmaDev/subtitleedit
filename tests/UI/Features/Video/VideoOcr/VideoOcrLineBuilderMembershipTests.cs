using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrLineBuilderMembershipTests
{
    private const string Dialogue = "藏得真深啊";

    private static VideoOcrFrameGroup Group(int first, int last, string text,
        double x = 1550, double y = 1955, double width = 734, double height = 116)
    {
        return new VideoOcrFrameGroup
        {
            StartFrame = first,
            EndFrame = last,
            Text = text,
            StartsNewTextRegion = first > 0,
            OcrRegions = new[]
            {
                new PaddleOcrTextRegion
                {
                    Text = text,
                    Confidence = 0.99,
                    BoundingBox = new PaddleOcrBoundingBox(new(x, y), new(x + width, y),
                        new(x + width, y + height), new(x, y + height)),
                },
            },
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Build_BridgingABlipKeepsOnlyTheContributingObservations(int blipFrames)
    {
        var groups = new[]
        {
            Group(0, 12, Dialogue),
            Group(13, 12 + blipFrames, "X", 0, 1151, 2170, 920),
            Group(13 + blipFrames, 19, Dialogue),
        };

        var line = Assert.Single(VideoOcrLineBuilder.Build(groups, 20, 80, 250, 250));

        Assert.Equal(Dialogue, line.Text);
        Assert.Equal((0d, 1000d), (line.StartMs, line.EndMs));
        Assert.Equal(new[] { groups[0], groups[2] }, line.ContributingGroups);
        Assert.Null(line.RegionTrackId);
        Assert.Null(line.RegionGroups);
        Assert.Equal("X", groups[1].Text);
    }

    [Theory]
    [InlineData(1, 0, 1151, 2170, 920)]
    [InlineData(2, 2106, 703, 1734, 1368)]
    [InlineData(1, 0, 1002, 1838, 1054)]
    public void PositionedBuild_BridgedBlipCannotMoveDialogueToItsBox(
        int blipFrames, double x, double y, double width, double height)
    {
        // Each large blip box is inside the video and overlaps the dialogue box, so
        // it joins the same region track before the text builder discards its text.
        var groups = new[]
        {
            Group(0, 12, Dialogue),
            Group(13, 12 + blipFrames, "X", x, y, width, height),
            Group(13 + blipFrames, 19, Dialogue),
        };

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250));
        var part = Assert.Single(VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160));

        Assert.Equal(2, line.RegionGroups!.Count);
        Assert.Equal(new[] { 0, 13 + blipFrames }, line.RegionGroups.Select(group => group.StartFrame));
        Assert.All(line.RegionGroups, group => Assert.Equal(Dialogue, group.Text));
        Assert.Equal(Dialogue, part.Text);
        Assert.Equal(@"{\an5\pos(1917,1998)}", part.Tag);
        Assert.Equal((0d, 1000d), (part.StartMs, part.EndMs));
    }

    [Fact]
    public void PositionedBuild_BridgingABlipPreservesTheFollowingRealMovement()
    {
        var groups = new[]
        {
            Group(0, 5, Dialogue),
            Group(6, 6, "X", 0, 1151, 2170, 920),
            Group(7, 11, Dialogue, 1553, 1958),
        };

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250));
        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        Assert.Equal(2, line.RegionGroups!.Count);
        Assert.Equal(2, parts.Count);
        Assert.Equal((0d, 350d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((350d, 600d), (parts[1].StartMs, parts[1].EndMs));
        Assert.Equal(@"{\an5\pos(1917,1998)}", parts[0].Tag);
        Assert.Equal(@"{\an5\pos(1920,2001)}", parts[1].Tag);
        Assert.All(parts, part => Assert.Equal(Dialogue, part.Text));
    }

    [Fact]
    public void PositionedBuild_AcceptedTextVariantKeepsItsOwnPositionObservation()
    {
        const string text = "Stable dialogue";
        const string variant = "Stab1e dialogue";
        var groups = new[]
        {
            Group(0, 5, text),
            Group(6, 6, variant, 1570, 1935),
            Group(7, 11, text),
        };
        foreach (var group in groups)
        {
            group.StartsNewTextRegion = false;
        }

        var line = Assert.Single(VideoOcrPositionedLineBuilder.Build(groups, 20, 80, 250, 250));
        var parts = VideoOcrPositionedLineFormatter.Project(line, 20, 0, 0, 1, 3840, 2160);

        // This variant participated in the vote, unlike a discarded blip. Removing
        // every observation whose text differs from the winner would lose its motion.
        Assert.Equal(text, line.Text);
        Assert.Equal(new[] { text, variant, text }, line.RegionGroups!.Select(group => group.Text));
        Assert.Equal(3, parts.Count);
        Assert.Equal((0d, 300d), (parts[0].StartMs, parts[0].EndMs));
        Assert.Equal((300d, 350d), (parts[1].StartMs, parts[1].EndMs));
        Assert.Equal((350d, 600d), (parts[2].StartMs, parts[2].EndMs));
        Assert.Equal(@"{\an5\pos(1917,1998)}", parts[0].Tag);
        Assert.Equal(@"{\an5\pos(1937,1978)}", parts[1].Tag);
        Assert.Equal(parts[0].Tag, parts[2].Tag);
        Assert.All(parts, part => Assert.Equal(text, part.Text));
    }

    [Fact]
    public void Build_BridgingABlankDoesNotAdoptItsObservation()
    {
        var blank = Group(6, 6, string.Empty);
        blank.IsBlank = true;
        var groups = new[] { Group(0, 5, Dialogue), blank, Group(7, 11, Dialogue) };

        var line = Assert.Single(VideoOcrLineBuilder.Build(groups, 20, 80, 250, 250));

        Assert.Equal(Dialogue, line.Text);
        Assert.Equal((0d, 600d), (line.StartMs, line.EndMs));
        Assert.Equal(new[] { groups[0], groups[2] }, line.ContributingGroups);
        Assert.Null(line.RegionGroups);
    }
}
