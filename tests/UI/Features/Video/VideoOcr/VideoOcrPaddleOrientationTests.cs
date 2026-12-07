using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Microsoft.Extensions.DependencyInjection;
using Nikse.SubtitleEdit;
using Nikse.SubtitleEdit.Features.Ocr.Engines;
using Nikse.SubtitleEdit.Features.Video.VideoOcr;
using Nikse.SubtitleEdit.Logic.Config;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace UITests.Features.Video.VideoOcr;

public class VideoOcrPaddleOrientationTests
{
    private static VideoOcrViewModel MakeViewModel()
    {
        var services = new ServiceCollection();
        services.AddSubtitleEditServices();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<VideoOcrViewModel>();
    }

    private static SettingsScope IsolateVideoSettings()
    {
        var scope = new SettingsScope("Video.VideoOcr", "Ocr.LlamaCppUrl",
            "General.UseFrameMode", "General.CurrentFrameRate");
        Se.Settings.Video.VideoOcr = new SeVideoOcr();
        return scope;
    }

    [Fact]
    public void NewAndExistingSettingsDefaultToUprightText()
    {
        Assert.False(new SeVideoOcr().PaddleUseTextlineOrientation);
        var oldSettings = JsonSerializer.Deserialize<SeVideoOcr>("{\"FramesPerSecond\":20}")!;

        Assert.Equal(20, oldSettings.FramesPerSecond);
        Assert.False(oldSettings.PaddleUseTextlineOrientation);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChoiceSurvivesSavingAndReopening(bool enabled)
    {
        using var scope = IsolateVideoSettings();
        var vm = MakeViewModel();
        vm.PaddleUseTextlineOrientation = enabled;
        typeof(VideoOcrViewModel).GetMethod("SaveSettings", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, null);

        // Read the file written by the actual settings path, through the production
        // serializer. This catches a public option omitted from persisted settings.
        var saved = JsonSerializer.Deserialize(File.ReadAllText(Se.GetSettingsFilePath()), SeJsonContext.Default.Se)!;
        Assert.Equal(enabled, saved.Video.VideoOcr.PaddleUseTextlineOrientation);
        Se.Settings.Video.VideoOcr = saved.Video.VideoOcr;
        var reopened = MakeViewModel();

        Assert.Equal(enabled, reopened.PaddleUseTextlineOrientation);
        Assert.Equal(enabled, reopened.CreatePaddleEngine().UseTextlineOrientation);
    }

    [AvaloniaFact]
    public void PaddleCheckboxIsBoundVisibleForPaddleAndLockedDuringOcr()
    {
        using var scope = IsolateVideoSettings();
        var vm = MakeViewModel();
        // The layout can be tested without an installed engine, including on macOS
        // where standalone Paddle is intentionally absent from the production list.
        var paddle = vm.Engines.FirstOrDefault(engine => engine.EngineType == OcrEngineType.PaddleOcrStandalone);
        if (paddle == null)
        {
            paddle = new VideoOcrEngineItem("Paddle OCR Standalone", OcrEngineType.PaddleOcrStandalone, "Test engine");
            vm.Engines.Add(paddle);
        }
        vm.SelectedEngine = paddle;
        var window = new VideoOcrWindow(vm);
        try
        {
            var checkbox = window.GetLogicalDescendants().OfType<CheckBox>().Single(control =>
                AutomationProperties.GetName(control) == Se.Language.Video.VideoOcr.PaddleUseTextlineOrientation);
            var paddlePanel = Assert.IsType<StackPanel>(checkbox.Parent);
            Assert.True(paddlePanel.IsVisible);
            Assert.False(checkbox.IsChecked);
            checkbox.IsChecked = true;
            Assert.True(vm.PaddleUseTextlineOrientation);
            vm.PaddleUseTextlineOrientation = false;
            Assert.False(checkbox.IsChecked);

            vm.IsRunning = true;
            Assert.False(checkbox.IsEnabled);
            vm.IsRunning = false;
            Assert.True(checkbox.IsEnabled);

            vm.SelectedEngine = vm.Engines.First(engine => engine.EngineType == OcrEngineType.Ollama);
            Assert.False(paddlePanel.IsVisible);
        }
        finally
        {
            vm.IsRunning = false;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SharedTestAndScanEngineFactoryUsesTheCurrentVideoChoice()
    {
        using var scope = IsolateVideoSettings();
        var vm = MakeViewModel();
        Action<string, object> observer = (_, _) => { };
        foreach (var enabled in new[] { false, true })
        {
            vm.PaddleUseTextlineOrientation = enabled;
            var engine = vm.CreatePaddleEngine(observer);

            Assert.Equal(enabled, engine.ResolveTextlineOrientation(OcrEngineType.PaddleOcrStandalone));
            Assert.Equal(enabled, engine.ResolveTextlineOrientation(OcrEngineType.PaddleOcrPython));
            Assert.Same(observer, engine.DiagnosticObserver);
            Assert.Equal(75, engine.MinConfidencePercent);
        }
    }

    [AvaloniaTheory]
    [InlineData("test_frame", false)]
    [InlineData("test_frame", true)]
    [InlineData("scan", false)]
    [InlineData("scan", true)]
    public void DiagnosticSessionRecordsTheRequestedOrientation(string operation, bool enabled)
    {
        using var scope = IsolateVideoSettings();
        var vm = MakeViewModel();
        vm.PaddleUseTextlineOrientation = enabled;
        typeof(VideoOcrViewModel).GetMethod("BeginScanReport", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(vm, new object[] { operation });
        using var report = Assert.IsType<VideoOcrScanReport>(typeof(VideoOcrViewModel)
            .GetField("_scanReport", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm));
        var archiveFolder = Path.Combine(Path.GetTempPath(), "video_ocr_orientation_report_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(archiveFolder);
        var archivePath = Path.Combine(archiveFolder, "report.zip");
        try
        {
            report.SaveArchive(archivePath);
            using var archive = ZipFile.OpenRead(archivePath);
            using var reader = new StreamReader(archive.GetEntry("ocr-report.jsonl")!.Open());
            using var json = JsonDocument.Parse(reader.ReadLine()!);
            var session = json.RootElement.GetProperty("data");

            Assert.Equal(operation, session.GetProperty("operation").GetString());
            Assert.Equal(enabled, session.GetProperty("settings").GetProperty("paddleUseTextlineOrientation").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(archiveFolder))
            {
                Directory.Delete(archiveFolder, recursive: true);
            }
        }
    }
}
