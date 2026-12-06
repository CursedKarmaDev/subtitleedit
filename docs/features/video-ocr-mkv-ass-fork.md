# Video OCR — ASS export and MKV conversion (fork feature)

The experimental fork exposes **two items under the main Video menu**: **Esporta video / MKV (audio e sottotitoli)** and **Export .ass**. The first opens the existing Remux Video dialog with selectable audio/subtitle sources; the second exports the currently edited subtitle as ASS.

- **Export .ass**: save current OCR lines as Advanced SubStation Alpha, including ASS `\\pos(x,y)` tags when Preserve PaddleOCR text position is active.
- **MP4 → MKV**: remux the opened source video, preserving its original streams with FFmpeg `-map 0 -c copy`.
- **MKV + OCR ASS**: produce an MKV with a selectable track generated from the current OCR lines.
- **MKV + ASS file**: choose a previously exported/translated `.ass` file and mux it with the original video.

No video/audio re-encoding takes place in the MKV actions. The original source file is not modified. The input may already be MKV, though the UI button currently says MP4 → MKV.

## Position behavior

When PaddleOCR is selected and **Preserve PaddleOCR text position** is enabled, ASS positions are mapped from OCR crop/downscale coordinates to original pixel coordinates, with X offset 0 px and Y offset -15 px. The ASS header sets PlayResX and PlayResY to match the source resolution.

**Important limitations:** existing OCR frame merging/timing is still based on combined frame text; individual simultaneous text regions do not yet have independent temporal tracking. Some split labels may therefore share timestamps. OCR noise and missing text require manual review. Save in `.ass`; SRT will not preserve absolute positions. Existing embedded subtitle streams may already be present in the input and are copied by default.

## Basic workflow

1. Open a video in Subtitle Edit and run Video → OCR burned-in subtitle.
2. Select PaddleOCR and the scan area; enable Preserve PaddleOCR text position.
3. Run OCR; inspect/correct the results.
4. Choose **Export .ass**.
5. Edit/translate the exported ASS while retaining the leading override tags.
6. Choose **MKV + ASS file** and pick the edited/translated ASS.
7. Test the resulting MKV in a player with ASS support.

## Status

Experimental, not yet validated by a clean Windows build or end-to-end video test. Requires configured FFmpeg. Changes are under a draft pull request and should not be merged/released before build and playback verification.

## Separate audio

The Remux Video dialog now includes **Include selected audio in video** (on by default) and **Export selected audio as separate .mka** (off by default). The selected audio stream is copied without re-encoding into a separate file named `<output>_audio.mka` when enabled. The original video is kept unchanged. Audio/source and subtitle file selection still uses the established Remux Video UI.
