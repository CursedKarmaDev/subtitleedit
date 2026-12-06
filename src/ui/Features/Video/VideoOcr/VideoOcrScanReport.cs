using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nikse.SubtitleEdit.Features.Video.VideoOcr;

/// <summary>
/// A local, append-only record of the OCR observations before temporary engine output is
/// deleted. Short scans can include the actual sampled inputs within a fixed size budget.
/// Streaming to disk keeps a long scan's raw JSON out of memory. Nothing is sent anywhere.
/// </summary>
internal sealed class VideoOcrScanReport : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _fileName;
    private readonly StreamWriter _writer;
    private readonly long _imageByteLimit;
    private readonly Dictionary<string, string> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<VideoOcrFrameGroup, int> _groupIds = new();
    private readonly Dictionary<string, int> _folderIds = new(StringComparer.Ordinal);
    private int _session;
    private int _sequence;
    private int _batch;
    private bool _disposed;
    private long _imageBytes;

    internal string? Error { get; private set; }
    internal bool IncludesImages { get; private set; }

    internal VideoOcrScanReport(string? temporaryFolder = null, long imageByteLimit = 32 * 1024 * 1024)
    {
        _directory = Path.Combine(temporaryFolder ?? Path.GetTempPath(), "se_ocr_report_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _fileName = Path.Combine(_directory, "ocr-report.jsonl");
        _imageByteLimit = imageByteLimit;
        _writer = new StreamWriter(new FileStream(_fileName, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
    }

    internal void BeginSession(string operation, object settings, bool includeImages = false)
    {
        lock (_gate)
        {
            _session++;
            _batch = 0;
            _groupIds.Clear();
            _folderIds.Clear();
            IncludesImages = includeImages;
            Write("session_start", new { schemaVersion = 1, operation, utc = DateTimeOffset.UtcNow, includeImages, imageByteLimit = _imageByteLimit, settings });
        }
    }

    /// <summary>
    /// Captures the bytes actually sent to OCR. A masked filename can be reused by the next
    /// batch, so deduplicate by content rather than path. A full-video scan only records
    /// metadata; tests and ranges of at most 30 seconds can include these small inputs.
    /// </summary>
    internal object CaptureImage(string source)
    {
        lock (_gate)
        {
            if (_disposed || !IncludesImages)
            {
                return new { status = "disabled" };
            }

            try
            {
                var size = new FileInfo(source).Length;
                if (size > _imageByteLimit)
                {
                    return new { status = "size_limit", size };
                }

                var bytes = File.ReadAllBytes(source);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (_images.TryGetValue(hash, out var existing))
                {
                    return new { status = "included", entry = existing, sha256 = hash, size = bytes.Length };
                }

                if (_imageBytes + bytes.Length > _imageByteLimit)
                {
                    return new { status = "size_limit", size = bytes.Length };
                }

                var entry = "frames/" + hash + Path.GetExtension(source).ToLowerInvariant();
                var target = Path.Combine(_directory, entry.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
                _images.Add(hash, entry);
                _imageBytes += bytes.Length;
                return new { status = "included", entry, sha256 = hash, size = bytes.Length };
            }
            catch (Exception exception)
            {
                return new { status = "unavailable", error = exception.Message };
            }
        }
    }

    internal int NextBatch()
    {
        lock (_gate)
        {
            return ++_batch;
        }
    }

    internal void Write(string kind, object data)
    {
        lock (_gate)
        {
            if (_disposed || Error != null)
            {
                return;
            }

            try
            {
                _writer.WriteLine(JsonSerializer.Serialize(new { session = _session, sequence = ++_sequence, kind, data }, JsonOptions));
            }
            catch (Exception exception)
            {
                // A report must never turn a successful OCR result into a failed scan.
                Error = exception.Message;
            }
        }
    }

    internal object DescribeGroup(VideoOcrFrameGroup group, double fps)
    {
        lock (_gate)
        {
            if (!_groupIds.TryGetValue(group, out var groupId))
            {
                groupId = _groupIds.Count + 1;
                _groupIds.Add(group, groupId);
            }

            var folder = Path.GetDirectoryName(group.RepresentativeFileName) ?? string.Empty;
            if (!_folderIds.TryGetValue(folder, out var rangeId))
            {
                rangeId = _folderIds.Count + 1;
                _folderIds.Add(folder, rangeId);
            }

            return new
            {
                id = groupId,
                rangeId,
                frame = Path.GetFileName(group.RepresentativeFileName),
                group.StartFrame,
                group.EndFrame,
                group.OffsetMs,
                startMs = group.GetStartMs(fps),
                endMs = group.GetEndMs(fps),
                group.IsBlank,
                group.StartsNewTextRegion,
                group.Text,
                group.Confidence,
                group.OcrCenterX,
                group.OcrCenterY,
                regions = group.OcrRegions,
            };
        }
    }

    internal void WriteGroups(string stage, IEnumerable<VideoOcrFrameGroup> groups, double fps)
    {
        foreach (var group in groups)
        {
            Write("group", new { stage, group = DescribeGroup(group, fps) });
        }
    }

    internal void WriteLines(string stage, IEnumerable<VideoOcrLineBuilder.OcrLine> lines, double fps)
    {
        foreach (var line in lines)
        {
            Write("line", new
            {
                stage,
                line.Text,
                line.StartMs,
                line.EndMs,
                line.RegionTrackId,
                contributingGroups = line.ContributingGroups.Select(group => DescribeGroup(group, fps)).ToArray(),
                positionedGroups = line.RegionGroups?.Select(group => DescribeGroup(group, fps)).ToArray(),
            });
        }
    }

    internal void SaveArchive(string destination)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _writer.Flush();
            var files = Directory.GetFiles(_directory, "*", SearchOption.AllDirectories);
            using var archive = new ZipArchive(new FileStream(destination, FileMode.Create, FileAccess.Write), ZipArchiveMode.Create);
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(Path.GetRelativePath(_directory, file).Replace(Path.DirectorySeparatorChar, '/'), CompressionLevel.Optimal);
                using var output = entry.Open();
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                input.CopyTo(output);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _groupIds.Clear();
            _folderIds.Clear();
            _images.Clear();
            try
            {
                _writer.Dispose();
            }
            catch (IOException)
            {
                // Optional diagnostics must not stop window cleanup.
            }

            try
            {
                Directory.Delete(_directory, true);
            }
            catch (IOException)
            {
                // The OS may still have the temporary report open.
            }
            catch (UnauthorizedAccessException)
            {
                // The report remains a temporary local file.
            }
        }
    }
}
