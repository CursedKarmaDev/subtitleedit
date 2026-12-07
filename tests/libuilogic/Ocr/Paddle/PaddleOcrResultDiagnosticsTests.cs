using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;

namespace LibUiLogicTests.Ocr.Paddle;

public class PaddleOcrResultDiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "paddle_diagnostics_" + Guid.NewGuid().ToString("N"));

    public PaddleOcrResultDiagnosticsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private void Write(string stem, string json) =>
        File.WriteAllText(Path.Combine(_dir, stem + PaddleOcrResultJson.FileSuffix), json);

    [Fact]
    public void RawObserver_SeesExactCompleteJsonOnce_AndWaitsForIncompleteFiles()
    {
        const string firstJson = """{ "rec_texts": ["稍安勿躁"], "rec_scores": [0.99] }""";
        const string secondJson = """{ "rec_texts": ["报告"] }""";
        var observed = new List<(int Position, string Json, bool Success, string? Error)>();
        var delivered = new List<int>();
        var poller = new PaddleOcrResultPoller(_dir, new[] { "0000", "0001" })
        {
            RawResultObserver = (position, json, success, error) => observed.Add((position, json, success, error)),
        };
        Write("0000", firstJson);
        Write("0001", "{ \"rec_texts\": [");

        Assert.Equal(1, poller.ReportNew((position, _) => delivered.Add(position)));
        var first = Assert.Single(observed);
        Assert.Equal((0, firstJson, true, (string?)null), first);

        Write("0001", secondJson);
        Assert.Equal(1, poller.ReportNew((position, _) => delivered.Add(position)));
        Assert.Equal(0, poller.ReportNew((position, _) => delivered.Add(position)));
        Assert.Equal(new[] { 0, 1 }, delivered);
        Assert.Equal(new[] { firstJson, secondJson }, observed.Select(result => result.Json));
        Assert.Equal(2, observed.Count);
        Assert.True(poller.IsComplete);
    }

    [Fact]
    public void RawObserver_ParseFailureRetainsJsonAndError_WhileDeliveringTheBlankResult()
    {
        const string json = "{ not valid json }";
        var observed = new List<(int Position, string Json, bool Success, string? Error)>();
        var delivered = new List<(int Position, int RegionCount)>();
        var parseErrors = new List<string>();
        var poller = new PaddleOcrResultPoller(_dir, new[] { "0007" })
        {
            RawResultObserver = (position, raw, success, error) => observed.Add((position, raw, success, error)),
        };
        Write("0007", json);

        Assert.Equal(1, poller.ReportNew((position, regions) => delivered.Add((position, regions.Count)),
            (stem, _) => parseErrors.Add(stem)));
        Assert.Equal(0, poller.ReportNew((position, regions) => delivered.Add((position, regions.Count))));
        var result = Assert.Single(observed);
        Assert.Equal(0, result.Position);
        Assert.Equal(json, result.Json);
        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Equal(new[] { (0, 0) }, delivered);
        Assert.Equal(new[] { "0007" }, parseErrors);
        Assert.True(poller.IsComplete);
    }

    [Theory]
    [InlineData("{ \"rec_texts\": [\"稍安勿躁\"] }", 1)]
    [InlineData("{ not valid json }", 0)]
    public void RawObserver_ThrowingDoesNotDropAResult(string json, int regionCount)
    {
        var attempts = 0;
        var delivered = new List<(int Position, int RegionCount)>();
        var poller = new PaddleOcrResultPoller(_dir, new[] { "0000" })
        {
            RawResultObserver = (_, _, _, _) =>
            {
                attempts++;
                throw new IOException("diagnostic writer unavailable");
            },
        };
        Write("0000", json);

        Assert.Equal(1, poller.ReportNew((position, regions) => delivered.Add((position, regions.Count))));
        Assert.Equal(0, poller.ReportNew((position, regions) => delivered.Add((position, regions.Count))));
        Assert.Equal(new[] { (0, regionCount) }, delivered);
        Assert.Equal(1, attempts);
        Assert.True(poller.IsComplete);
    }
}
