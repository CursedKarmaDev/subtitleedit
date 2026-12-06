using System.IO.Compression;
using System.Text.Json;
using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrScanReportTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ocr_report_test_" + Guid.NewGuid().ToString("N"));

    public VideoOcrScanReportTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, true);

    private JsonElement[] ReadReport(VideoOcrScanReport report)
    {
        var archivePath = Path.Combine(_folder, "report.zip");
        report.SaveArchive(archivePath);
        using var archive = ZipFile.OpenRead(archivePath);
        using var reader = new StreamReader(archive.GetEntry("ocr-report.jsonl")!.Open());
        var records = new List<JsonElement>();
        while (reader.ReadLine() is { } line)
        {
            using var json = JsonDocument.Parse(line);
            records.Add(json.RootElement.Clone());
        }

        return records.ToArray();
    }

    [Fact]
    public void RawJsonAndUnicodeSurviveExportEvenWhenEngineJsonIsMalformed()
    {
        using var report = new VideoOcrScanReport(_folder);
        const string rawJson = "{\"rec_texts\":[\"稍安勿躁\",\"报告\"],\"rec_polys\": BROKEN}";
        report.BeginSession("scan", new { fps = 20, brightness = 190 });
        report.Write("raw_result", new { batch = 1, index = 7, json = rawJson, parseSuccess = false });
        report.Write("session_end", new { status = "completed" });

        var records = ReadReport(report);

        Assert.Equal(3, records.Length);
        Assert.Equal(rawJson, records[1].GetProperty("data").GetProperty("json").GetString());
        Assert.False(records[1].GetProperty("data").GetProperty("parseSuccess").GetBoolean());
        Assert.Null(report.Error);
    }

    [Fact]
    public void TestAfterScanKeepsBothSessionsAndTheirOwnBatchNumbers()
    {
        using var report = new VideoOcrScanReport(_folder);
        report.BeginSession("scan", new { fps = 20 });
        Assert.Equal(1, report.NextBatch());
        Assert.Equal(2, report.NextBatch());
        report.Write("recognition", new { text = "missing in full scan" });
        report.BeginSession("test_frame", new { previewPositionSeconds = 233.0 });
        Assert.Equal(1, report.NextBatch());
        report.Write("recognition", new { text = "稍安勿躁" });

        var records = ReadReport(report);

        Assert.Equal(new[] { 1, 1, 2, 2 }, records.Select(record => record.GetProperty("session").GetInt32()));
        Assert.Equal("missing in full scan", records[1].GetProperty("data").GetProperty("text").GetString());
        Assert.Equal("稍安勿躁", records[3].GetProperty("data").GetProperty("text").GetString());
    }

    [Fact]
    public void GroupsKeepStableIdentityAndDoNotConfuseSameFrameNameInDifferentRanges()
    {
        using var report = new VideoOcrScanReport(_folder);
        report.BeginSession("scan", new { fps = 20 });
        var first = new VideoOcrFrameGroup
        {
            StartFrame = 2, EndFrame = 5, OffsetMs = 220_000,
            RepresentativeFileName = Path.Combine(_folder, "range000", "img000003.jpg"),
            Text = "稍安勿躁",
            OcrRegions = new[]
            {
                new PaddleOcrTextRegion
                {
                    Text = "稍安勿躁", Confidence = 0.99,
                    BoundingBox = new PaddleOcrBoundingBox(new(100, 200), new(180, 201), new(179, 220), new(101, 219)),
                },
            },
        };
        var second = new VideoOcrFrameGroup
        {
            StartFrame = 2, EndFrame = 5, OffsetMs = 780_000,
            RepresentativeFileName = Path.Combine(_folder, "range001", "img000003.jpg"),
            Text = "报告",
        };
        report.WriteGroups("coarse", new[] { first, second }, 20);
        report.WriteGroups("validated", new[] { first }, 20);
        first.Text = "Later edit must not change earlier records";

        var groups = ReadReport(report).Skip(1).Select(record => record.GetProperty("data").GetProperty("group")).ToArray();

        Assert.Equal(new[] { 1, 2, 1 }, groups.Select(group => group.GetProperty("id").GetInt32()));
        Assert.Equal(new[] { 1, 2, 1 }, groups.Select(group => group.GetProperty("rangeId").GetInt32()));
        Assert.Equal(220_100, groups[0].GetProperty("startMs").GetDouble());
        Assert.Equal(780_300, groups[1].GetProperty("endMs").GetDouble());
        Assert.Equal("稍安勿躁", groups[0].GetProperty("text").GetString());
        Assert.Equal(179, groups[0].GetProperty("regions")[0].GetProperty("boundingBox").GetProperty("bottomRight").GetProperty("x").GetDouble());
    }

    [Fact]
    public void ConcurrentEngineCallbacksWriteCompleteRecordsExactlyOnce()
    {
        using var report = new VideoOcrScanReport(_folder);
        report.BeginSession("scan", new { fps = 20 });
        Parallel.For(0, 100, index => report.Write("raw_result", new { index, text = "稍安勿躁" }));

        var records = ReadReport(report);

        Assert.Equal(101, records.Length);
        Assert.Equal(Enumerable.Range(1, 101), records.Select(record => record.GetProperty("sequence").GetInt32()));
        Assert.Equal(Enumerable.Range(0, 100), records.Skip(1).Select(record => record.GetProperty("data").GetProperty("index").GetInt32()).Order());
    }

    [Fact]
    public void ImagesUseContentIdentityWhenMaskedNamesAreReusedAndRespectSizeBudget()
    {
        using var report = new VideoOcrScanReport(_folder, imageByteLimit: 10);
        report.BeginSession("scan", new { seconds = 15 }, includeImages: true);
        var imagePath = Path.Combine(_folder, "000000.jpg");
        File.WriteAllBytes(imagePath, new byte[] { 1, 2, 3 });
        report.Write("input_images", report.CaptureImage(imagePath));
        report.Write("input_images", report.CaptureImage(imagePath));
        File.WriteAllBytes(imagePath, new byte[] { 4, 5, 6 });
        report.Write("input_images", report.CaptureImage(imagePath));
        File.WriteAllBytes(imagePath, new byte[] { 7, 8, 9, 10, 11 });
        report.Write("input_images", report.CaptureImage(imagePath));
        report.Write("session_end", new { status = "completed" });

        var records = ReadReport(report);

        Assert.Equal(records[1].GetProperty("data").GetProperty("entry").GetString(), records[2].GetProperty("data").GetProperty("entry").GetString());
        Assert.NotEqual(records[1].GetProperty("data").GetProperty("entry").GetString(), records[3].GetProperty("data").GetProperty("entry").GetString());
        Assert.Equal("size_limit", records[4].GetProperty("data").GetProperty("status").GetString());
        Assert.Equal("session_end", records[^1].GetProperty("kind").GetString());
        using var archive = ZipFile.OpenRead(Path.Combine(_folder, "report.zip"));
        var images = archive.Entries.Where(entry => entry.FullName.StartsWith("frames/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, images.Length);
        Assert.Equal(6, images.Sum(entry => entry.Length));
        Assert.Null(report.Error);
    }

    [Fact]
    public void LongScanDoesNotReadOrIncludeImages()
    {
        using var report = new VideoOcrScanReport(_folder);
        report.BeginSession("scan", new { seconds = 1_200 }, includeImages: false);
        report.Write("input_images", report.CaptureImage(Path.Combine(_folder, "not-even-present.jpg")));

        var records = ReadReport(report);

        Assert.Equal("disabled", records[1].GetProperty("data").GetProperty("status").GetString());
        using var archive = ZipFile.OpenRead(Path.Combine(_folder, "report.zip"));
        Assert.Equal("ocr-report.jsonl", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public void ClosingRemovesTemporaryReportAndLateCallbackDoesNotThrow()
    {
        var report = new VideoOcrScanReport(_folder);
        report.BeginSession("scan", new { fps = 20 });
        Assert.Single(Directory.GetFiles(_folder, "*.jsonl", SearchOption.AllDirectories));

        report.Dispose();
        report.Write("raw_result", new { text = "late worker callback" });
        report.Dispose();

        Assert.Empty(Directory.GetFiles(_folder, "*.jsonl", SearchOption.AllDirectories));
        Assert.Throws<ObjectDisposedException>(() => report.SaveArchive(Path.Combine(_folder, "closed.zip")));
    }
}
