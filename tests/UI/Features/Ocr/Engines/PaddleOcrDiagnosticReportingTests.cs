using Nikse.SubtitleEdit.Features.Ocr;
using System.Text.Json;

namespace UITests.Features.Ocr.Engines;

public class PaddleOcrDiagnosticReportingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "paddle_diagnostic_report_" + Guid.NewGuid().ToString("N"));

    public PaddleOcrDiagnosticReportingTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void RawDiagnostics_MapShuffledBatchPositionsToOriginalInputIndices()
    {
        const string firstJson = """{ "rec_texts": ["稍安勿躁"], "rec_scores": [0.99] }""";
        const string secondJson = "{ not valid json }";
        var diagnostics = new List<(string Kind, JsonElement Data)>();
        var delivered = new List<PaddleOcrBatchProgress>();
        var ocr = new PaddleOcr
        {
            DiagnosticObserver = (kind, data) => diagnostics.Add((kind, JsonSerializer.SerializeToElement(data))),
        };
        ocr.InitializeForTest(new List<PaddleOcrBatchInput>
        {
            new() { Index = 42, FileName = Path.Combine(_dir, "0000.jpg") },
            new() { Index = 5, FileName = Path.Combine(_dir, "0001.jpg") },
        }, new SyncProgress<PaddleOcrBatchProgress>(delivered.Add));
        File.WriteAllText(Path.Combine(_dir, "0001_res.json"), firstJson);
        File.WriteAllText(Path.Combine(_dir, "0000_res.json"), secondJson);

        var poller = ocr.CreatePoller(_dir);
        Assert.Equal(2, poller.ReportNew(ocr.ReportResult));
        Assert.Equal(0, poller.ReportNew(ocr.ReportResult));

        Assert.Equal(new[] { 5, 42 }, delivered.Select(result => result.Index));
        Assert.Equal(new[] { "稍安勿躁", "" }, delivered.Select(result => result.Text));
        Assert.Equal(new[] { "raw_result", "raw_result" }, diagnostics.Select(result => result.Kind));
        Assert.Equal(new[] { 5, 42 }, diagnostics.Select(result => result.Data.GetProperty("index").GetInt32()));
        Assert.Equal(new[] { "0001", "0000" }, diagnostics.Select(result => result.Data.GetProperty("stem").GetString()));
        Assert.Equal(new[] { firstJson, secondJson }, diagnostics.Select(result => result.Data.GetProperty("json").GetString()));
        Assert.True(diagnostics[0].Data.GetProperty("parseSuccess").GetBoolean());
        Assert.Equal(JsonValueKind.Null, diagnostics[0].Data.GetProperty("error").ValueKind);
        Assert.False(diagnostics[1].Data.GetProperty("parseSuccess").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(diagnostics[1].Data.GetProperty("error").GetString()));
        Assert.True(poller.IsComplete);
    }

    [Fact]
    public void DiagnosticObserver_ThrowingDoesNotDropProgressOrRepeatRawResults()
    {
        var attempts = 0;
        var delivered = new List<PaddleOcrBatchProgress>();
        var ocr = new PaddleOcr
        {
            DiagnosticObserver = (_, _) =>
            {
                attempts++;
                throw new IOException("diagnostic disk unavailable");
            },
        };
        ocr.InitializeForTest(new List<PaddleOcrBatchInput>
        {
            new() { Index = 17, FileName = Path.Combine(_dir, "0000.jpg") },
        }, new SyncProgress<PaddleOcrBatchProgress>(delivered.Add));
        File.WriteAllText(Path.Combine(_dir, "0000_res.json"), """{ "rec_texts": ["稍安勿躁"] }""");

        var poller = ocr.CreatePoller(_dir);
        Assert.Equal(1, poller.ReportNew(ocr.ReportResult));
        Assert.Equal(0, poller.ReportNew(ocr.ReportResult));
        var result = Assert.Single(delivered);
        Assert.Equal(17, result.Index);
        Assert.Equal("稍安勿躁", result.Text);
        Assert.Equal(1, attempts);
        Assert.True(poller.IsComplete);
    }
}
