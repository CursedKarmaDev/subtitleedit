using Nikse.SubtitleEdit.Logic.Media;
using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// Sharpens the subtitle boundaries after line building. The scan samples the video at a
/// few frames per second, so every start/end time snaps to that grid - 200ms bins at the
/// default 5 fps. For each boundary this re-extracts just the one coarse interval around
/// it at <see cref="FineFps"/>, computes the same brightness masks the grouper uses, and
/// finds the frame where the subtitle actually appears or disappears. No OCR is involved,
/// so the cost is two tiny ffmpeg calls per subtitle.
/// </summary>
public static class VideoOcrTimingRefiner
{
    // Used only when a frame's real timestamp could not be parsed from ffmpeg's showinfo.
    private const double FallbackStepMs = 20;

    public sealed class Context
    {
        public string VideoFileName { get; init; } = string.Empty;

        /// <summary>Folder with the coarse scan frames ("img%06d.jpg"), used for reference masks.</summary>
        public string FramesFolder { get; init; } = string.Empty;

        public double CoarseFps { get; init; }

        /// <summary>Video time of the first coarse frame (the scanned range's start), so
        /// a line's video time maps back to its frame file in <see cref="FramesFolder"/>.</summary>
        public double OffsetMs { get; init; }

        /// <summary>How far the player's timeline (all times here) is ahead of ffmpeg's "-ss" (#16966).</summary>
        public double TimelineOffsetMs { get; init; }
        public int BrightnessMinimum { get; init; }
        public int ImageSimilarityPercent { get; init; }

        /// <summary>Recognized groups provide text-box geometry for each coarse boundary frame.</summary>
        public IReadOnlyList<VideoOcrFrameGroup> Groups { get; init; } = Array.Empty<VideoOcrFrameGroup>();

        /// <summary>The crop/scale part of the extraction filter, identical to the scan's.</summary>
        public string CropAndScaleFilter { get; init; } = string.Empty;
    }

    public static async Task RefineAsync(
        List<VideoOcrLineBuilder.OcrLine> lines,
        Context context,
        Action<int, int>? progress,
        CancellationToken cancellationToken)
    {
        if (lines.Count == 0 || context.CoarseFps <= 0 || context.CoarseFps >= 25)
        {
            return; // the scan grid is already fine enough
        }

        var done = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2),
        };

        var refinements = new LineRefinement[lines.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, lines.Count), options, async (index, ct) =>
        {
            refinements[index] = await RefineLineAsync(lines[index], context, ct);
            progress?.Invoke(Interlocked.Increment(ref done), lines.Count);
        });

        ReconcileOverlaps(lines, refinements);
    }

    internal readonly record struct LineRefinement(
        double OriginalStartMs, double OriginalEndMs, bool HasStartTransition, bool HasEndTransition);

    internal static void ReconcileOverlaps(IReadOnlyList<VideoOcrLineBuilder.OcrLine> lines,
        IReadOnlyList<LineRefinement> refinements)
    {
        // Text in different regions may overlap independently. Find the preceding line
        // on the same track even when other regions are interleaved in the output list.
        // A null track ID keeps the legacy whole-frame lines together.
        foreach (var track in Enumerable.Range(0, lines.Count).GroupBy(index => lines[index].RegionTrackId))
        {
            var indices = track.ToArray();
            for (var i = 1; i < indices.Length; i++)
            {
                var previousIndex = indices[i - 1];
                var currentIndex = indices[i];
                var previous = lines[previousIndex];
                var current = lines[currentIndex];
                // Only reconcile overlap introduced by refinement. Existing overlap
                // is not evidence that either original boundary is wrong.
                if (current.StartMs >= previous.EndMs ||
                    refinements[currentIndex].OriginalStartMs < refinements[previousIndex].OriginalEndMs)
                {
                    continue;
                }

                if (refinements[currentIndex].HasStartTransition && !refinements[previousIndex].HasEndTransition &&
                    current.StartMs > previous.StartMs && current.StartMs < current.EndMs)
                {
                    // A measured appearance must not be delayed to an unconfirmed coarse
                    // end. The previous subtitle gives way at that observed transition.
                    previous.EndMs = current.StartMs;
                }
                else if (previous.EndMs < current.EndMs)
                {
                    // Keep the existing precedence when both boundaries have evidence (or
                    // both are ambiguous), but never erase a line with a non-positive duration.
                    current.StartMs = previous.EndMs;
                }
            }
        }
    }

    private static async Task<LineRefinement> RefineLineAsync(VideoOcrLineBuilder.OcrLine line, Context context, CancellationToken cancellationToken)
    {
        var coarseStepMs = 1000.0 / context.CoarseFps;
        var originalStartMs = line.StartMs;
        var originalEndMs = line.EndMs;
        var hasStartTransition = false;
        var hasEndTransition = false;

        // Start: the subtitle was first seen on the coarse frame at StartMs, so the true
        // appearance lies within the coarse step before it.
        var startReference = LoadCoarseMask(context,
            (int)Math.Round((originalStartMs - context.OffsetMs) * context.CoarseFps / 1000.0), line.RegionGroups);
        if (startReference != null)
        {
            var windowStart = Math.Max(0, line.StartMs - coarseStepMs);
            var frames = await ExtractWindowAsync(context, windowStart, line.StartMs - windowStart + 60, cancellationToken);
            var refined = FindTransition(GetSimilarities(frames, startReference, context), findStart: true, FallbackStepMs);
            CleanUp(frames);
            if (refined.HasValue && refined.Value.TimeMs <= line.StartMs)
            {
                line.StartMs = refined.Value.TimeMs;
                hasStartTransition = refined.Value.IsObserved;
            }
        }

        // End: the subtitle was last seen on the coarse frame before EndMs, so the true
        // disappearance lies within the final coarse step.
        var endReference = LoadCoarseMask(context,
            (int)Math.Round((originalEndMs - context.OffsetMs) * context.CoarseFps / 1000.0) - 1, line.RegionGroups);
        if (endReference != null)
        {
            var windowStart = Math.Max(0, line.EndMs - coarseStepMs);
            var frames = await ExtractWindowAsync(context, windowStart, line.EndMs - windowStart + 60, cancellationToken);
            var refined = FindTransition(GetSimilarities(frames, endReference, context), findStart: false, FallbackStepMs);
            CleanUp(frames);
            if (refined.HasValue && refined.Value.TimeMs <= line.EndMs && refined.Value.TimeMs > line.StartMs)
            {
                line.EndMs = refined.Value.TimeMs;
                hasEndTransition = refined.Value.IsObserved;
            }
        }

        return new LineRefinement(originalStartMs, originalEndMs, hasStartTransition, hasEndTransition);
    }

    /// <summary>
    /// The pure decision: given the boundary window's frames flagged similar/not-similar to
    /// the in-subtitle reference, the subtitle starts at the first similar frame - and ends
    /// where the frame after the last similar one begins (that is the moment the text is
    /// gone; the fallback step covers a last similar frame at the window's edge). Null when
    /// no frame matches (a fade or borderline mask - the coarse time is kept).
    /// </summary>
    internal static double? PickTransition(IReadOnlyList<(double TimeMs, bool IsSimilar)> frames, bool findStart, double fallbackStepMs)
    {
        return FindTransition(frames, findStart, fallbackStepMs)?.TimeMs;
    }

    internal readonly record struct Transition(double TimeMs, bool IsObserved);

    internal static Transition? FindTransition(IReadOnlyList<(double TimeMs, bool IsSimilar)> frames, bool findStart, double fallbackStepMs)
    {
        if (findStart)
        {
            for (var i = 0; i < frames.Count; i++)
            {
                if (frames[i].IsSimilar)
                {
                    // Matching at the window's edge is only a bound: no appearance was
                    // observed unless a non-matching frame came before it.
                    return new Transition(frames[i].TimeMs, i > 0);
                }
            }

            return null;
        }

        for (var i = frames.Count - 1; i >= 0; i--)
        {
            if (frames[i].IsSimilar)
            {
                return i + 1 < frames.Count
                    ? new Transition(frames[i + 1].TimeMs, true)
                    : new Transition(frames[i].TimeMs + fallbackStepMs, false);
            }
        }

        return null;
    }

    internal sealed record ReferenceMask(byte[]? FullFrameMask,
        IReadOnlyList<PaddleOcrTextRegion>? Regions, byte[][]? RegionMasks);

    internal static List<(double TimeMs, bool IsSimilar)> GetSimilarities(
        List<(string FileName, double TimeMs)> frames, ReferenceMask reference, Context context)
    {
        var result = new List<(double, bool)>(frames.Count);
        foreach (var frame in frames)
        {
            if (reference.RegionMasks != null && reference.Regions != null)
            {
                var regionMasks = VideoOcrRegionGrouper.CreateMasks(frame.FileName, reference.Regions, context.BrightnessMinimum);
                if (regionMasks != null)
                {
                    var regionsSimilar = VideoOcrRegionGrouper.GetSimilarityPercent(reference.RegionMasks,
                        regionMasks, context.BrightnessMinimum) >= context.ImageSimilarityPercent;
                    result.Add((frame.TimeMs, regionsSimilar));
                    continue;
                }
            }

            // Engines without region boxes, or unreadable region crops, retain the
            // original whole-frame comparison as a fallback.
            var mask = VideoOcrFrameGrouper.MakeThumbnail(frame.FileName, context.BrightnessMinimum);
            var fullFrameReference = reference.FullFrameMask;
            if (mask == null || fullFrameReference == null)
            {
                // A failed decode supplies no evidence that the text appeared or
                // disappeared. Only comparable images participate in transitions.
                continue;
            }

            var similar = mask.Length == fullFrameReference.Length &&
                          (context.BrightnessMinimum > 0
                              ? !VideoOcrFrameGrouper.IsBlank(mask) &&
                                VideoOcrFrameGrouper.GetMaskSimilarityPercent(fullFrameReference, mask) >= context.ImageSimilarityPercent
                              : VideoOcrFrameGrouper.GetSimilarityPercent(fullFrameReference, mask) >= context.ImageSimilarityPercent);
            result.Add((frame.TimeMs, similar));
        }

        return result;
    }

    internal static ReferenceMask? LoadCoarseMask(Context context, int frameIndex,
        IReadOnlyList<VideoOcrFrameGroup>? groupsOverride = null)
    {
        if (frameIndex < 0)
        {
            return null;
        }

        var fileName = Path.Combine(context.FramesFolder, $"img{frameIndex:000000}.jpg");
        if (!File.Exists(fileName))
        {
            return null;
        }

        var regions = (groupsOverride ?? context.Groups).FirstOrDefault(group => frameIndex >= group.StartFrame &&
            frameIndex <= group.EndFrame && group.OcrRegions is { Count: > 0 })?.OcrRegions;
        var regionMasks = regions != null
            ? VideoOcrRegionGrouper.CreateMasks(fileName, regions, context.BrightnessMinimum)
            : null;
        if (regionMasks != null && context.BrightnessMinimum > 0 &&
            regionMasks.All(VideoOcrFrameGrouper.IsBlank))
        {
            regionMasks = null;
        }

        if (groupsOverride != null)
        {
            // Independent region tracks must never borrow a timing signal from a HUD
            // or another subtitle elsewhere in the image. Without a readable, non-empty
            // reference for this region, retain its coarse boundary instead.
            return regionMasks == null || regionMasks.All(region => region.All(pixel => pixel == 0))
                ? null
                : new ReferenceMask(null, regions, regionMasks);
        }

        var mask = VideoOcrFrameGrouper.MakeThumbnail(fileName, context.BrightnessMinimum);
        if (mask != null && context.BrightnessMinimum > 0 && VideoOcrFrameGrouper.IsBlank(mask))
        {
            mask = null;
        }

        return mask == null && regionMasks == null ? null : new ReferenceMask(mask, regions, regionMasks);
    }

    /// <summary>
    /// Extracts every source frame in the window (no resampling) and pairs each with its real
    /// timestamp, parsed from ffmpeg's showinfo filter. Assuming a uniform grid instead put
    /// each label off by up to one source frame - the dominant part of the remaining error.
    /// </summary>
    private static async Task<List<(string FileName, double TimeMs)>> ExtractWindowAsync(
        Context context, double windowStartMs, double lengthMs, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(context.FramesFolder, "refine_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);

        // The seek is on ffmpeg's timeline; frame times come back relative to it.
        var seekMs = Math.Max(0, windowStartMs - context.TimelineOffsetMs);
        var baseMs = seekMs + context.TimelineOffsetMs;
        var arguments = "-nostdin -y " +
                        $"-ss {(seekMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)} " +
                        $"-i \"{context.VideoFileName}\" " +
                        $"-t {(lengthMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)} " +
                        $"-vf \"showinfo,{context.CropAndScaleFilter}\" " +
                        $"-q:v 2 \"{Path.Combine(folder, "f%03d.jpg")}\"";

        // showinfo logs one line per frame: "... n:  3 ... pts_time:0.125208 ..." - the
        // frame's timestamp relative to the seek point.
        var frameTimes = new Dictionary<int, double>();
        using var process = FfmpegGenerator.GetProcess(arguments, (_, e) =>
        {
            if (e.Data == null || !e.Data.Contains("pts_time:"))
            {
                return;
            }

            var match = ShowInfoRegex.Match(e.Data);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, out var frameNumber) &&
                double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ptsSeconds))
            {
                lock (frameTimes)
                {
                    frameTimes[frameNumber] = baseMs + Math.Max(0, ptsSeconds) * 1000.0;
                }
            }
        });
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
            }
            catch
            {
                // ignore
            }

            throw;
        }

        var files = Directory.GetFiles(folder, "*.jpg").OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            // CleanUp works off the first frame's path, so with no frames the folder was never
            // removed - one leaked "refine_<guid>" directory per boundary ffmpeg produced nothing for.
            try
            {
                Directory.Delete(folder, true);
            }
            catch
            {
                // ignore
            }

            return new List<(string, double)>();
        }

        var result = new List<(string, double)>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            // Output file f001.jpg is showinfo frame n:0. Frames whose line got lost fall
            // back to a uniform grid - still within one coarse interval of the truth.
            double time;
            lock (frameTimes)
            {
                time = frameTimes.TryGetValue(i, out var t) ? t : windowStartMs + i * FallbackStepMs;
            }

            result.Add((files[i], time));
        }

        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex ShowInfoRegex = new(
        @" n:\s*(\d+).*?\spts_time:([0-9.]+)",
        System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static void CleanUp(List<(string FileName, double TimeMs)> frames)
    {
        if (frames.Count == 0)
        {
            return;
        }

        try
        {
            Directory.Delete(Path.GetDirectoryName(frames[0].FileName)!, true);
        }
        catch
        {
            // ignore
        }
    }
}
