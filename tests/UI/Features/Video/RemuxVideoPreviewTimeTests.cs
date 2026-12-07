using Avalonia.Headless.XUnit;
using Nikse.SubtitleEdit.Features.Video.RemuxVideo;
using Nikse.SubtitleEdit.Logic;
using Nikse.SubtitleEdit.Logic.Media;

namespace UITests.Features.Video;

public class RemuxVideoPreviewTimeTests
{
    private sealed class NullServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private static RemuxVideoViewModel BuildViewModel(double duration = 100000)
    {
        return new RemuxVideoViewModel(
            new FileHelper(),
            new FolderHelper(),
            new WindowService(new NullServiceProvider()))
        {
            StylePreviewDurationSeconds = duration,
        };
    }

    [AvaloniaTheory]
    [InlineData("22", 22, "0:00:22")]
    [InlineData("70", 70, "0:01:10")]
    [InlineData(" 70 ", 70, "0:01:10")]
    [InlineData("0", 0, "0:00:00")]
    [InlineData("3600", 3600, "1:00:00")]
    [InlineData("90061", 90061, "25:01:01")]
    [InlineData("1:10", 70, "0:01:10")]
    [InlineData("01:10", 70, "0:01:10")]
    [InlineData("0:01:10", 70, "0:01:10")]
    [InlineData("00:01:10", 70, "0:01:10")]
    [InlineData("25:01:01", 90061, "25:01:01")]
    public void CommitTime_SeeksAndNormalizesSecondsOrTimestamp(string input, double seconds, string timestamp)
    {
        var vm = BuildViewModel();

        Assert.True(vm.TrySetPreviewPositionFromText(input));

        Assert.Equal(seconds, vm.StylePreviewPositionSeconds);
        Assert.Equal(timestamp, vm.StylePreviewPositionText);
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("hello")]
    [InlineData("1:60")]
    [InlineData("1:60:00")]
    [InlineData("1::00")]
    [InlineData("1:00:00:00")]
    [InlineData("9223372036854775808")]
    [InlineData("9223372036854775807:00:00")]
    public void CommitTime_InvalidInputKeepsCurrentPosition(string? input)
    {
        var vm = BuildViewModel();
        vm.StylePreviewPositionSeconds = 22;

        Assert.False(vm.TrySetPreviewPositionFromText(input));

        Assert.Equal(22, vm.StylePreviewPositionSeconds);
        Assert.Equal("0:00:22", vm.StylePreviewPositionText);
    }

    [AvaloniaTheory]
    [InlineData("70")]
    [InlineData("0:01:10")]
    [InlineData("9223372036854775807")]
    public void CommitTime_BeyondVideoEndClampsToDuration(string input)
    {
        var vm = BuildViewModel(duration: 45);

        Assert.True(vm.TrySetPreviewPositionFromText(input));

        Assert.Equal(45, vm.StylePreviewPositionSeconds);
        Assert.Equal("0:00:45", vm.StylePreviewPositionText);
    }

    [AvaloniaFact]
    public void CommitTime_SamePositionStillNormalizesInput()
    {
        var vm = BuildViewModel();
        vm.StylePreviewPositionSeconds = 70;
        vm.StylePreviewPositionText = "70";

        Assert.True(vm.TrySetPreviewPositionFromText("70"));

        Assert.Equal("0:01:10", vm.StylePreviewPositionText);
    }

    [AvaloniaFact]
    public void SliderPosition_AfterTypedTimeUpdatesTimestamp()
    {
        var vm = BuildViewModel();
        Assert.True(vm.TrySetPreviewPositionFromText("70"));

        vm.StylePreviewPositionSeconds = 90061;

        Assert.Equal("25:01:01", vm.StylePreviewPositionText);
    }

    [AvaloniaFact]
    public void CommitTime_SelectsTheAssSubtitleAtTheRequestedSecond()
    {
        var path = Path.Combine(Path.GetTempPath(), $"remux-preview-time-{Guid.NewGuid():N}.ass");
        File.WriteAllText(path, """
            [Script Info]
            ScriptType: v4.00+
            PlayResX: 1920
            PlayResY: 1080

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:20.00,0:00:30.00,Default,,0,0,0,,{\pos(100,200)}First cue
            Dialogue: 0,0:01:00.00,0:01:20.00,Default,,0,0,0,,{\pos(300,400)}Second cue
            """);
        try
        {
            var vm = BuildViewModel();
            vm.SelectedSubtitleFile = new RemuxFileItem(path);

            Assert.True(vm.TrySetPreviewPositionFromText("22"));
            Assert.Equal("Active subtitles: First cue", vm.StylePreviewActiveText);

            Assert.True(vm.TrySetPreviewPositionFromText("70"));
            Assert.Equal("Active subtitles: Second cue", vm.StylePreviewActiveText);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
