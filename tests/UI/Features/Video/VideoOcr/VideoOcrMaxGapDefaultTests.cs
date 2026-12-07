using System.Text.Json;
using Nikse.SubtitleEdit.Logic.Config;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrMaxGapDefaultTests
{
    [Fact]
    public void NewInstallUsesHalfSecondGapWithoutChangingMinimumDuration()
    {
        var settings = new SeVideoOcr();
        Assert.Equal(500, settings.MaxGapMs);
        Assert.Equal(250, settings.MinDurationMs);
    }

    [Fact]
    public void LegacySavedDefaultUpgradesOnlyOnce()
    {
        var settings = JsonSerializer.Deserialize<SeVideoOcr>("{\"MaxGapMs\":250}")!;
        settings.MigrateMaxGapDefault();
        Assert.Equal(500, settings.MaxGapMs);
        Assert.Equal(1, settings.MaxGapDefaultMigrationVersion);

        // A user can still explicitly choose the old value afterward.
        settings.MaxGapMs = 250;
        settings.MigrateMaxGapDefault();
        Assert.Equal(250, settings.MaxGapMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    [InlineData(650)]
    [InlineData(1000)]
    public void LegacyCustomGapIsNeverOverwritten(int savedGap)
    {
        var settings = JsonSerializer.Deserialize<SeVideoOcr>("{\"MaxGapMs\":" + savedGap + "}")!;
        settings.MigrateMaxGapDefault();
        Assert.Equal(savedGap, settings.MaxGapMs);
    }

    [Fact]
    public void MigrationMarkerSurvivesSerialization()
    {
        var settings = JsonSerializer.Deserialize<SeVideoOcr>("{\"MaxGapMs\":250}")!;
        settings.MigrateMaxGapDefault();
        var copy = JsonSerializer.Deserialize<SeVideoOcr>(JsonSerializer.Serialize(settings))!;
        copy.MaxGapMs = 250;
        copy.MigrateMaxGapDefault();
        Assert.Equal(250, copy.MaxGapMs);
    }
}
