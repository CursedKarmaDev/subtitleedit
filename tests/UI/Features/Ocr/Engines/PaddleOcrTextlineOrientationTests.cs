using Nikse.SubtitleEdit.Features.Ocr;
using Nikse.SubtitleEdit.Features.Ocr.Engines;

namespace UITests.Features.Ocr.Engines;

public class PaddleOcrTextlineOrientationTests
{
    [Theory]
    [InlineData(OcrEngineType.PaddleOcrStandalone, null, true)]
    [InlineData(OcrEngineType.PaddleOcrPython, null, false)]
    [InlineData(OcrEngineType.PaddleOcrStandalone, false, false)]
    [InlineData(OcrEngineType.PaddleOcrPython, false, false)]
    [InlineData(OcrEngineType.PaddleOcrStandalone, true, true)]
    [InlineData(OcrEngineType.PaddleOcrPython, true, true)]
    public void EffectiveEngineDefaultsArePreservedUnlessThisRequestOverridesThem(
        OcrEngineType effectiveEngine, bool? requested, bool expected)
    {
        var ocr = new PaddleOcr { UseTextlineOrientation = requested };

        // The effective Python case also covers a missing standalone executable:
        // orientation is resolved after the existing executable fallback.
        Assert.Equal(expected, ocr.ResolveTextlineOrientation(effectiveEngine));
    }

    [Fact]
    public void VideoOverrideDoesNotChangeOtherOcrInstances()
    {
        var video = new PaddleOcr { UseTextlineOrientation = false };
        var bitmap = new PaddleOcr();

        Assert.False(video.ResolveTextlineOrientation(OcrEngineType.PaddleOcrStandalone));
        Assert.Null(bitmap.UseTextlineOrientation);
        Assert.True(bitmap.ResolveTextlineOrientation(OcrEngineType.PaddleOcrStandalone));
        Assert.False(bitmap.ResolveTextlineOrientation(OcrEngineType.PaddleOcrPython));
    }
}
