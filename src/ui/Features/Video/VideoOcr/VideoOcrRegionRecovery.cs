using Nikse.SubtitleEdit.UiLogic.Ocr.Paddle;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// Looks outside the boxes recognized in a representative frame. Nearby groups supply
/// geometry only; a new OCR read must supply the text and its real polygon. Discovery is
/// bounded per coarse group and is separate from verifying the boxes already known.
/// </summary>
internal static class VideoOcrRegionRecovery
{
    internal const int MaximumDiscoveryReadsPerInitialGroup = 2;
    private const int NeighborCount = 2;
    private const int MaximumHints = 8;

    private sealed record Hint(SKRect Bounds, string SourceFile);
    private sealed record Candidate(VideoOcrFrameGroup Group, int Frame, int Length, bool MatchesNeighbor);
    private sealed record Probe(VideoOcrFrameGroup Group, int Frame, VideoOcrFrameGroup Read);
    private sealed record Observation(PaddleOcrTextRegion Region, string SourceFile, int Start, int End);
    private sealed record Plan(VideoOcrFrameGroup Group, List<VideoOcrFrameGroup> Parts, List<Observation> Observations);

    internal static async Task<bool> RecoverAsync(
        IReadOnlyList<List<VideoOcrFrameGroup>> ranges,
        IReadOnlyList<List<VideoOcrFrameGroup>> initialRanges,
        IReadOnlyDictionary<string, VideoOcrFrameGroup> reads,
        int brightnessMinimum,
        int imageSimilarityPercent,
        Func<List<VideoOcrFrameGroup>, CancellationToken, Task> ocr,
        CancellationToken cancellationToken,
        int minNewRegionConfidencePercent = 75)
    {
        var probes = await Task.Run(() => FindProbes(ranges, initialRanges, reads,
            brightnessMinimum, imageSimilarityPercent, cancellationToken), cancellationToken);
        if (probes.Count == 0)
        {
            return false;
        }

        // One engine batch for discovery, never one engine invocation per video frame.
        await ocr(probes.Select(probe => probe.Read).ToList(), cancellationToken);
        var plans = await Task.Run(() => probes.GroupBy(probe => probe.Group)
            .Select(group => MakePlan(group.Key, group.ToList(), reads, brightnessMinimum,
                imageSimilarityPercent, minNewRegionConfidencePercent, cancellationToken))
            .Where(plan => plan != null).Select(plan => plan!).ToList(), cancellationToken);
        if (plans.Count == 0)
        {
            return false;
        }

        // A newly exposed interval may contain neither the old representative nor a
        // probe. Its own representative must be read; never move another frame's result
        // into that interval merely to save an OCR call.
        var children = plans.SelectMany(plan => plan.Parts).ToList();
        var unread = children.Where(part => !reads.ContainsKey(Key(part.RepresentativeFileName)))
            .Select(part => new VideoOcrFrameGroup
            {
                StartFrame = part.StartFrame,
                EndFrame = part.EndFrame,
                OffsetMs = part.OffsetMs,
                RepresentativeFileName = part.RepresentativeFileName,
            }).ToList();
        if (unread.Count > 0)
        {
            await ocr(unread, cancellationToken);
        }
        await Task.Run(() =>
        {
            foreach (var plan in plans)
            {
                foreach (var part in plan.Parts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CopyRead(reads[Key(part.RepresentativeFileName)], part);
                    if (part.RepresentativeFileName != plan.Group.RepresentativeFileName)
                    {
                        FilterNewRead(part, minNewRegionConfidencePercent);
                    }
                    AddConfirmedObservations(part, plan.Observations, brightnessMinimum, imageSimilarityPercent);
                }
            }
        }, cancellationToken);

        var replacements = plans.ToDictionary(plan => plan.Group, plan => plan.Parts);
        foreach (var range in ranges)
        {
            var updated = range.SelectMany(group => replacements.TryGetValue(group, out var parts)
                ? parts : new List<VideoOcrFrameGroup> { group }).ToList();
            range.Clear();
            range.AddRange(updated);
        }

        return true;
    }

    private static List<Probe> FindProbes(
        IReadOnlyList<List<VideoOcrFrameGroup>> ranges,
        IReadOnlyList<List<VideoOcrFrameGroup>> initialRanges,
        IReadOnlyDictionary<string, VideoOcrFrameGroup> reads,
        int brightnessMinimum, int similarity, CancellationToken cancellationToken)
    {
        var result = new List<Probe>();
        var reserved = new HashSet<string>(reads.Keys, StringComparer.Ordinal);
        for (var rangeIndex = 0; rangeIndex < ranges.Count; rangeIndex++)
        {
            var range = ranges[rangeIndex];
            var childIndex = 0;
            foreach (var original in initialRanges[rangeIndex])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidates = new List<Candidate>();
                while (childIndex < range.Count && range[childIndex].StartFrame <= original.EndFrame)
                {
                    var group = range[childIndex];
                    var hints = FindHints(range, childIndex);
                    if (hints.Count > 0 && group.EndFrame > group.StartFrame)
                    {
                        candidates.AddRange(FindCandidates(group, hints, reserved, brightnessMinimum, similarity, cancellationToken));
                    }
                    childIndex++;
                }

                var count = 0;
                // A continuing neighboring box is stronger evidence than arbitrary
                // bright scenery. Longer stable runs then provide clearer OCR inputs.
                foreach (var candidate in candidates.OrderByDescending(candidate => candidate.MatchesNeighbor)
                             .ThenByDescending(candidate => candidate.Length))
                {
                    var file = candidate.Group.GetSiblingFrameFileName(candidate.Frame);
                    if (!reserved.Add(Key(file)))
                    {
                        continue;
                    }
                    result.Add(new Probe(candidate.Group, candidate.Frame, new VideoOcrFrameGroup
                    {
                        StartFrame = candidate.Frame,
                        EndFrame = candidate.Frame,
                        OffsetMs = candidate.Group.OffsetMs,
                        RepresentativeFileName = file,
                    }));
                    if (++count == MaximumDiscoveryReadsPerInitialGroup)
                    {
                        break;
                    }
                }
            }
        }
        return result;
    }

    private static List<Hint> FindHints(List<VideoOcrFrameGroup> range, int index)
    {
        var covered = BoundsOf(range[index].OcrRegions);
        var hints = new List<Hint>();
        // The range boundary is intentional: identical frame numbers or coordinates in
        // another selected time range are not evidence about this part of the video.
        for (var distance = 1; distance <= NeighborCount; distance++)
        {
            foreach (var neighbor in new[] { index - distance, index + distance })
            {
                if (neighbor < 0 || neighbor >= range.Count)
                {
                    continue;
                }
                foreach (var bounds in BoundsOf(range[neighbor].OcrRegions))
                {
                    if (CoveredFraction(bounds, covered) >= 0.85 ||
                        hints.Any(hint => CoveredFraction(bounds, new[] { hint.Bounds }) >= 0.85))
                    {
                        continue;
                    }
                    hints.Add(new Hint(bounds, range[neighbor].RepresentativeFileName));
                    if (hints.Count == MaximumHints)
                    {
                        return hints;
                    }
                }
            }
        }
        return hints;
    }

    private static List<Candidate> FindCandidates(VideoOcrFrameGroup group, List<Hint> hints,
        HashSet<string> alreadyRead, int brightnessMinimum, int similarity, CancellationToken cancellationToken)
    {
        var covered = BoundsOf(group.OcrRegions);
        var neighborMasks = hints.Select(hint => ResidualMasks(hint.SourceFile, [hint], covered, brightnessMinimum)[0]).ToArray();
        var reference = new byte[]?[hints.Count];
        var previous = new byte[]?[hints.Count];
        var starts = new int[hints.Count];
        var ends = new int[hints.Count];
        var matches = new bool[hints.Count];
        var result = new List<Candidate>();

        void CloseRun(int hintIndex)
        {
            if (reference[hintIndex] == null)
            {
                return;
            }
            var middle = starts[hintIndex] + (ends[hintIndex] - starts[hintIndex]) / 2;
            for (var distance = 0; distance <= 2 * Math.Max(middle - starts[hintIndex], ends[hintIndex] - middle); distance++)
            {
                var frame = distance % 2 == 0 ? middle + distance / 2 : middle - (distance + 1) / 2;
                if (frame >= starts[hintIndex] && frame <= ends[hintIndex] &&
                    !alreadyRead.Contains(Key(group.GetSiblingFrameFileName(frame))))
                {
                    result.Add(new Candidate(group, frame, ends[hintIndex] - starts[hintIndex] + 1, matches[hintIndex]));
                    break;
                }
            }
            reference[hintIndex] = previous[hintIndex] = null;
        }

        for (var frame = group.StartFrame; frame <= group.EndFrame; frame++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var masks = ResidualMasks(group.GetSiblingFrameFileName(frame), hints, covered, brightnessMinimum);
            for (var hintIndex = 0; hintIndex < hints.Count; hintIndex++)
            {
                var mask = masks[hintIndex];
                if (mask == null)
                {
                    CloseRun(hintIndex);
                    continue;
                }
                if (reference[hintIndex] != null &&
                    (VideoOcrFrameGrouper.GetMaskSimilarityPercent(reference[hintIndex]!, mask) < similarity ||
                     VideoOcrFrameGrouper.GetMaskSimilarityPercent(previous[hintIndex]!, mask) < similarity))
                {
                    CloseRun(hintIndex);
                }
                if (reference[hintIndex] == null)
                {
                    reference[hintIndex] = mask;
                    starts[hintIndex] = frame;
                    matches[hintIndex] = neighborMasks[hintIndex] is { } neighbor &&
                        VideoOcrFrameGrouper.GetMaskSimilarityPercent(neighbor, mask) >= similarity;
                }
                previous[hintIndex] = mask;
                ends[hintIndex] = frame;
            }
        }
        for (var hintIndex = 0; hintIndex < hints.Count; hintIndex++)
        {
            CloseRun(hintIndex);
        }
        return result;
    }

    private static Plan? MakePlan(VideoOcrFrameGroup group, List<Probe> probes,
        IReadOnlyDictionary<string, VideoOcrFrameGroup> reads, int brightnessMinimum,
        int similarity, int minimumConfidence, CancellationToken cancellationToken)
    {
        var covered = BoundsOf(group.OcrRegions);
        var recovered = new List<Observation>();
        foreach (var probe in probes)
        {
            foreach (var region in probe.Read.OcrRegions ?? Array.Empty<PaddleOcrTextRegion>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(region.Text) || !MeetsConfidence(region.Confidence, minimumConfidence) ||
                    !TryBounds(region, out var bounds) ||
                    CoveredFraction(bounds, covered) >= 0.5)
                {
                    continue;
                }
                var run = FindObservedRun(group, probe, region, brightnessMinimum, similarity, cancellationToken);
                if (run != null)
                {
                    recovered.Add(run);
                }
            }
        }
        if (recovered.Count == 0)
        {
            return null;
        }

        var boundaries = recovered.SelectMany(observation => new[] { observation.Start, observation.End + 1 })
            .Append(group.StartFrame).Append(group.EndFrame + 1).Distinct().Order().ToList();
        var parts = new List<VideoOcrFrameGroup>();
        for (var i = 0; i < boundaries.Count - 1; i++)
        {
            var start = boundaries[i];
            var end = boundaries[i + 1] - 1;
            var middle = start + (end - start) / 2;
            var originalFrame = FrameIndex(group.RepresentativeFileName);
            var file = originalFrame >= start && originalFrame <= end && reads.ContainsKey(Key(group.RepresentativeFileName))
                ? group.RepresentativeFileName
                : probes.Where(probe => probe.Frame >= start && probe.Frame <= end)
                    .OrderBy(probe => Math.Abs(probe.Frame - middle)).FirstOrDefault()?.Read.RepresentativeFileName
                  ?? group.GetSiblingFrameFileName(middle);
            parts.Add(new VideoOcrFrameGroup
            {
                StartFrame = start,
                EndFrame = end,
                OffsetMs = group.OffsetMs,
                RepresentativeFileName = file,
                StartsNewTextRegion = start == group.StartFrame ? group.StartsNewTextRegion : true,
            });
        }

        // Known boxes retain their real original observations. If another read misses a
        // sign, it is carried only after comparing that sign at the child's own frame.
        var observations = (group.OcrRegions ?? Array.Empty<PaddleOcrTextRegion>())
            .Select(region => new Observation(region, group.RepresentativeFileName, group.StartFrame, group.EndFrame))
            .Concat(recovered).ToList();
        return new Plan(group, parts, observations);
    }

    private static Observation? FindObservedRun(VideoOcrFrameGroup group, Probe probe, PaddleOcrTextRegion region,
        int brightnessMinimum, int similarity, CancellationToken cancellationToken)
    {
        var reference = VideoOcrRegionGrouper.CreateMasks(probe.Read.RepresentativeFileName, [region], brightnessMinimum);
        if (reference == null || !HasSignal(reference[0], brightnessMinimum > 0 ? 1 : 0))
        {
            return null;
        }
        var start = probe.Frame;
        var end = probe.Frame;
        foreach (var direction in new[] { -1, 1 })
        {
            var previous = reference;
            for (var frame = probe.Frame + direction; frame >= group.StartFrame && frame <= group.EndFrame; frame += direction)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mask = VideoOcrRegionGrouper.CreateMasks(group.GetSiblingFrameFileName(frame), [region], brightnessMinimum);
                if (mask != null && (VideoOcrRegionGrouper.GetSimilarityPercent(reference, mask, brightnessMinimum) < similarity ||
                                     VideoOcrRegionGrouper.GetSimilarityPercent(previous, mask, brightnessMinimum) < similarity))
                {
                    break;
                }
                previous = mask ?? previous;
                if (direction < 0)
                {
                    start = frame;
                }
                else
                {
                    end = frame;
                }
            }
        }
        return new Observation(region, probe.Read.RepresentativeFileName, start, end);
    }

    private static void AddConfirmedObservations(VideoOcrFrameGroup part, List<Observation> observations,
        int brightnessMinimum, int similarity)
    {
        var regions = part.OcrRegions?.ToList() ?? new List<PaddleOcrTextRegion>();
        var added = new List<string>();
        var frame = FrameIndex(part.RepresentativeFileName);
        foreach (var observation in observations)
        {
            if (frame < observation.Start || frame > observation.End ||
                !TryBounds(observation.Region, out var bounds) || regions.Any(region => SameRegion(region, observation.Region)))
            {
                continue;
            }
            var source = VideoOcrRegionGrouper.CreateMasks(observation.SourceFile, [observation.Region], brightnessMinimum);
            var target = VideoOcrRegionGrouper.CreateMasks(part.RepresentativeFileName, [observation.Region], brightnessMinimum);
            if (source == null || target == null || !HasSignal(source[0], brightnessMinimum > 0 ? 1 : 0) ||
                VideoOcrRegionGrouper.GetSimilarityPercent(source, target, brightnessMinimum) < similarity)
            {
                continue;
            }
            regions.Add(observation.Region);
            added.Add(observation.Region.Text);
        }
        if (added.Count == 0)
        {
            return;
        }
        part.OcrRegions = regions;
        // Preserve the engine's existing text, including text with no usable polygon.
        // Positioned output uses each actual region separately.
        part.Text = string.Join(Environment.NewLine, new[] { part.Text }.Concat(added).Where(text => !string.IsNullOrWhiteSpace(text)));
        part.Confidence = regions.Average(region => region.Confidence <= 0 ? 1.0 : region.Confidence);
        part.OcrCenterX = regions.Average(region => region.BoundingBox.Center.X);
        part.OcrCenterY = regions.Average(region => region.BoundingBox.Center.Y);
    }

    internal static void CopyRead(VideoOcrFrameGroup source, VideoOcrFrameGroup target)
    {
        target.Text = source.Text;
        target.Confidence = source.Confidence;
        target.OcrRegions = source.OcrRegions;
        target.OcrCenterX = source.OcrCenterX;
        target.OcrCenterY = source.OcrCenterY;
        target.IsBlank = source.IsBlank;
    }

    internal static void PreserveKnownRegions(VideoOcrFrameGroup part, VideoOcrFrameGroup original,
        int brightnessMinimum, int similarity, int minimumConfidence)
    {
        FilterNewRead(part, minimumConfidence);
        var observations = (original.OcrRegions ?? Array.Empty<PaddleOcrTextRegion>())
            .Select(region => new Observation(region, original.RepresentativeFileName, original.StartFrame, original.EndFrame)).ToList();
        AddConfirmedObservations(part, observations, brightnessMinimum, similarity);
    }

    private static bool MeetsConfidence(double confidence, int minimum) =>
        double.IsFinite(confidence) && (confidence <= 0 || confidence * 100 >= minimum);

    private static void FilterNewRead(VideoOcrFrameGroup group, int minimumConfidence)
    {
        // The engine's all-low-confidence fallback is appropriate for the original
        // scan, but cannot establish a newly discovered region. Apply this to fresh
        // child reads too, leaving the cached raw OCR result untouched for diagnostics.
        // Original observations are restored below only with matching pixel evidence.
        if (group.OcrRegions is { Count: > 0 } regions)
        {
            var kept = regions.Where(region => MeetsConfidence(region.Confidence, minimumConfidence)).ToList();
            if (kept.Count == regions.Count)
            {
                return;
            }
            group.OcrRegions = kept;
            group.Text = PaddleOcrTextLayout.BuildText(kept, 0, IsRightToLeftOrder(group.Text, kept), out var confidence);
            group.Confidence = confidence;
            group.OcrCenterX = kept.Count > 0 ? kept.Average(region => region.BoundingBox.Center.X) : null;
            group.OcrCenterY = kept.Count > 0 ? kept.Average(region => region.BoundingBox.Center.Y) : null;
        }
        else if (!MeetsConfidence(group.Confidence, minimumConfidence))
        {
            group.Text = string.Empty;
        }
    }

    private static bool IsRightToLeftOrder(string text, IReadOnlyList<PaddleOcrTextRegion> regions)
    {
        // Reuse the engine's existing reading order when removing rejected boxes.
        foreach (var line in PaddleOcrTextLayout.MakeLines(regions, false).Where(line => line.Count > 1))
        {
            var left = text.IndexOf(line[0].Text, StringComparison.Ordinal);
            var right = text.IndexOf(line[^1].Text, StringComparison.Ordinal);
            if (left >= 0 && right >= 0 && left != right)
            {
                return left > right;
            }
        }
        return false;
    }

    private static bool SameRegion(PaddleOcrTextRegion existing, PaddleOcrTextRegion observation)
    {
        if (!TryBounds(existing, out var existingBounds) || !TryBounds(observation, out var bounds) ||
            CoveredFraction(bounds, new[] { existingBounds }) < 0.5)
        {
            return false;
        }
        // A newly detected large box must not suppress a smaller known sign merely by
        // enclosing it. Reciprocal overlap identifies the same ROI; a combined OCR box
        // that already contains the known text also needs no duplicate observation.
        return CoveredFraction(existingBounds, new[] { bounds }) >= 0.5 ||
               (!string.IsNullOrEmpty(observation.Text) && existing.Text.Contains(observation.Text, StringComparison.Ordinal));
    }

    private static byte[]?[] ResidualMasks(string file, IReadOnlyList<Hint> hints, List<SKRect> covered, int brightnessMinimum)
    {
        var result = new byte[]?[hints.Count];
        try
        {
            using var bitmap = SKBitmap.Decode(file);
            if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0)
            {
                return result;
            }
            ReadOnlySpan<byte> pixels = VideoOcrFrameGrouper.GetPixelBytes(bitmap, out var red, out var blue, out _);
            for (var i = 0; i < hints.Count; i++)
            {
                var bounds = hints[i].Bounds;
                var left = (int)Math.Clamp(Math.Floor(bounds.Left) - 2, 0, bitmap.Width);
                var top = (int)Math.Clamp(Math.Floor(bounds.Top) - 2, 0, bitmap.Height);
                var right = (int)Math.Clamp(Math.Ceiling(bounds.Right) + 2, 0, bitmap.Width);
                var bottom = (int)Math.Clamp(Math.Ceiling(bounds.Bottom) + 2, 0, bitmap.Height);
                if (right <= left || bottom <= top)
                {
                    continue;
                }
                // Discovery needs stroke structure, not a second full-resolution copy
                // of every large scene box. Confirmation below always uses native pixels.
                var step = Math.Max(1, (int)Math.Ceiling(Math.Max(right - left, bottom - top) / 256.0));
                var width = (right - left + step - 1) / step;
                var height = (bottom - top + step - 1) / step;
                var mask = new byte[width * height];
                var eligible = 0;
                var bright = 0;
                var grayscaleIndexes = brightnessMinimum <= 0 ? new List<int>() : null;
                var minimum = 255;
                var maximum = 0;
                for (var y = top; y < bottom; y += step)
                {
                    for (var x = left; x < right; x += step)
                    {
                        var isCovered = false;
                        foreach (var box in covered)
                        {
                            if (x >= box.Left - 2 && x < box.Right + 2 && y >= box.Top - 2 && y < box.Bottom + 2)
                            {
                                isCovered = true;
                                break;
                            }
                        }
                        if (isCovered)
                        {
                            continue;
                        }
                        eligible++;
                        var offset = (y * bitmap.Width + x) * 4;
                        var luma = (pixels[offset + red] * 299 + pixels[offset + 1] * 587 + pixels[offset + blue] * 114) / 1000;
                        var maskIndex = ((y - top) / step) * width + (x - left) / step;
                        if (grayscaleIndexes != null)
                        {
                            mask[maskIndex] = (byte)luma;
                            grayscaleIndexes.Add(maskIndex);
                            minimum = Math.Min(minimum, luma);
                            maximum = Math.Max(maximum, luma);
                        }
                        else if (luma >= brightnessMinimum)
                        {
                            mask[maskIndex] = 255;
                            bright++;
                        }
                    }
                }
                if (grayscaleIndexes != null && maximum > minimum)
                {
                    // Brightness filtering is disabled: keep dark/colored text eligible
                    // too. Local contrast selects a probe; native grayscale confirms it.
                    var threshold = minimum + (maximum - minimum + 1) / 2;
                    foreach (var index in grayscaleIndexes)
                    {
                        mask[index] = mask[index] >= threshold ? (byte)255 : (byte)0;
                        if (mask[index] != 0)
                        {
                            bright++;
                        }
                    }
                }
                // Uniform scenery is not a glyph candidate. The mask only chooses an
                // OCR probe; it can never itself authorize adding neighboring text.
                if (eligible >= 16 && bright >= Math.Max(4, eligible / 200) && eligible - bright >= Math.Max(4, eligible / 200))
                {
                    result[i] = mask;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (ArgumentException)
        {
        }
        return result;
    }

    private static bool HasSignal(byte[] mask, int threshold)
    {
        if (threshold == 0)
        {
            var minimum = mask.Min();
            var maximum = mask.Max();
            if (minimum == maximum)
            {
                return false;
            }
            threshold = minimum + (maximum - minimum + 1) / 2;
        }
        var bright = mask.Count(value => value >= threshold);
        return bright >= 4 && mask.Length - bright >= 4;
    }

    private static List<SKRect> BoundsOf(IReadOnlyList<PaddleOcrTextRegion>? regions) =>
        (regions ?? Array.Empty<PaddleOcrTextRegion>()).Select(region => TryBounds(region, out var bounds) ? bounds : SKRect.Empty)
        .Where(bounds => !bounds.IsEmpty).ToList();

    private static bool TryBounds(PaddleOcrTextRegion region, out SKRect bounds)
    {
        var box = region.BoundingBox;
        var xs = new[] { box.TopLeft.X, box.TopRight.X, box.BottomLeft.X, box.BottomRight.X };
        var ys = new[] { box.TopLeft.Y, box.TopRight.Y, box.BottomLeft.Y, box.BottomRight.Y };
        bounds = SKRect.Empty;
        if (xs.Any(value => !double.IsFinite(value)) || ys.Any(value => !double.IsFinite(value)) || box.Width <= 0 || box.Height <= 0)
        {
            return false;
        }
        bounds = new SKRect((float)xs.Min(), (float)ys.Min(), (float)xs.Max(), (float)ys.Max());
        return !bounds.IsEmpty && float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height);
    }

    private static double CoveredFraction(SKRect bounds, IReadOnlyList<SKRect> covered)
    {
        var intersections = covered.Select(box => SKRect.Intersect(bounds, box)).Where(box => !box.IsEmpty).ToList();
        var xs = intersections.SelectMany(box => new[] { box.Left, box.Right }).Distinct().Order().ToArray();
        double area = 0;
        for (var i = 0; i < xs.Length - 1; i++)
        {
            var intervals = intersections.Where(box => box.Left <= xs[i] && box.Right >= xs[i + 1]).OrderBy(box => box.Top);
            var end = float.NegativeInfinity;
            foreach (var interval in intervals)
            {
                area += (xs[i + 1] - xs[i]) * Math.Max(0, interval.Bottom - Math.Max(interval.Top, end));
                end = Math.Max(end, interval.Bottom);
            }
        }
        return area / (bounds.Width * bounds.Height);
    }

    private static string Key(string file) => Path.GetFullPath(file);
    private static int FrameIndex(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        return name.StartsWith("img", StringComparison.Ordinal) && int.TryParse(name.AsSpan(3), out var frame) ? frame : -1;
    }
}
