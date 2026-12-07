using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Nikse.SubtitleEdit.Core.Common;
using Nikse.SubtitleEdit.Core.SubtitleFormats;
using Nikse.SubtitleEdit.Logic;
using Nikse.SubtitleEdit.Features.Shared;
using Nikse.SubtitleEdit.Logic.Media;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// Exports recognized Video OCR text as Advanced SubStation Alpha and remuxes
/// MP4 into MKV, optionally attaching the generated ASS as a selectable track.
/// The video/audio streams are copied rather than re-encoded.
/// </summary>
public static class VideoOcrMediaExport
{
    private static readonly FilePickerFileType AssFileType = new("ASS subtitles")
    {
        Patterns = new[] { "*.ass" },
    };

    private static readonly FilePickerFileType MkvFileType = new("Matroska video")
    {
        Patterns = new[] { "*.mkv" },
    };

    public static async Task ExportAssAsync(Window window, VideoOcrViewModel vm)
    {
        if (vm.IsRunning || vm.Lines.Count == 0)
        {
            return;
        }

        var output = await PickOutput(window, vm, ".ass", "_ocr.ass", AssFileType);
        if (output == null)
        {
            return;
        }

        vm.IsRunning = true;
        try
        {
            await File.WriteAllTextAsync(output, BuildAss(vm), new UTF8Encoding(false));
            await MessageBox.Show(window, "Video OCR", "ASS subtitles saved:\n" + output,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception exception)
        {
            await ShowFailure(window, exception);
        }
        finally
        {
            vm.IsRunning = false;
        }
    }

    /// <summary>Pick a previously edited or translated ASS file and mux it with the original video.</summary>
    public static async Task AttachExistingAssAsync(Window window, VideoOcrViewModel vm)
    {
        if (vm.IsRunning)
        {
            return;
        }

        var selections = await NativePickers.OpenFilePickerAsync(window, new FilePickerOpenOptions
        {
            Title = "Choose an ASS subtitle file to include in the MKV",
            AllowMultiple = false,
            FileTypeFilter = new[] { AssFileType },
        });
        var fileName = selections.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(fileName) &&
            string.Equals(Path.GetExtension(fileName), ".ass", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(fileName))
        {
            await CreateMkvAsync(window, vm, true, fileName);
        }
    }

    /// <param name="attachAss">Attach the current OCR lines or a separately selected ASS as a selectable track.</param>
    public static async Task CreateMkvAsync(Window window, VideoOcrViewModel vm, bool attachAss, string? externalAss = null)
    {
        if (vm.IsRunning || string.IsNullOrWhiteSpace(vm.VideoFileName) ||
            !File.Exists(vm.VideoFileName) || (attachAss && vm.Lines.Count == 0 && externalAss == null))
        {
            return;
        }

        var output = await PickOutput(window, vm, ".mkv",
            attachAss ? "_subtitled.mkv" : ".mkv", MkvFileType);
        if (output == null)
        {
            return;
        }

        // Do not allow overwriting the input while ffmpeg reads it.
        if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(vm.VideoFileName),
                StringComparison.OrdinalIgnoreCase))
        {
            await MessageBox.Show(window, "Video OCR", "Choose an output path different from the source video.",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        vm.IsRunning = true;
        string? tempFolder = null;
        try
        {
            string? subtitleFile = externalAss;
            if (attachAss && subtitleFile == null)
            {
                tempFolder = Path.Combine(Path.GetTempPath(), "se-video-ocr-mux-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempFolder);
                subtitleFile = Path.Combine(tempFolder, "ocr.ass");
                await File.WriteAllTextAsync(subtitleFile, BuildAss(vm), new UTF8Encoding(false));
            }

            if (!FfmpegHelper.IsFfmpegInstalled())
            {
                throw new FileNotFoundException("FFmpeg is not installed or configured in Subtitle Edit.");
            }

            var ffmpeg = FfmpegHelper.GetFfmpegLocation();
            if (string.IsNullOrWhiteSpace(ffmpeg))
            {
                throw new FileNotFoundException("FFmpeg is not configured in Subtitle Edit.");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = false,
            };
            startInfo.ArgumentList.Add("-hide_banner");
            startInfo.ArgumentList.Add("-nostdin");
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(vm.VideoFileName);
            if (subtitleFile != null)
            {
                startInfo.ArgumentList.Add("-i");
                startInfo.ArgumentList.Add(subtitleFile);
            }

            // All original tracks survive the remux; no video/audio quality loss.
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0");
            if (subtitleFile != null)
            {
                startInfo.ArgumentList.Add("-map");
                startInfo.ArgumentList.Add("1:0");
            }
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("copy");
            // Matroska accepts ASS streams directly; copy retains ASS positioning.
            startInfo.ArgumentList.Add(output);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                throw new InvalidOperationException("FFmpeg could not be started.");
            }

            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var log = await stderr;
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("FFmpeg exited with code " +
                    process.ExitCode + "\n" + log[^Math.Min(1600, log.Length)..]);
            }

            await MessageBox.Show(window, "Video OCR",
                attachAss ? "MKV created with selectable ASS subtitles:\n" + output
                          : "MKV remux complete:\n" + output,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception exception)
        {
            await ShowFailure(window, exception);
        }
        finally
        {
            vm.IsRunning = false;
            if (tempFolder != null)
            {
                try { Directory.Delete(tempFolder, true); } catch { /* temporary cleanup only */ }
            }
        }
    }

    /// <summary>
    /// Keep original ASS override tags such as \pos(x,y), avoiding any SRT conversion.
    /// </summary>
    internal static string BuildAss(VideoOcrViewModel vm)
    {
        var subtitle = new Subtitle();
        foreach (var line in vm.Lines.OrderBy(x => x.StartTime))
        {
            subtitle.Paragraphs.Add(new Paragraph(line.Text,
                line.StartTime.TotalMilliseconds, line.EndTime.TotalMilliseconds));
        }

        subtitle.Renumber();
        var style = new SsaStyle
        {
            FontName = "Arial",
            FontSize = (decimal)Math.Max(20, Math.Round(vm.VideoHeight / 40.0)),
            Bold = true,
            OutlineWidth = 3,
            ShadowWidth = 0,
        };
        var header = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            AdvancedSubStationAlpha.HeaderNoStyles, "Video OCR", style.ToRawAss());
        subtitle.Header = header.Replace("ScriptType: v4.00+",
            "ScriptType: v4.00+" + Environment.NewLine +
            "PlayResX: " + Math.Max(1, vm.VideoWidth) + Environment.NewLine +
            "PlayResY: " + Math.Max(1, vm.VideoHeight));

        return new AdvancedSubStationAlpha().ToText(subtitle, "Video OCR");
    }

    private static async Task<string?> PickOutput(Window window, VideoOcrViewModel vm,
        string extension, string suffix, FilePickerFileType fileType)
    {
        var baseName = Path.GetFileNameWithoutExtension(vm.VideoFileName);
        var suggestedName = baseName + suffix;
        var selected = await NativePickers.SaveFilePickerAsync(window, new FilePickerSaveOptions
        {
            Title = extension == ".ass" ? "Export OCR subtitles as ASS" : "Save Matroska video",
            SuggestedFileName = suggestedName,
            DefaultExtension = extension.TrimStart('.'),
            FileTypeChoices = new[] { fileType },
            ShowOverwritePrompt = true,
        });

        var path = selected?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)
            ? path
            : path + extension;
    }

    private static async Task ShowFailure(Window window, Exception exception)
    {
        await MessageBox.Show(window, "Video OCR export failed", exception.Message,
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
