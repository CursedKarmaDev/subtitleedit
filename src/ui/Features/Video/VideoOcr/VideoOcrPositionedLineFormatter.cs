using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// Projects a valid continuous region line onto its original position segments. The
/// minimum text duration has already been checked; a short movement segment is not a
/// short subtitle and must not be discarded or snapped to a different position.
/// </summary>
internal static class VideoOcrPositionedLineFormatter
{
    internal readonly record struct Part(string Text, string Tag, double StartMs, double EndMs);

    internal static List<Part> Project(VideoOcrLineBuilder.OcrLine line, double framesPerSecond,
        double selectionX, double selectionY, double scale, int videoWidth, int videoHeight)
    {
        var result = new List<Part>();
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

            var tag = MakePositionTag(group.OcrRegions![0], selectionX, selectionY, scale, videoWidth, videoHeight);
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

        return result;
    }

    internal static string MakePositionTag(PaddleOcrTextRegion region,
        double selectionX, double selectionY, double scale, int videoWidth, int videoHeight)
    {
        var x = (int)Math.Round(Math.Clamp(selectionX + region.BoundingBox.Center.X * scale, 0, videoWidth));
        var y = (int)Math.Round(Math.Clamp(selectionY + region.BoundingBox.Center.Y * scale - 15, 0, videoHeight));
        return $@"{{\an5\pos({x},{y})}}";
    }
}
