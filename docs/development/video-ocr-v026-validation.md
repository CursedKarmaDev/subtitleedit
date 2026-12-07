# CK OCR Fork v0.2.6: recognition and position regression checks

## Problems reproduced

A Windows v0.2.5 scan at 20 fps, full-frame 3840 × 2160, OCR width 720,
brightness 190 and Chinese/mobile PP-OCRv6 alternated valid subtitle readings
with empty or unrelated results. The uploaded ASS retained those interruptions
and emitted a separate positioned event for every small detector-coordinate change.

For two verified captions, the Windows report contains 48 OCR observations:
all 17 correct readings have orientation class 0, and all 31 empty/incorrect
readings have class 1. This was initially correlation, then confirmed by a native
comparison on identical images. Paddle's text-line orientation classifier is a
0/180-degree classifier ([PaddleOCR documentation](https://www.paddleocr.ai/latest/en/version3.x/module_usage/textline_orientation_classification.html)).

## Changes and boundaries

- Video OCR defaults to upright text. The saved **Recognize upside-down text
  (180°)** option can enable classification explicitly. Test frame, initial scan
  and discovery share this setting. Subtitle-bitmap OCR, Batch Convert and the
  separate seconv engine retain their previous defaults.
- The geometry-only fallback stabilizes a single continuous region only when its complete
  excursion is within 10% of the smallest observed box dimension and 0.5% of the
  video's shorter side. The selected coordinate is an actual observation near
  the duration-weighted median. No common position is imposed on all dialogues.
- For that fallback, actual observations must be consecutive in the same time range. A discarded
  OCR observation or missing geometry cannot prove position continuity across
  a gap, even if the text builder bridges it.
- Larger box variations can be certified from the pixels in a fixed ROI. This
  check reads every sampled image inside the final line interval, including OCR
  gaps and timing-refined tails. It requires persistent thin bright strokes
  across the whole caption, rather than similarity dominated by a bright
  background. The anchor must be an actual complete reading from the same run.
  Missing images, changing image dimensions, overlapping independent regions
  or uncertain visual evidence retain the geometric fallback. Image work runs
  off the UI thread, supports cancellation and holds only a bounded ROI and
  up to three reference masks. The formatter changes neither text nor coverage.
- Join adjacent detector boxes on the same physical text row before establishing
  positioned text continuity. The cluster's full height/vertical excursion and
  horizontal gaps are bounded in units of its smallest box height. The existing
  Paddle layout supplies the reading order and text join. Distant signs,
  different rows, vertical columns and ambiguous neighbours stay separate.
- No changes to region recovery thresholds, confidence fallback, timing
  refinement, crop transforms, or existing ASS remux coordinates are included.

## Identical-input native orientation comparison

Official PaddleOCR-Standalone v3.7.0 Linux CPU, PP-OCRv6 small models, two CPU
threads; 111 images from the supplied clip at 20 fps, resized to 720 pixels and
masked by the production `VideoOcrFrameGrouper.WriteMaskedCopy` at brightness 190.
Only `use_textline_orientation` changes between the two runs.

| Visible caption | Classification enabled | Classification disabled |
| --- | ---: | ---: |
| 你忘了 | 14 / 28 correct images | 28 / 28 |
| 你最大的优势是什么了 | 17 / 54 correct images | 54 / 54 |

The remaining sampled images do not contain either target caption. This is not
a claim that all background text or all captions in the full episode are correct.

A separate replay invokes the production frame grouper, region refinement,
positioned line builder, FFmpeg timing refiner and formatter on the complete
41.832-second clip. It retains all nine captions of interest. For the question,
the enabled-classifier run retains only 24.800–25.050 s; disabling classification
produces a continuous 22.332–25.050 s line. The native-frame presence is
22.332–25.041 s. This replay does not reproduce the exact Windows truncation of
the shorter caption: both complete-pipeline runs retain it at 20.700–22.100 s.
The same-image comparison above is the direct evidence for that recognition bug.

The paper note still begins late in both replays (12.332 s versus the first
visible native frame at 12.207 s). Background false positives also remain and
some change between the classifier modes. These are separate limitations, not
reported as solved by this patch.

## Whole-report position replay

A C# harness compiles the baseline formatter from
`11b2edfa5f95e1ad3cd04aa5e81658e56ee18f3e` and the modified formatter, then feeds
the original report's 599 `after_timing` lines and their contributing regions.

- Baseline reproduces all 1,949 Windows output events exactly.
- Updated formatter emits 1,357 events, stabilizing 140 text runs.
- Every run keeps exactly the same text and union of time intervals.
- Every chosen anchor belongs to the observations of that same run.
- Input groups and polygons remain unchanged.
- The moving paper note keeps all 32 position segments.
- The five jittering spoken-caption runs in the supplied clip reduce from
  9, 14, 4, 11 and 18 segments respectively to one segment each.

This replay checks the geometry-only projection using the existing full Windows
report, which contains no sampled images. It is not a new native OCR scan of the
entire episode and does not exercise the additional visual certificate.

## Additional cases from the full compressed video

The subsequent 1920 × 1080 upload exposed two cases that the initial small-jitter
threshold did not solve. The native pipeline was exercised on three ranges,
03:00–03:18, 08:45–08:52 and 13:13–13:18 (30 seconds total), with the same OCR
settings and orientation disabled. Its real OCR observations are reused without
changing their texts or boxes for the following position checks.

- At 08:48, Paddle returned adjacent boxes for **我** and **一早就被盯上了**.
  They now produce one text run. Its 18 geometric position segments become one
  visually certified position.
- At 13:15, **藏得真深啊** had a 42-pixel horizontal excursion at video
  resolution, including a high-confidence partial box missing its final glyph.
  The pixels confirm that the text stays still: 10 segments become one.
  **北村雉鸟** similarly changes from 23 segments to one. Both selected anchors
  are complete observed readings, not an average of partial-box centres.
- In the earlier clip, the genuinely moving paper note retains all 30 position
  segments in the native replay. The 32-segment count in the whole-report check
  above refers to a different Windows observation set.
- At 03:15, the two fixed names are certified separately at their own observed
  locations. The moving **+999** runs retain all 37 position segments.

The final compiled UI DLL was then exercised through the complete pipeline on
all four samples, reusing only the immutable native OCR cache (zero new OCR
reads). It confirms these results: the 08:48 cue changes from two separate text
runs / 19 events to one complete run / one event at 527.800–529.250 s; both
13:15 cues retain their exact intervals; the 37 moving score events and the two
separate faction labels remain exactly unchanged. All 68 events of the earlier
4K clip also remain exactly unchanged, including the paper's 30 movements and
the corrected question interval of 22.332–25.050 s.

The visual certificate is deliberately conservative and targets light strokes
with sufficient local contrast. It does not claim to stabilize every dark,
low-contrast or partially occluded caption. Rejected certificates use the
existing position segments. No full-episode native OCR rerun is claimed.

## Separate remux style finding

The full uploaded MKV contains a different Italian ASS track from both previously
inspected versions. Its 351 events all override the font size to 200 and outline
to 50. Its ASS coordinate system remains 3840 × 2160, so rendering on 1080p
correctly applies a factor of one half; the script resolution is not being
mistakenly rewritten.

Actual libass renders show long translations clipped at the lower edge and
simultaneous side labels overlapping at 03:15.8. The same 200/50 overrides were
already present in the earlier clip, so this is not evidence of a new regression.
At 00:38.5, 120/12 fits the translation on one line at the same ASS position.
That example uses Liberation Sans as the Linux substitute for Arial and is not
a pixel-identical Windows layout guarantee. This patch does not change the
user's style values, impose new pixel caps or rescale existing ASS coordinates.

## Automated coverage

Targeted UI tests cover Video OCR, Paddle, remux and language serialization.
The final local run passes 1,174 tests with zero failures; three optional native
Paddle integration tests are skipped in that test runner. Native OCR is exercised
separately as described above.

Regression coverage includes detector jitter at multiple scales and crops,
duration weighting, slow accumulated movement, simultaneous equal labels,
large boxes, trimmed timing bounds, gaps and missing geometry. Configuration
coverage verifies the old-settings default, actual saved settings and reopening,
two-way UI binding, running-state lock, engine fallback defaults and diagnostic
session values. The existing discarded-blip provenance regression stays unchanged.
Additional tests cover adjacent-box continuity, reading direction, punctuation,
ambiguous rows, cumulative cluster drift and independent equal signs. Visual
tests cover partial boxes, moving scenery, dominant bright backgrounds, motion
between OCR representatives, missing or unreadable intermediate samples,
OCR gaps, final-timing trims/extensions, other regions, cancellation and anchors
borrowed from another line.

The source clips, full user report and native OCR caches are not committed.
