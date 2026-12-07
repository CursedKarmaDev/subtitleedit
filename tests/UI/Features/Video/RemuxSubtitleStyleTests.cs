using Nikse.SubtitleEdit.Core.Common;
using Nikse.SubtitleEdit.Core.SubtitleFormats;
using Nikse.SubtitleEdit.Features.Video.RemuxVideo;

namespace UITests.Features.Video;

public class RemuxSubtitleStyleTests
{
    private const string AssHeader = """
        [Script Info]
        ScriptType: v4.00+
        PlayResX: 640
        PlayResY: 360

        [V4+ Styles]
        Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
        Style: Default,Arial,42,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,3,0,7,30,40,50,1

        [Events]
        Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
        """;

    private static Subtitle CreateStyledAss(string text, int fontSize = 42, int outline = 3, int verticalOffset = 0)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"remux-style-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "source.ass");
            var output = Path.Combine(directory, "styled.ass");
            var source = AssHeader + Environment.NewLine +
                $"Dialogue: 0,0:00:01.00,0:00:05.00,Default,,0,0,0,,{text}" + Environment.NewLine;
            File.WriteAllText(input, source);

            RemuxSubtitleStyle.Create(input, output, "Arial", fontSize, false, false,
                outline, verticalOffset, 1920, 1080);

            Assert.Equal(source, File.ReadAllText(input));
            var subtitle = new Subtitle();
            new AdvancedSubStationAlpha().LoadSubtitle(subtitle, File.ReadAllLines(output).ToList(), output);
            Assert.Single(subtitle.Paragraphs);
            return subtitle;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(480, 24)]
    [InlineData(4, 0)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Create_KeepsRequestedPixelDimensionsWithoutTheOldLimits(int fontSize, int outline)
    {
        var subtitle = CreateStyledAss("Text", fontSize, outline);

        Assert.Contains($@"\fs{fontSize}\", subtitle.Paragraphs[0].Text);
        Assert.Contains($@"\bord{outline}\", subtitle.Paragraphs[0].Text);
    }

    [Theory]
    [InlineData(@"{\pos(120,100)}Text", 1500, @"\pos(120,1600)")]
    [InlineData(@"{\pos(-12.3456,-20.25)}Text", -1500, @"\pos(-12.3456,-1520.25)")]
    [InlineData(@"{\pos(+12.5,.25)}Text", 2000, @"\pos(+12.5,2000.25)")]
    public void Create_AllowsLargeOffsetsAndPositionsOutsideTheFrame(string text, int offset, string expectedPosition)
    {
        var subtitle = CreateStyledAss(text, verticalOffset: offset);

        Assert.Contains(expectedPosition, subtitle.Paragraphs[0].Text);
        Assert.Contains("PlayResX: 640", subtitle.Header);
        Assert.Contains("PlayResY: 360", subtitle.Header);
    }

    [Theory]
    [InlineData(@"\pos(-12.3456,50.125)\an7")]
    [InlineData(@"\move(10,20,30,40,0,1000)\an5")]
    public void Create_WithoutOffsetPreservesAssPlacementAndTiming(string placement)
    {
        var subtitle = CreateStyledAss("{" + placement + "}Text", fontSize: 480, outline: 24);

        Assert.Contains(placement, subtitle.Paragraphs[0].Text);
        Assert.Contains("PlayResX: 640", subtitle.Header);
        Assert.Contains("PlayResY: 360", subtitle.Header);
        Assert.Equal(1000d, subtitle.Paragraphs[0].StartTime.TotalMilliseconds);
        Assert.Equal(5000d, subtitle.Paragraphs[0].EndTime.TotalMilliseconds);
    }

    [Fact]
    public void Create_WithoutExplicitPositionKeepsTheOriginalStylePlacement()
    {
        var subtitle = CreateStyledAss("Text", fontSize: 480, outline: 24);

        Assert.DoesNotContain(@"\pos(", subtitle.Paragraphs[0].Text);
        Assert.DoesNotContain(@"\an", subtitle.Paragraphs[0].Text);
        var style = Assert.Single(AdvancedSubStationAlpha.GetSsaStylesFromHeader(subtitle.Header));
        Assert.Equal("7", style.Alignment);
        Assert.Equal(30, style.MarginLeft);
        Assert.Equal(40, style.MarginRight);
        Assert.Equal(50, style.MarginVertical);
    }
}
