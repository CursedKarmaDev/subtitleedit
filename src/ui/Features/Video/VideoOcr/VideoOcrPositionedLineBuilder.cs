using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// Builds text continuity independently for each detected region. Changes in a sign or
/// HUD must not reset the minimum-duration clock of an unchanged dialogue subtitle.
/// Position observations remain separate from text runs, so a valid run can retain its
/// short position segments without snapping their coordinates or discarding them.
/// </summary>
internal static class VideoOcrPositionedLineBuilder
{
    private readonly record struct Bounds(double Left, double Top, double Right, double Bottom)
    {
        internal double Width => Right - Left;
        internal double Height => Bottom - Top;
        internal double CenterY => (Top + Bottom) / 2;

        internal bool Overlaps(Bounds other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    private readonly record struct PositionedRegion(PaddleOcrTextRegion Region, Bounds Box, int SourceIndex);

    private sealed class Observation
    {
        internal required VideoOcrFrameGroup Group { get; init; }
        internal required Bounds Box { get; init; }
        internal required string NormalizedText { get; init; }
    }

    private sealed class RegionTrack(int id)
    {
        internal int Id { get; } = id;
        internal List<Observation> Observations { get; } = new();
        internal Observation Last => Observations[^1];
    }

    internal static List<VideoOcrLineBuilder.OcrLine> Build(
        IReadOnlyList<VideoOcrFrameGroup> groups,
        double fps,
        int textSimilarityPercent,
        int maxGapMs,
        int minDurationMs)
    {
        if (!double.IsFinite(fps) || fps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fps));
        }

        var result = new List<VideoOcrLineBuilder.OcrLine>();
        var tracks = new List<RegionTrack>();
        var active = new List<RegionTrack>();
        var fallback = new List<VideoOcrFrameGroup>();

        void FlushFallback()
        {
            if (fallback.Count > 0)
            {
                result.AddRange(VideoOcrLineBuilder.Build(fallback, fps, textSimilarityPercent, maxGapMs, minDurationMs));
                fallback.Clear();
            }
        }

        foreach (var group in groups.OrderBy(p => p.GetStartMs(fps)).ThenBy(p => p.GetEndMs(fps)))
        {
            var observations = group.IsBlank ? new List<Observation>() : CreateObservations(group);
            if (observations.Count == 0)
            {
                if (fallback.Count > 0 && fallback[^1].OffsetMs != group.OffsetMs)
                {
                    FlushFallback();
                }

                fallback.Add(group);
                continue;
            }

            // Text without usable geometry keeps the legacy behavior, without merging
            // across an intervening positioned group or across separately scanned ranges.
            FlushFallback();
            var startMs = group.GetStartMs(fps);
            active.RemoveAll(track => track.Last.Group.OffsetMs != group.OffsetMs ||
                                      startMs - track.Last.Group.GetEndMs(fps) > maxGapMs);

            var candidates = observations.Select(observation => active
                .Where(track => track.Last.Group.GetEndMs(fps) <= startMs &&
                                track.Last.Box.Overlaps(observation.Box))
                .ToList()).ToArray();
            var assigned = new RegionTrack?[observations.Count];
            var used = new HashSet<RegionTrack>();

            bool AssignUnambiguous(bool matchText)
            {
                var options = new Dictionary<int, List<RegionTrack>>();
                var counts = new Dictionary<RegionTrack, int>();
                for (var i = 0; i < observations.Count; i++)
                {
                    if (assigned[i] != null)
                    {
                        continue;
                    }

                    var eligible = candidates[i]
                        .Where(track => !used.Contains(track) &&
                                        (!matchText || track.Last.NormalizedText == observations[i].NormalizedText))
                        .ToList();
                    options.Add(i, eligible);
                    foreach (var track in eligible)
                    {
                        counts.TryGetValue(track, out var count);
                        counts[track] = count + 1;
                    }
                }

                var matched = false;
                foreach (var (index, eligible) in options)
                {
                    if (eligible.Count == 1 && counts[eligible[0]] == 1)
                    {
                        assigned[index] = eligible[0];
                        used.Add(eligible[0]);
                        matched = true;
                    }
                }

                return matched;
            }

            // Never choose an arbitrary nearest box. Geometry must give a one-to-one
            // match; identical normalized text can resolve an otherwise ambiguous match.
            // Unresolved observations start independent tracks and retain their geometry.
            while (AssignUnambiguous(matchText: false) || AssignUnambiguous(matchText: true))
            {
            }

            for (var i = 0; i < observations.Count; i++)
            {
                var track = assigned[i];
                if (track == null)
                {
                    track = new RegionTrack(tracks.Count);
                    tracks.Add(track);
                    active.Add(track);
                }

                track.Observations.Add(observations[i]);
            }
        }

        FlushFallback();
        foreach (var track in tracks)
        {
            var regionGroups = track.Observations.Select(observation => observation.Group).ToList();
            var lines = VideoOcrLineBuilder.Build(regionGroups, fps, textSimilarityPercent, maxGapMs, minDurationMs);
            foreach (var line in lines)
            {
                line.RegionTrackId = track.Id;
                // These are already private, single-region copies. Keep every supporting
                // observation, including short position changes and voted OCR variants.
                // A bridged blip can lie inside the time span without belonging to this
                // text run; borrowing its geometry would move the dialogue to that blip.
                line.RegionGroups = line.ContributingGroups;
                result.Add(line);
            }
        }

        var ordered = result.OrderBy(line => line.StartMs).ThenBy(line => line.EndMs)
            .ThenBy(line => line.RegionTrackId ?? int.MaxValue).ToList();
        return ReconcileCoveredSplitTracks(ordered);
    }


    private sealed record LineShape(VideoOcrLineBuilder.OcrLine Line, string NormalizedText, Bounds Box);

    /// <summary>
    /// A frame can alternate between detecting one complete subtitle box and two
    /// overlapping boxes for its individual words. The tracks are deliberately
    /// independent while building continuity; reconcile them only once a continuous
    /// complete reading proves both fragments are redundant throughout their time span.
    /// No time or coordinate is synthesized and no unrelated region is merged.
    /// </summary>
    internal static List<VideoOcrLineBuilder.OcrLine> ReconcileCoveredSplitTracks(
        IReadOnlyList<VideoOcrLineBuilder.OcrLine> lines)
    {
        if (lines.Count < 3)
        {
            return lines.ToList();
        }

        var shapes = new List<LineShape>();
        foreach (var line in lines)
        {
            if (line.RegionTrackId == null || line.RegionGroups is not { Count: > 0 })
            {
                continue;
            }

            var normalizedText = Normalize(line.Text);
            if (normalizedText.Length > 0 && TryGetObservedMedianBox(line, normalizedText, out var box))
            {
                shapes.Add(new LineShape(line, normalizedText, box));
            }
        }

        var redundant = new HashSet<VideoOcrLineBuilder.OcrLine>();
        foreach (var complete in shapes.OrderByDescending(shape => shape.NormalizedText.Length)
                     .ThenByDescending(shape => shape.Line.EndMs - shape.Line.StartMs))
        {
            if (redundant.Contains(complete.Line) || complete.NormalizedText.Length < 2)
            {
                continue;
            }

            var fragments = shapes.Where(candidate =>
                    !ReferenceEquals(candidate.Line, complete.Line) &&
                    !redundant.Contains(candidate.Line) &&
                    candidate.Line.RegionTrackId != complete.Line.RegionTrackId &&
                    candidate.NormalizedText.Length < complete.NormalizedText.Length &&
                    complete.NormalizedText.Contains(candidate.NormalizedText, StringComparison.Ordinal) &&
                    candidate.Line.StartMs >= complete.Line.StartMs - 0.001 &&
                    candidate.Line.EndMs <= complete.Line.EndMs + 0.001 &&
                    SameCaptionArea(complete.Box, candidate.Box))
                .ToList();

            // Require a pair which spells the *entire* complete caption. A single
            // common word in an independent sign must never be treated as a duplicate.
            for (var i = 0; i < fragments.Count; i++)
            {
                for (var j = i + 1; j < fragments.Count; j++)
                {
                    if (fragments[i].Line.RegionTrackId == fragments[j].Line.RegionTrackId ||
                        !FormsOneCoveredCaption(complete, fragments[i], fragments[j]))
                    {
                        continue;
                    }

                    redundant.Add(fragments[i].Line);
                    redundant.Add(fragments[j].Line);
                    break;
                }

                if (redundant.Contains(fragments[i].Line))
                {
                    break;
                }
            }
        }

        return lines.Where(line => !redundant.Contains(line)).ToList();
    }

    private static bool SameCaptionArea(Bounds complete, Bounds fragment)
    {
        // The child's box can overlap its neighbour due to detector jitter; it
        // must still lie on the same row and inside the complete reading's box.
        var tolerance = Math.Max(4, complete.Height * 0.4);
        return fragment.Left >= complete.Left - tolerance &&
               fragment.Right <= complete.Right + tolerance &&
               Math.Abs(fragment.CenterY - complete.CenterY) <= tolerance &&
               fragment.Height <= complete.Height * 1.6;
    }

    private static bool FormsOneCoveredCaption(LineShape complete, LineShape a, LineShape b)
    {
        var left = a.Box.Left <= b.Box.Left ? a : b;
        var right = ReferenceEquals(left, a) ? b : a;
        if (!string.Equals(left.NormalizedText + right.NormalizedText,
                complete.NormalizedText, StringComparison.Ordinal))
        {
            return false;
        }

        // Two sequential, genuinely different captions must not disappear merely
        // because their text happens to concatenate to a nearby longer reading.
        var overlap = Math.Min(a.Line.EndMs, b.Line.EndMs) -
                      Math.Max(a.Line.StartMs, b.Line.StartMs);
        var shorterDuration = Math.Min(a.Line.EndMs - a.Line.StartMs,
                                       b.Line.EndMs - b.Line.StartMs);
        if (shorterDuration <= 0 || overlap < shorterDuration * 0.7)
        {
            return false;
        }

        var gap = right.Box.Left - left.Box.Right;
        if (gap > Math.Max(4, complete.Box.Height * 0.75) ||
            gap < -Math.Min(left.Box.Width, right.Box.Width) * 0.75)
        {
            return false;
        }

        // The pair must span approximately the whole caption, not two small HUD
        // labels which share a word and happen to sit somewhere inside a big box.
        var pairLeft = Math.Min(left.Box.Left, right.Box.Left);
        var pairRight = Math.Max(left.Box.Right, right.Box.Right);
        var edgeTolerance = Math.Max(6, complete.Box.Height * 0.6);
        return pairRight - pairLeft >= complete.Box.Width * 0.75 &&
               Math.Abs(pairLeft - complete.Box.Left) <= edgeTolerance &&
               Math.Abs(pairRight - complete.Box.Right) <= edgeTolerance;
    }

    private static bool TryGetObservedMedianBox(
        VideoOcrLineBuilder.OcrLine line, string normalizedText, out Bounds box)
    {
        box = default;
        var observed = new List<Bounds>();
        foreach (var group in line.RegionGroups ?? Array.Empty<VideoOcrFrameGroup>())
        {
            if (group.OcrRegions is not { Count: 1 } regions ||
                Normalize(regions[0].Text ?? string.Empty) != normalizedText)
            {
                continue;
            }

            if (TryGetBounds(regions[0].BoundingBox, out var bounds))
            {
                observed.Add(bounds);
            }
        }

        if (observed.Count == 0)
        {
            return false;
        }

        // Use actual complete-text observations, not the union of transient or
        // partial OCR boxes; a wrong distant box cannot expand the eligible area.
        static double Median(IReadOnlyList<Bounds> values, Func<Bounds, double> selector)
        {
            var sorted = values.Select(selector).OrderBy(value => value).ToArray();
            var middle = sorted.Length / 2;
            return sorted.Length % 2 == 0
                ? (sorted[middle - 1] + sorted[middle]) / 2
                : sorted[middle];
        }

        box = new Bounds(Median(observed, b => b.Left), Median(observed, b => b.Top),
                         Median(observed, b => b.Right), Median(observed, b => b.Bottom));
        return box.Width > 0 && box.Height > 0;
    }

    private static List<Observation> CreateObservations(VideoOcrFrameGroup source)
    {
        var observations = new List<Observation>();
        if (source.OcrRegions == null)
        {
            return observations;
        }

        foreach (var positioned in JoinAdjacentRegions(source))
        {
            var region = positioned.Region;
            var text = region.Text;
            var group = new VideoOcrFrameGroup
            {
                StartFrame = source.StartFrame,
                EndFrame = source.EndFrame,
                OffsetMs = source.OffsetMs,
                RepresentativeFileName = source.RepresentativeFileName,
                Text = text,
                Confidence = double.IsFinite(region.Confidence) && region.Confidence > 0 ? region.Confidence : 1.0,
                OcrRegions = new[] { region },
                OcrCenterX = region.BoundingBox.Center.X,
                OcrCenterY = region.BoundingBox.Center.Y,
                StartsNewTextRegion = source.StartsNewTextRegion,
            };
            observations.Add(new Observation { Group = group, Box = positioned.Box, NormalizedText = Normalize(text) });
        }

        return observations;
    }

    private static List<PositionedRegion> JoinAdjacentRegions(VideoOcrFrameGroup source)
    {
        var regions = new List<PositionedRegion>();
        for (var i = 0; i < source.OcrRegions!.Count; i++)
        {
            var region = source.OcrRegions[i];
            var text = VideoOcrLineBuilder.CleanOcrResult(region.Text);
            if (text.Length > 0 && TryGetBounds(region.BoundingBox, out var bounds))
            {
                regions.Add(new PositionedRegion(new PaddleOcrTextRegion
                {
                    Text = text,
                    Confidence = region.Confidence,
                    BoundingBox = region.BoundingBox,
                }, bounds, i));
            }
        }

        // A detector can split one physical line into several boxes (for example
        // "我" and "一早就被盯上了"). Join only close horizontal neighbours before
        // establishing continuity; distant signs and separate rows keep their tracks.
        var clusters = new List<List<PositionedRegion>>();
        foreach (var region in regions.OrderBy(p => p.Box.Left).ThenBy(p => p.Box.Top))
        {
            var adjacent = clusters.Where(cluster => CanAppend(cluster, region)).Take(2).ToList();
            if (adjacent.Count == 1)
            {
                adjacent[0].Add(region);
            }
            else
            {
                // Ambiguous neighbours must not choose an arbitrary physical line.
                clusters.Add(new List<PositionedRegion> { region });
            }
        }

        var result = new List<PositionedRegion>();
        foreach (var cluster in clusters.OrderBy(p => p.Min(region => region.SourceIndex)))
        {
            if (cluster.Count == 1)
            {
                result.Add(cluster[0]);
                continue;
            }

            var members = cluster.Select(p => p.Region).ToList();
            var text = PaddleOcrTextLayout.BuildText(members, 0, false, out var confidence);
            var reversed = PaddleOcrTextLayout.BuildText(members, 0, true, out _);
            // The engine already selected the language's reading direction. Reuse its
            // order when present, without importing any text outside these boxes.
            var sourceText = source.Text ?? string.Empty;
            if (sourceText.Contains(reversed, StringComparison.Ordinal) &&
                !sourceText.Contains(text, StringComparison.Ordinal))
            {
                text = reversed;
            }

            var box = new Bounds(cluster.Min(p => p.Box.Left), cluster.Min(p => p.Box.Top),
                cluster.Max(p => p.Box.Right), cluster.Max(p => p.Box.Bottom));
            result.Add(new PositionedRegion(new PaddleOcrTextRegion
            {
                Text = text,
                Confidence = confidence,
                BoundingBox = new PaddleOcrBoundingBox(
                    new PaddleOcrPoint(box.Left, box.Top), new PaddleOcrPoint(box.Right, box.Top),
                    new PaddleOcrPoint(box.Right, box.Bottom), new PaddleOcrPoint(box.Left, box.Bottom)),
            }, box, cluster.Min(p => p.SourceIndex)));
        }

        return result;
    }

    private static bool CanAppend(IReadOnlyList<PositionedRegion> cluster, PositionedRegion next)
    {
        static bool IsHorizontal(PositionedRegion region) =>
            double.IsFinite(region.Box.Width) && double.IsFinite(region.Box.Height) &&
            double.IsFinite(region.Box.CenterY) &&
            region.Box.Width >= region.Box.Height * 0.75 &&
            !region.Region.Text.Contains('\n') && double.IsFinite(region.Region.Confidence);

        if (!IsHorizontal(next) || !IsHorizontal(cluster[0]))
        {
            return false;
        }

        // Measure the whole cluster against its smallest box. Pairwise tolerances
        // would otherwise let a staircase of boxes drift into another text row.
        var height = Math.Min(next.Box.Height, cluster.Min(p => p.Box.Height));
        var tallest = Math.Max(next.Box.Height, cluster.Max(p => p.Box.Height));
        var minCenterY = Math.Min(next.Box.CenterY, cluster.Min(p => p.Box.CenterY));
        var maxCenterY = Math.Max(next.Box.CenterY, cluster.Max(p => p.Box.CenterY));
        var gap = next.Box.Left - cluster[^1].Box.Right;
        return tallest <= height * 2 && maxCenterY - minCenterY <= height * 0.35 &&
               gap >= -height * 0.1 && gap <= height * 0.75;
    }

    private static bool TryGetBounds(PaddleOcrBoundingBox box, out Bounds bounds)
    {
        var xs = new[] { box.TopLeft.X, box.TopRight.X, box.BottomLeft.X, box.BottomRight.X };
        var ys = new[] { box.TopLeft.Y, box.TopRight.Y, box.BottomLeft.Y, box.BottomRight.Y };
        bounds = default;
        if (xs.Any(value => !double.IsFinite(value)) || ys.Any(value => !double.IsFinite(value)))
        {
            return false;
        }

        bounds = new Bounds(xs.Min(), ys.Min(), xs.Max(), ys.Max());
        return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    private static string Normalize(string text)
    {
        var normalized = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character))
            {
                normalized.Append(char.ToLowerInvariant(character));
            }
        }

        return normalized.ToString();
    }
}
