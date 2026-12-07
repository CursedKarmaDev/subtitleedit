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

        return result.OrderBy(line => line.StartMs).ThenBy(line => line.EndMs)
            .ThenBy(line => line.RegionTrackId ?? int.MaxValue).ToList();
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
