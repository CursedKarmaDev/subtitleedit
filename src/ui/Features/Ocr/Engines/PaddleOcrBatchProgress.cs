namespace Nikse.SubtitleEdit.Features.Ocr;

public class PaddleOcrBatchProgress
{
    public int Index { get; set; }
    public string Text { get; set; } = string.Empty;

    /// <summary>Average recognition confidence (0-1) of the text regions kept in Text; 1 when unknown.</summary>
    public double Confidence { get; set; } = 1.0;

    /// <summary>Detected OCR text boxes in coordinates relative to the cropped OCR frame.</summary>
    public System.Collections.Generic.IReadOnlyList<Nikse.SubtitleEdit.UiLogic.Ocr.Paddle.PaddleOcrTextRegion>? Regions { get; set; }

    public Ocr.OcrSubtitleItem? Item { get; set; }
}
