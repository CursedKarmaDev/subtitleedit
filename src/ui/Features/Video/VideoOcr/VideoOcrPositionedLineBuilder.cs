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
        internal bool Overlaps(Bounds other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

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
                // observation, including short position changes inside a valid text run.
                line.RegionGroups = regionGroups
                    .Where(observation => observation.GetStartMs(fps) >= line.StartMs &&
                                          observation.GetEndMs(fps) <= line.EndMs)
                    .ToList();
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

        foreach (var region in source.OcrRegions)
        {
            var text = VideoOcrLineBuilder.CleanOcrResult(region.Text);
            if (text.Length == 0 || !TryGetBounds(region.BoundingBox, out var bounds))
            {
                continue;
            }

            var copy = new PaddleOcrTextRegion
            {
                Text = text,
                Confidence = region.Confidence,
                BoundingBox = region.BoundingBox,
            };
            var group = new VideoOcrFrameGroup
            {
                StartFrame = source.StartFrame,
                EndFrame = source.EndFrame,
                OffsetMs = source.OffsetMs,
                RepresentativeFileName = source.RepresentativeFileName,
                Text = text,
                Confidence = double.IsFinite(region.Confidence) && region.Confidence > 0 ? region.Confidence : 1.0,
                OcrRegions = new[] { copy },
                OcrCenterX = region.BoundingBox.Center.X,
                OcrCenterY = region.BoundingBox.Center.Y,
                StartsNewTextRegion = source.StartsNewTextRegion,
            };
            observations.Add(new Observation { Group = group, Box = bounds, NormalizedText = Normalize(text) });
        }

        return observations;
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
