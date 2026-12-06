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
/// Verifies coarse groups using the text boxes found by OCR. Bright scenery outside the
/// text cannot hide a change, and each box is compared independently so a large static
/// sign cannot outweigh a changing dialogue line. New segments are read again, then
/// checked with their own boxes until no further split is needed.
/// </summary>
internal static class VideoOcrRegionGrouper
{
    internal static List<PaddleOcrTextRegion> FilterTextRegions(
        IReadOnlyList<PaddleOcrTextRegion>? regions, int minConfidencePercent)
    {
        var valid = regions?
            .Where(region => !string.IsNullOrWhiteSpace(region.Text) &&
                             region.BoundingBox.Width > 0 && region.BoundingBox.Height > 0)
            .ToList() ?? new List<PaddleOcrTextRegion>();
        // Match PaddleOcrTextLayout.BuildText: 0 means unreported confidence, and
        // when no region clears the threshold the recognized text is kept as fallback.
        var confident = valid.Where(region => region.Confidence <= 0 ||
                                              region.Confidence * 100 >= minConfidencePercent).ToList();
        return confident.Count > 0 ? confident : valid;
    }

    internal static async Task RefineAsync(
        IReadOnlyList<List<VideoOcrFrameGroup>> ranges,
        int brightnessMinimum,
        int imageSimilarityPercent,
        Func<List<VideoOcrFrameGroup>, CancellationToken, Task> ocr,
        Action<int, int>? progress,
        CancellationToken cancellationToken,
        int minNewRegionConfidencePercent = 75)
    {
        // Keep the coarse identities: discovery has a fixed budget per original group,
        // even when verification below creates many children.
        var initialRanges = ranges.Select(range => range.ToList()).ToList();
        var reads = new Dictionary<string, VideoOcrFrameGroup>(StringComparer.Ordinal);
        void RememberRead(VideoOcrFrameGroup group)
        {
            var snapshot = new VideoOcrFrameGroup { RepresentativeFileName = group.RepresentativeFileName };
            VideoOcrRegionRecovery.CopyRead(group, snapshot);
            reads[Path.GetFullPath(group.RepresentativeFileName)] = snapshot;
        }
        foreach (var group in ranges.SelectMany(range => range).Where(group => !group.IsBlank))
        {
            RememberRead(group);
        }

        async Task ReadOnce(List<VideoOcrFrameGroup> groups, CancellationToken token)
        {
            var unread = groups.Where(group => !reads.ContainsKey(Path.GetFullPath(group.RepresentativeFileName)))
                .DistinctBy(group => Path.GetFullPath(group.RepresentativeFileName)).ToList();
            if (unread.Count > 0)
            {
                await ocr(unread, token);
                foreach (var group in unread)
                {
                    RememberRead(group);
                }
            }

            foreach (var group in groups)
            {
                VideoOcrRegionRecovery.CopyRead(reads[Path.GetFullPath(group.RepresentativeFileName)], group);
            }
        }

        await RefineKnownRegionsAsync(ranges, brightnessMinimum, imageSimilarityPercent, ReadOnce, progress, cancellationToken);
        if (await VideoOcrRegionRecovery.RecoverAsync(ranges, initialRanges, reads,
                brightnessMinimum, imageSimilarityPercent, ReadOnce, cancellationToken, minNewRegionConfidencePercent))
        {
            // A recovered read can reveal additional boxes of its own. Verify those by
            // the usual splitter, without starting another discovery/budget round.
            await RefineKnownRegionsAsync(ranges, brightnessMinimum, imageSimilarityPercent, ReadOnce, progress,
                cancellationToken, minNewRegionConfidencePercent);
        }
    }

    private static async Task RefineKnownRegionsAsync(
        IReadOnlyList<List<VideoOcrFrameGroup>> ranges,
        int brightnessMinimum,
        int imageSimilarityPercent,
        Func<List<VideoOcrFrameGroup>, CancellationToken, Task> ocr,
        Action<int, int>? progress,
        CancellationToken cancellationToken,
        int? minimumRecoveredConfidence = null)
    {
        var pending = ranges.SelectMany(range => range).ToList();
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var replacements = new Dictionary<VideoOcrFrameGroup, List<VideoOcrFrameGroup>>();
            var needsOcr = new List<VideoOcrFrameGroup>();
            await Task.Run(() =>
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var group = pending[i];
                    var parts = Split(group, brightnessMinimum, imageSimilarityPercent, cancellationToken);
                    if (parts.Count > 1)
                    {
                        replacements.Add(group, parts);
                        // Only the child containing the frame actually read can reuse its
                        // OCR result. The other children may contain entirely different text.
                        needsOcr.AddRange(parts.Where(part => part.RepresentativeFileName != group.RepresentativeFileName));
                    }

                    progress?.Invoke(i + 1, pending.Count);
                }
            }, cancellationToken);

            if (replacements.Count == 0)
            {
                return;
            }

            // Update the actual per-range lists consumed by the line builder and ASS
            // positioning, not a flattened temporary copy of those lists.
            foreach (var range in ranges)
            {
                var updated = new List<VideoOcrFrameGroup>();
                foreach (var group in range)
                {
                    if (replacements.TryGetValue(group, out var parts))
                    {
                        updated.AddRange(parts);
                    }
                    else
                    {
                        updated.Add(group);
                    }
                }

                range.Clear();
                range.AddRange(updated);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Batch new representatives from all ranges: the engine starts once for this
            // round, never once for every video frame. Every split shortens a group, so
            // repeated validation terminates even when text moves to another location.
            if (needsOcr.Count > 0)
            {
                await ocr(needsOcr, cancellationToken);
                if (minimumRecoveredConfidence.HasValue)
                {
                    await Task.Run(() =>
                    {
                        foreach (var (original, parts) in replacements)
                        {
                            foreach (var part in parts.Where(part => part.RepresentativeFileName != original.RepresentativeFileName))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                VideoOcrRegionRecovery.PreserveKnownRegions(part, original, brightnessMinimum,
                                    imageSimilarityPercent, minimumRecoveredConfidence.Value);
                            }
                        }
                    }, cancellationToken);
                }
            }

            pending = needsOcr;
        }
    }

    internal static List<VideoOcrFrameGroup> Split(
        VideoOcrFrameGroup group,
        int brightnessMinimum,
        int imageSimilarityPercent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (group.IsBlank || group.StartFrame >= group.EndFrame || group.OcrRegions is not { Count: > 0 } regions)
        {
            return new List<VideoOcrFrameGroup> { group };
        }

        var parts = new List<VideoOcrFrameGroup>();
        var startFrame = group.StartFrame;
        var readableFiles = new List<string>();
        byte[][]? reference = null;
        byte[][]? previous = null;

        void ClosePart(int endFrame)
        {
            var hasOriginal = readableFiles.Contains(group.RepresentativeFileName);
            parts.Add(new VideoOcrFrameGroup
            {
                StartFrame = startFrame,
                EndFrame = endFrame,
                OffsetMs = group.OffsetMs,
                RepresentativeFileName = hasOriginal
                    ? group.RepresentativeFileName
                    : readableFiles.Count > 0
                        ? readableFiles[readableFiles.Count / 2]
                        : group.GetSiblingFrameFileName(startFrame),
                Text = hasOriginal ? group.Text : string.Empty,
                Confidence = hasOriginal ? group.Confidence : 1.0,
                OcrRegions = hasOriginal ? group.OcrRegions : null,
                OcrCenterX = hasOriginal ? group.OcrCenterX : null,
                OcrCenterY = hasOriginal ? group.OcrCenterY : null,
                StartsNewTextRegion = startFrame == group.StartFrame ? group.StartsNewTextRegion : true,
            });
        }

        for (var index = group.StartFrame; index <= group.EndFrame; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileName = group.GetSiblingFrameFileName(index);
            var masks = CreateMasks(fileName, regions, brightnessMinimum);
            if (masks == null)
            {
                // Missing/unreadable frames provide no evidence of a text transition.
                // Keep their time in the interval rather than shortening the subtitle.
                continue;
            }

            if (reference != null && previous != null &&
                (GetSimilarityPercent(reference, masks, brightnessMinimum) < imageSimilarityPercent ||
                 GetSimilarityPercent(previous, masks, brightnessMinimum) < imageSimilarityPercent))
            {
                ClosePart(index - 1);
                startFrame = index;
                readableFiles.Clear();
                reference = null;
            }

            reference ??= masks;
            previous = masks;
            readableFiles.Add(fileName);
        }

        if (parts.Count == 0)
        {
            return new List<VideoOcrFrameGroup> { group };
        }

        ClosePart(group.EndFrame);
        return parts;
    }

    /// <summary>
    /// Boxes are in the extracted image's coordinate system, before the ASS scale/offset.
    /// Retain the native resolution inside each small box: shrinking a whole frame to a
    /// thumbnail can erase the few strokes distinguishing two otherwise similar words.
    /// </summary>
    internal static byte[][]? CreateMasks(
        string fileName,
        IReadOnlyList<PaddleOcrTextRegion> regions,
        int brightnessMinimum)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(fileName);
            if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0)
            {
                return null;
            }

            var masks = new List<byte[]>();
            ReadOnlySpan<byte> pixels = VideoOcrFrameGrouper.GetPixelBytes(bitmap, out var red, out var blue, out _);
            foreach (var region in regions)
            {
                var box = region.BoundingBox;
                var xs = new[] { box.TopLeft.X, box.TopRight.X, box.BottomLeft.X, box.BottomRight.X };
                var ys = new[] { box.TopLeft.Y, box.TopRight.Y, box.BottomLeft.Y, box.BottomRight.Y };
                if (xs.Any(value => !double.IsFinite(value)) || ys.Any(value => !double.IsFinite(value)) ||
                    box.Width <= 0 || box.Height <= 0 ||
                    xs.Max() <= 0 || ys.Max() <= 0 || xs.Min() >= bitmap.Width || ys.Min() >= bitmap.Height)
                {
                    continue;
                }

                // Include the glyph outline just outside the detector's tight box.
                var left = (int)Math.Clamp(Math.Floor(xs.Min()) - 2, 0, bitmap.Width);
                var top = (int)Math.Clamp(Math.Floor(ys.Min()) - 2, 0, bitmap.Height);
                var right = (int)Math.Clamp(Math.Ceiling(xs.Max()) + 2, 0, bitmap.Width);
                var bottom = (int)Math.Clamp(Math.Ceiling(ys.Max()) + 2, 0, bitmap.Height);
                var width = right - left;
                var height = bottom - top;
                if (width <= 0 || height <= 0)
                {
                    continue;
                }

                var mask = new byte[width * height];
                for (var y = top; y < bottom; y++)
                {
                    var sourceRow = pixels.Slice(y * bitmap.Width * 4, bitmap.Width * 4);
                    for (var x = left; x < right; x++)
                    {
                        var offset = x * 4;
                        var luma = (sourceRow[offset + red] * 299 + sourceRow[offset + 1] * 587 + sourceRow[offset + blue] * 114) / 1000;
                        mask[(y - top) * width + x - left] = brightnessMinimum > 0
                            ? luma >= brightnessMinimum ? (byte)255 : (byte)0
                            : (byte)luma;
                    }
                }

                masks.Add(mask);
            }

            return masks.Count > 0 ? masks.ToArray() : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    internal static int GetSimilarityPercent(byte[][] a, byte[][] b, int brightnessMinimum)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return 0;
        }

        var similarity = 100;
        for (var i = 0; i < a.Length; i++)
        {
            similarity = Math.Min(similarity, brightnessMinimum > 0
                ? VideoOcrFrameGrouper.GetMaskSimilarityPercent(a[i], b[i])
                : VideoOcrFrameGrouper.GetSimilarityPercent(a[i], b[i]));
        }

        return similarity;
    }
}
