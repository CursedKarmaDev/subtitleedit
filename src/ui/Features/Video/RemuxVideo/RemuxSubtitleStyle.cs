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

        // Keep dimensions valid without imposing arbitrary pixel limits. Use the same
        // values for override tags and for a newly created SRT-to-ASS default style.
        fontSize = Math.Max(1, fontSize);
        outline = Math.Max(0, outline);
        var styleTag = $@"\fn{fontName}\fs{fontSize}\b{(bold ? 1 : 0)}\i{(italic ? 1 : 0)}\bord{outline}\shad0";
        foreach (var p in subtitle.Paragraphs)
        {
            var text = p.Text;
            if (verticalOffset != 0)
            {
                text = Regex.Replace(text, @"\\pos\(\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+))\s*,\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+))\s*\)",
                    match =>
                    {
                        if (!double.TryParse(match.Groups[2].Value, NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var y) || !double.IsFinite(y))
                        {
                            return match.Value;
                        }

                        // ASS positions use the script's coordinate system and may lie
                        // outside the frame. Only apply the requested offset to Y.
                        return $@"\pos({match.Groups[1].Value},{(y + verticalOffset).ToString("0.################", CultureInfo.InvariantCulture)})";
                    });
            }
            // Without explicit ASS positions, keep alignment and placement from the
            // original ASS style. Never fabricate a bottom-center position here.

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

        // ASS files own their coordinate system. Never rewrite their PlayResX/Y:
        // \pos, \move, \an, and style margins must be interpreted in the original
        // script resolution. SRT has none, so set PlayRes to the source video size.
        if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) && videoWidth > 0 && videoHeight > 0)
        {
            subtitle.Header = subtitle.Header.Replace("ScriptType: v4.00+",
                $"ScriptType: v4.00+{Environment.NewLine}PlayResX: {videoWidth}{Environment.NewLine}PlayResY: {videoHeight}");
        }

        var content = ass.ToText(subtitle, "Styled subtitles");
        File.WriteAllText(output, content, new UTF8Encoding(false));
        return output;
    }
}
