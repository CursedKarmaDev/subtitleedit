using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// Projects a valid continuous region line onto its observed position segments. Small
/// detector jitter within one line can share an observed anchor; a larger excursion
/// retains every movement segment. Neither operation changes the line's timing.
/// </summary>
internal static class VideoOcrPositionedLineFormatter
{
    internal readonly record struct Part(string Text, string Tag, double StartMs, double EndMs);
    private readonly record struct PositionObservation(PaddleOcrTextRegion Region, double DurationMs);

    internal static List<Part> Project(VideoOcrLineBuilder.OcrLine line, double framesPerSecond,
        double selectionX, double selectionY, double scale, int videoWidth, int videoHeight,
        PaddleOcrTextRegion? visualAnchor = null)
    {
        var result = new List<Part>();
        var positions = new List<PositionObservation>();
        VideoOcrFrameGroup? previousPositionGroup = null;
        var hasContinuousObservations = true;
        var observations = line.RegionGroups?
            .Where(group => group.OcrRegions is { Count: 1 })
            .OrderBy(group => group.StartFrame)
            .ToList();
        if (observations is not { Count: > 0 })
        {
            return result;
        }

        for (var i = 0; i < observations.Count; i++)
        {
            var group = observations[i];
            // Text continuity may bridge a short OCR flicker. Hold the preceding
            // observed position until the next observation, without inventing motion.
            var startMs = i == 0 ? line.StartMs : Math.Max(line.StartMs, group.GetStartMs(framesPerSecond));
            var endMs = i + 1 == observations.Count
                ? line.EndMs
                : Math.Min(line.EndMs, observations[i + 1].GetStartMs(framesPerSecond));
            if (endMs <= startMs)
            {
                continue;
            }

            var region = group.OcrRegions![0];
            // Text continuity can legitimately bridge a blank or discarded OCR blip.
            // That does not prove position continuity: preserve even a small change
            // after an interval for which this line has no accepted observation.
            if (previousPositionGroup != null &&
                (previousPositionGroup.OffsetMs != group.OffsetMs ||
                 (long)previousPositionGroup.EndFrame + 1 != group.StartFrame))
            {
                hasContinuousObservations = false;
            }

            previousPositionGroup = group;
            positions.Add(new PositionObservation(region, endMs - startMs));
            var tag = MakePositionTag(region, selectionX, selectionY, scale, videoWidth, videoHeight);
            var part = new Part(line.Text, tag, startMs, endMs);
            if (result.Count > 0 && result[^1].Tag == tag && result[^1].Text == part.Text &&
                result[^1].EndMs == startMs)
            {
                result[^1] = result[^1] with { EndMs = endMs };
            }
            else
            {
                result.Add(part);
            }
        }

        // The optional visual proof includes every sampled frame, even a discarded OCR
        // observation. It can therefore certify a gap that geometry alone must preserve.
        // Still require an actual position belonging to this line, never a global anchor.
        var anchor = visualAnchor != null && positions.Any(position => ReferenceEquals(position.Region, visualAnchor))
            ? visualAnchor
            : hasContinuousObservations ? FindStableAnchor(positions, scale, videoWidth, videoHeight) : null;
        if (result.Count > 1 && AreContiguous(result) && anchor != null)
        {
            return new List<Part>
            {
                new(line.Text, MakePositionTag(anchor, selectionX, selectionY, scale, videoWidth, videoHeight),
                    result[0].StartMs, result[^1].EndMs),
            };
        }

        return result;
    }

    private static bool AreContiguous(IReadOnlyList<Part> parts)
    {
        for (var i = 1; i < parts.Count; i++)
        {
            if (parts[i - 1].EndMs != parts[i].StartMs)
            {
                return false;
            }
        }

        return true;
    }

    private static PaddleOcrTextRegion? FindStableAnchor(IReadOnlyList<PositionObservation> positions,
        double scale, int videoWidth, int videoHeight)
    {
        if (positions.Count < 2 || !double.IsFinite(scale) || scale <= 0 || videoWidth <= 0 || videoHeight <= 0)
        {
            return null;
        }

        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        // A very large sign or false detection must not turn a visible screen-level
        // movement into "jitter". Cap at 0.5% of the video's short side, converted back
        // into OCR coordinates before any ASS position rounding.
        var tolerance = Math.Min(videoWidth, videoHeight) * 0.005 / scale;
        foreach (var observation in positions)
        {
            var box = observation.Region.BoundingBox;
            var points = new[] { box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight };
            if (points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            {
                return null;
            }

            var width = points.Max(point => point.X) - points.Min(point => point.X);
            var height = points.Max(point => point.Y) - points.Min(point => point.Y);
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            // Work in OCR-image coordinates, so the decision is unchanged by crop
            // offsets, export scaling or video resolution. The smaller box dimension
            // also bounds the tolerance for vertical signs. Use the smallest observed
            // size: a transient oversized detection must not permit a larger movement.
            tolerance = Math.Min(tolerance, Math.Min(width, height) * 0.1);
            minX = Math.Min(minX, box.Center.X);
            maxX = Math.Max(maxX, box.Center.X);
            minY = Math.Min(minY, box.Center.Y);
            maxY = Math.Max(maxY, box.Center.Y);
        }

        // Bound the complete excursion, not the distance to the previous observation.
        // Otherwise a slowly moving sign would accumulate an arbitrarily large drift.
        if (maxX - minX > tolerance || maxY - minY > tolerance)
        {
            return null;
        }

        double WeightedMedian(Func<PositionObservation, double> coordinate)
        {
            var halfDuration = positions.Sum(position => position.DurationMs) / 2;
            var duration = 0d;
            foreach (var position in positions.OrderBy(coordinate))
            {
                duration += position.DurationMs;
                if (duration >= halfDuration)
                {
                    return coordinate(position);
                }
            }

            return coordinate(positions[^1]);
        }

        var medianX = WeightedMedian(position => position.Region.BoundingBox.Center.X);
        var medianY = WeightedMedian(position => position.Region.BoundingBox.Center.Y);
        // Both coordinates come from the same actual observation. Do not synthesize
        // a mean point or borrow a position from another line, region or discarded blip.
        return positions.OrderBy(position =>
                Math.Abs(position.Region.BoundingBox.Center.X - medianX) +
                Math.Abs(position.Region.BoundingBox.Center.Y - medianY))
            .ThenByDescending(position => position.DurationMs)
            .First().Region;
    }

    internal static string MakePositionTag(PaddleOcrTextRegion region,
        double selectionX, double selectionY, double scale, int videoWidth, int videoHeight)
    {
        var x = (int)Math.Round(Math.Clamp(selectionX + region.BoundingBox.Center.X * scale, 0, videoWidth));
        var y = (int)Math.Round(Math.Clamp(selectionY + region.BoundingBox.Center.Y * scale - 15, 0, videoHeight));
        return $@"{{\an5\pos({x},{y})}}";
    }
}
