using Nikse.SubtitleEdit.Core.Common;
using Nikse.SubtitleEdit.Core.SubtitleFormats;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nikse.SubtitleEdit.Features.Video.RemuxVideo;

/// <summary>
/// Creates a styled ASS copy. The imported subtitle is never changed.
/// Applied only when the user explicitly enables styling during MKV remux.
/// </summary>
internal static class RemuxSubtitleStyle
{
    internal static string Create(string input, string output,
        string fontName, int fontSize, bool bold, bool italic,
        int outline, int verticalOffset, int videoWidth, int videoHeight)
    {
        var ext = Path.GetExtension(input);
        SubtitleFormat format = ext.Equals(".ass", StringComparison.OrdinalIgnoreCase)
            ? new AdvancedSubStationAlpha()
            : ext.Equals(".srt", StringComparison.OrdinalIgnoreCase)
                ? new SubRip()
                : throw new NotSupportedException("Subtitle style editing supports ASS and SRT files.");

        var subtitle = new Subtitle();
        format.LoadSubtitle(subtitle, File.ReadAllLines(input).ToList(), input);
        if (subtitle.Paragraphs.Count == 0)
        {
            throw new InvalidOperationException("The selected subtitle has no readable text events.");
        }

        fontName = new string(fontName.Where(c => c != '\\' && c != '{' && c != '}' && c != '\r' && c != '\n').ToArray());
        if (string.IsNullOrWhiteSpace(fontName))
        {
            fontName = "Arial";
        }

        // Applied as ASS override tags without modifying any original subtitle data.
        var styleTag = $@"\fn{fontName}\fs{Math.Clamp(fontSize, 8, 200)}\b{(bold ? 1 : 0)}\i{(italic ? 1 : 0)}\bord{Math.Clamp(outline, 0, 12)}\shad0";
        foreach (var p in subtitle.Paragraphs)
        {
            var text = p.Text;
            var hasPosition = Regex.IsMatch(text, @"\\pos\(\s*\d+(?:\.\d+)?\s*,\s*\d+(?:\.\d+)?\s*\)");
            if (hasPosition && verticalOffset != 0)
            {
                text = Regex.Replace(text, @"\\pos\(\s*(\d+(?:\.\d+)?)\s*,\s*(\d+(?:\.\d+)?)\s*\)",
                    match =>
                    {
                        var x = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                        var y = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                        return $@"\pos({x.ToString("0.##", CultureInfo.InvariantCulture)},{Math.Clamp(y + verticalOffset, 0, Math.Max(videoHeight, 1)).ToString("0.##", CultureInfo.InvariantCulture)})";
                    });
            }
            else if (!hasPosition && verticalOffset != 0)
            {
                // For ordinary SRT/ASS captions the user's offset is relative to the bottom.
                var y = Math.Clamp(videoHeight - 60 + verticalOffset, 0, Math.Max(videoHeight, 1));
                text = $@"{{\an2\pos({Math.Max(1, videoWidth) / 2},{y})}}" + text;
            }

            // Place font overrides after existing initial position tags, preserving positions.
            if (text.StartsWith("{\\", StringComparison.Ordinal))
            {
                var tagEnd = text.IndexOf('}');
                p.Text = tagEnd >= 0
                    ? text.Insert(tagEnd, styleTag)
                    : "{"+styleTag+"}"+text;
            }
            else
            {
                p.Text = "{"+styleTag+"}"+text;
            }
        }

        var ass = new AdvancedSubStationAlpha();
        if (string.IsNullOrEmpty(subtitle.Header) ||
            !subtitle.Header.Contains("[V4+ Styles]", StringComparison.Ordinal))
        {
            var defaultStyle = new SsaStyle { FontName = fontName, FontSize = fontSize, Bold = bold, Italic = italic, OutlineWidth = outline, ShadowWidth = 0 };
            subtitle.Header = string.Format(CultureInfo.InvariantCulture,
                AdvancedSubStationAlpha.HeaderNoStyles, "Styled subtitles", defaultStyle.ToRawAss());
        }

        // OCR positions are absolute pixels of the source resolution; preserve a matching PlayRes.
        if (videoWidth > 0 && videoHeight > 0)
        {
            var header = subtitle.Header;
            header = Regex.Replace(header, @"(?m)^PlayResX:.*\r?\n?", "");
            header = Regex.Replace(header, @"(?m)^PlayResY:.*\r?\n?", "");
            subtitle.Header = header.Replace("ScriptType: v4.00+",
                $"ScriptType: v4.00+{Environment.NewLine}PlayResX: {videoWidth}{Environment.NewLine}PlayResY: {videoHeight}");
        }

        var content = ass.ToText(subtitle, "Styled subtitles");
        File.WriteAllText(output, content, new UTF8Encoding(false));
        return output;
    }
}
