using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nikse.SubtitleEdit.Features.Shared;
using Nikse.SubtitleEdit.Logic;
using Nikse.SubtitleEdit.Logic.Config;
using Nikse.SubtitleEdit.Logic.Media;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

public partial class VideoOcrViewModel
{
    private VideoOcrScanReport? _scanReport;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveScanReportCommand))]
    private bool _hasScanReport;

    private bool CanSaveScanReport() => HasScanReport && !IsRunning;

    private void BeginScanReport(string operation)
    {
        try
        {
            _scanReport ??= new VideoOcrScanReport();
            var ranges = VideoOcrTimeRanges.Parse(TimeRanges, DurationSeconds, out _);
            var includeImages = operation == "test_frame" || ranges != null && ranges.Sum(range => range.LengthSeconds) <= 30;
            _scanReport.BeginSession(operation, new
            {
                appVersion = Se.Version,
                forkVersion = Se.ForkVersion,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                videoName = Path.GetFileName(_videoFileName),
                VideoWidth,
                VideoHeight,
                DurationSeconds,
                PreviewPositionSeconds,
                engine = SelectedEngine.EngineType.ToString(),
                paddleLanguage = SelectedPaddleLanguage?.Code,
                paddleMode = Se.Settings.Ocr.PaddleOcrMode,
                PaddleUseTextlineOrientation,
                FramesPerSecond,
                BrightnessMinimum,
                TimeRanges,
                SelectionX,
                SelectionY,
                SelectionWidth,
                SelectionHeight,
                Se.Settings.Video.VideoOcr.MaxImageWidth,
                Se.Settings.Video.VideoOcr.ImageSimilarityPercent,
                TextSimilarityPercent,
                MaxGapMs,
                MinDurationMs,
                PreserveOcrTextPositions,
                AddAssaPositionTag,
                KeepExistingLines,
                DoFixOcrErrors,
                dictionary = SelectedDictionary?.ToString(),
                paddleMinConfidencePercent = 75,
                cropAndScale = GetCropAndScaleFilter(),
            }, includeImages);
            HasScanReport = true;
        }
        catch (Exception exception)
        {
            Se.LogError(exception, "Video OCR: could not create scan report");
        }
    }

    private void FinishScanReport(string status, string? error = null)
    {
        _scanReport?.Write("session_end", new { status, error, gridLineCount = Lines.Count });
    }

    private void ReportOutputLines(string stage)
    {
        if (_scanReport == null)
        {
            return;
        }

        foreach (var line in Lines)
        {
            _scanReport.Write("output", new
            {
                stage,
                line.Number,
                startMs = line.StartTime.TotalMilliseconds,
                endMs = line.EndTime.TotalMilliseconds,
                line.Text,
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveScanReport))]
    private async Task SaveScanReport()
    {
        if (_scanReport == null || IsRunning || Window == null)
        {
            return;
        }

        var selected = await NativePickers.SaveFilePickerAsync(Window, new FilePickerSaveOptions
        {
            Title = Se.Language.Video.VideoOcr.SaveScanReport,
            SuggestedFileName = Path.GetFileNameWithoutExtension(_videoFileName) + ".ocr-report.zip",
            DefaultExtension = "zip",
            FileTypeChoices = new[] { new FilePickerFileType("OCR scan report") { Patterns = new[] { "*.zip" } } },
            ShowOverwritePrompt = true,
        });
        var path = selected?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            path += ".zip";
        }

        try
        {
            _scanReport.SaveArchive(path);
            if (_scanReport.Error != null)
            {
                throw new IOException("The report is incomplete: " + _scanReport.Error);
            }

            ProgressText = string.Format(Se.Language.Video.VideoOcr.ScanReportSavedX, path);
        }
        catch (Exception exception)
        {
            await MessageBox.Show(Window, Se.Language.General.Error, exception.Message, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
