using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// A separate, optional source of position evidence. A detector can omit one glyph and
/// move its box while the actual caption stays still. Certify that case from the thin,
/// bright strokes at fixed image coordinates, including samples that OCR discarded.
/// Uncertain evidence leaves the conservative geometry-only formatter unchanged.
/// </summary>
internal static class VideoOcrVisualPositionStabilizer
{
    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        internal bool Intersects(Bounds other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    private sealed record Candidate(VideoOcrFrameGroup Group, PaddleOcrTextRegion Region,
        Bounds Bounds, double DurationMs, int RepresentativeFrame);

    /// <summary>
    /// Does disk/image work; the caller must run this off the UI thread. Memory is bounded
    /// by one fixed ROI and three reference masks, never by the length of the video.
    /// </summary>
    internal static Dictionary<VideoOcrLineBuilder.OcrLine, PaddleOcrTextRegion> FindStableAnchors(
        IReadOnlyList<VideoOcrLineBuilder.OcrLine> lines, double framesPerSecond,
        double selectionX, double selectionY, double scale, int videoWidth, int videoHeight,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<VideoOcrLineBuilder.OcrLine, PaddleOcrTextRegion>();
        if (!double.IsFinite(framesPerSecond) || framesPerSecond <= 0 ||
            !double.IsFinite(scale) || scale <= 0 || videoWidth <= 0 || videoHeight <= 0)
        {
            return result;
        }

        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Most captions already pass the inexpensive geometry check. Only revisit
            // runs that would otherwise be split into several visible position events.
            if (VideoOcrPositionedLineFormatter.Project(line, framesPerSecond,
                    selectionX, selectionY, scale, videoWidth, videoHeight).Count <= 1)
            {
                continue;
            }

            if (FindAnchor(line, lines, framesPerSecond, cancellationToken) is { } anchor)
            {
                result.Add(line, anchor);
            }
        }

        return result;
    }

    private static PaddleOcrTextRegion? FindAnchor(VideoOcrLineBuilder.OcrLine line,
        IReadOnlyList<VideoOcrLineBuilder.OcrLine> lines, double fps, CancellationToken token)
    {
        if (line.RegionGroups is not { Count: > 1 } groups ||
            !double.IsFinite(line.StartMs) || !double.IsFinite(line.EndMs) || line.EndMs <= line.StartMs)
        {
            return null;
        }

        var source = groups[0];
        var folder = Path.GetDirectoryName(source.RepresentativeFileName);
        if (string.IsNullOrEmpty(folder) || !double.IsFinite(source.OffsetMs) ||
            groups.Any(group => group.OffsetMs != source.OffsetMs ||
                                Path.GetDirectoryName(group.RepresentativeFileName) != folder))
        {
            return null;
        }

        // Use the FINAL timing, not just the contributing groups. Refinement may trim
        // or extend a run. Every sample whose timestamp is inside [start, end) must be
        // read, including gaps and extended tails; an absent image rejects the proof.
        var first = Math.Ceiling((line.StartMs - source.OffsetMs) * fps / 1000.0 - 1e-7);
        var last = Math.Ceiling((line.EndMs - source.OffsetMs) * fps / 1000.0 - 1e-7) - 1;
        if (first < 0 || last >= int.MaxValue || !double.IsFinite(first) || !double.IsFinite(last) || last <= first)
        {
            return null;
        }

        var firstFrame = (int)first;
        var lastFrame = (int)last;
        var normalizedText = NormalizeText(line.Text);
        var candidates = new List<Candidate>();
        foreach (var group in groups)
        {
            if (group.OcrRegions is not { Count: 1 } regions ||
                NormalizeText(regions[0].Text) != normalizedText ||
                !TryGetBounds(regions[0].BoundingBox, out var bounds) ||
                !TryGetFrameIndex(group.RepresentativeFileName, out var representative) ||
                representative < firstFrame || representative > lastFrame)
            {
                continue;
            }

            var duration = Math.Min(line.EndMs, group.GetEndMs(fps)) -
                           Math.Max(line.StartMs, group.GetStartMs(fps));
            if (duration > 0)
            {
                candidates.Add(new Candidate(group, regions[0], bounds, duration, representative));
            }
        }

        if (candidates.Count == 0 || normalizedText.Length == 0)
        {
            return null;
        }

        // Prefer a complete OCR reading close to the observed duration-weighted median.
        // A partial reading cannot anchor the line merely because it has high confidence.
        var medianX = WeightedMedian(candidates, candidate => candidate.Region.BoundingBox.Center.X);
        var medianY = WeightedMedian(candidates, candidate => candidate.Region.BoundingBox.Center.Y);
        candidates = candidates.OrderBy(candidate =>
                Math.Abs(candidate.Region.BoundingBox.Center.X - medianX) +
                Math.Abs(candidate.Region.BoundingBox.Center.Y - medianY))
            .ThenByDescending(candidate => candidate.DurationMs)
            .ThenByDescending(candidate => candidate.Region.Confidence)
            .DistinctBy(candidate => candidate.Group.RepresentativeFileName)
            .Take(3).ToList();

        var boundsOfCandidates = new Bounds(candidates.Min(candidate => candidate.Bounds.Left),
            candidates.Min(candidate => candidate.Bounds.Top), candidates.Max(candidate => candidate.Bounds.Right),
            candidates.Max(candidate => candidate.Bounds.Bottom));

        // Do not let an independent, stationary HUD in the same ROI certify movement
        // of this caption. Disjoint simultaneous regions are still checked separately.
        if (lines.Any(other => !ReferenceEquals(other, line) && other.StartMs < line.EndMs &&
                               other.EndMs > line.StartMs && other.RegionGroups != null &&
                               other.RegionGroups.Any(group => group.GetStartMs(fps) < line.EndMs &&
                                   group.GetEndMs(fps) > line.StartMs && group.OcrRegions != null &&
                                   group.OcrRegions.Any(region => TryGetBounds(region.BoundingBox, out var bounds) &&
                                                                  bounds.Intersects(boundsOfCandidates)))))
        {
            return null;
        }

        // The small opening removes broad bright scenery while preserving light text
        // strokes against their dark outline. Scale its radius with the detected text,
        // rather than changing comparison tolerance with the video's export resolution.
        var shortest = candidates.Min(candidate => Math.Min(candidate.Bounds.Width, candidate.Bounds.Height));
        var radius = Math.Clamp(shortest / 24, 1, 8);
        var padding = radius * 2;
        var roi = new Bounds(Math.Max(0, boundsOfCandidates.Left - padding),
            Math.Max(0, boundsOfCandidates.Top - padding), boundsOfCandidates.Right + padding,
            boundsOfCandidates.Bottom + padding);
        if (roi.Width <= padding * 2 || roi.Height <= padding * 2 ||
            (long)roi.Width * roi.Height > 512 * 512)
        {
            return null;
        }

        byte[]? persistent = null;
        var references = new Dictionary<int, byte[]>();
        var imageWidth = 0;
        var imageHeight = 0;
        for (var frame = firstFrame; frame <= lastFrame; frame++)
        {
            token.ThrowIfCancellationRequested();
            var mask = ReadStrokeMask(source.GetSiblingFrameFileName(frame), roi, radius,
                ref imageWidth, ref imageHeight);
            if (mask == null)
            {
                return null;
            }

            if (candidates.Any(candidate => candidate.RepresentativeFrame == frame))
            {
                references[frame] = mask;
            }

            if (persistent == null)
            {
                persistent = (byte[])mask.Clone();
            }
            else
            {
                for (var i = 0; i < persistent.Length; i++)
                {
                    persistent[i] &= mask[i];
                }
            }
        }

        if (persistent == null)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (references.TryGetValue(candidate.RepresentativeFrame, out var reference) &&
                HasPersistentStrokes(candidate.Bounds, roi, reference, persistent))
            {
                return candidate.Region;
            }
        }

        return null;
    }

    private static bool HasPersistentStrokes(Bounds bounds, Bounds roi, byte[] reference, byte[] persistent)
    {
        var horizontal = bounds.Width >= bounds.Height;
        var counts = new int[3];
        var retained = new int[3];
        var minX = bounds.Right;
        var maxX = bounds.Left;
        var minY = bounds.Bottom;
        var maxY = bounds.Top;
        for (var y = bounds.Top; y < bounds.Bottom; y++)
        {
            for (var x = bounds.Left; x < bounds.Right; x++)
            {
                var index = (y - roi.Top) * roi.Width + x - roi.Left;
                if (reference[index] == 0)
                {
                    continue;
                }

                var third = horizontal ? (x - bounds.Left) * 3 / bounds.Width : (y - bounds.Top) * 3 / bounds.Height;
                counts[third]++;
                if (persistent[index] == 0)
                {
                    continue;
                }

                retained[third]++;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }

        var count = counts.Sum();
        var area = bounds.Width * bounds.Height;
        // Require strong spatial support over the whole word/line, not a few stationary
        // pixels or an unchanged patch of scenery next to moving text. Requiring the
        // same strokes in ALL samples prevents cumulative drift and out-and-back motion.
        return count >= Math.Max(16, area * 0.02) && count <= area * 0.4 &&
               retained.Sum() >= count * 0.8 &&
               Enumerable.Range(0, 3).All(i => counts[i] >= 4 && retained[i] >= counts[i] * 0.7) &&
               maxX - minX + 1 >= bounds.Width * (horizontal ? 0.7 : 0.25) &&
               maxY - minY + 1 >= bounds.Height * (horizontal ? 0.25 : 0.7);
    }

    private static byte[]? ReadStrokeMask(string fileName, Bounds roi, int radius,
        ref int imageWidth, ref int imageHeight)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(fileName);
            if (bitmap == null || bitmap.Width < roi.Right || bitmap.Height < roi.Bottom ||
                (imageWidth != 0 && (imageWidth != bitmap.Width || imageHeight != bitmap.Height)))
            {
                return null;
            }

            imageWidth = bitmap.Width;
            imageHeight = bitmap.Height;
            var gray = new byte[roi.Width * roi.Height];
            for (var y = 0; y < roi.Height; y++)
            {
                for (var x = 0; x < roi.Width; x++)
                {
                    var color = bitmap.GetPixel(roi.Left + x, roi.Top + y);
                    gray[y * roi.Width + x] = (byte)((color.Red * 299 + color.Green * 587 + color.Blue * 114) / 1000);
                }
            }

            var work = new byte[gray.Length];
            var opened = new byte[gray.Length];
            Filter(gray, work, roi.Width, roi.Height, radius, horizontal: true, minimum: true);
            Filter(work, opened, roi.Width, roi.Height, radius, horizontal: false, minimum: true);
            Filter(opened, work, roi.Width, roi.Height, radius, horizontal: true, minimum: false);
            Filter(work, opened, roi.Width, roi.Height, radius, horizontal: false, minimum: false);
            for (var i = 0; i < gray.Length; i++)
            {
                gray[i] = gray[i] >= 160 && gray[i] - opened[i] >= 70 ? (byte)1 : (byte)0;
            }

            return gray;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void Filter(byte[] source, byte[] destination, int width, int height, int radius,
        bool horizontal, bool minimum)
    {
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var value = minimum ? byte.MaxValue : byte.MinValue;
                for (var offset = -radius; offset <= radius; offset++)
                {
                    var sx = horizontal ? Math.Clamp(x + offset, 0, width - 1) : x;
                    var sy = horizontal ? y : Math.Clamp(y + offset, 0, height - 1);
                    var sample = source[sy * width + sx];
                    value = minimum ? Math.Min(value, sample) : Math.Max(value, sample);
                }

                destination[y * width + x] = value;
            }
        }
    }

    private static bool TryGetBounds(PaddleOcrBoundingBox box, out Bounds bounds)
    {
        bounds = default;
        var points = new[] { box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight };
        if (points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
                                point.X < 0 || point.Y < 0 || point.X > int.MaxValue / 2 || point.Y > int.MaxValue / 2))
        {
            return false;
        }

        bounds = new Bounds((int)Math.Floor(points.Min(point => point.X)),
            (int)Math.Floor(points.Min(point => point.Y)), (int)Math.Ceiling(points.Max(point => point.X)),
            (int)Math.Ceiling(points.Max(point => point.Y)));
        return bounds.Width > 0 && bounds.Height > 0;
    }

    private static bool TryGetFrameIndex(string fileName, out int frame)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        frame = -1;
        return name.StartsWith("img", StringComparison.Ordinal) &&
               int.TryParse(name.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out frame);
    }

    private static string NormalizeText(string text) =>
        string.Concat(VideoOcrLineBuilder.CleanOcrResult(text).Where(character => !char.IsWhiteSpace(character)));

    private static double WeightedMedian(IReadOnlyList<Candidate> candidates, Func<Candidate, double> coordinate)
    {
        var half = candidates.Sum(candidate => candidate.DurationMs) / 2;
        var accumulated = 0d;
        foreach (var candidate in candidates.OrderBy(coordinate))
        {
            accumulated += candidate.DurationMs;
            if (accumulated >= half)
            {
                return coordinate(candidate);
            }
        }

        return coordinate(candidates[^1]);
    }
}
