# Benchmark and scan diagnostics

## Purpose

RatEye stage timings and replay manifests make scan failures measurable without
adding telemetry. A host application exports a captured bitmap and a neutral
sidecar manifest only when the user explicitly requests it. The benchmark
replays those bundles locally.

## Bundle layout

```text
fixture-name/
  capture.png
  fixture-name.ratdiag.json
```

The manifest uses schema version 1:

```json
{
  "schemaVersion": 1,
  "id": "f1-inspection-1080p",
  "scanType": "inspection",
  "imageFile": "capture.png",
  "expectedItemIds": ["5710c24ad2720bc3458b45a3"],
  "configuration": {
    "scale": 1.0,
    "language": "English",
    "optimizeHighlighted": false,
    "useStaticIcons": true,
    "scanRotatedIcons": true,
    "markerThreshold": 0.82,
    "minItemConfidence": 0.55
  },
  "context": {
    "capturedAtUtc": "2026-07-27T12:00:00Z",
    "applicationVersion": "4.x",
    "captureX": 0,
    "captureY": 0,
    "captureWidth": 1920,
    "captureHeight": 1080,
    "displayX": 0,
    "displayY": 0,
    "displayWidth": 1920,
    "displayHeight": 1080,
    "dpiScale": 1.0,
    "cursorX": null,
    "cursorY": null
  }
}
```

Supported `scanType` values are:

- `inspection`: one already-cropped inspection capture
- `multi-inspection`: a full-screen capture containing inspection windows
- `inventory`: an inventory capture; optional cursor coordinates are relative
  to the captured bitmap
- `icon`: one already-cropped item icon

`expectedItemIds` is optional for user diagnostic bundles. When present, the
runner compares it with detected IDs and exits with code 2 if any fixture
mismatches. Exit code 1 indicates invalid input or runner failure.

## Running (Windows x64)

```bat
dotnet run --project RatEye.Benchmarks -- ^
  --fixtures C:\RatEyeFixtures ^
  --items C:\RatEyeData\items.json ^
  --locale C:\RatEyeData\locales\en.json ^
  --icons C:\RatEyeData\icons ^
  --traineddata C:\RatEyeData\traineddata ^
  --output C:\RatEyeFixtures\report.json
```

The runner searches recursively for `*.ratdiag.json`. `--icons` is needed for
template matching. `--traineddata` is needed for inspection OCR and the
exact-short-name verification used by low-confidence template matches. Without
traineddata, template matching still runs but cannot perform that verification.
The report records detections, confidences, expected-result status, and timings
such as marker search, OCR
preprocessing/recognition, item matching, inventory grid detection/parsing,
icon template matching, and `icon.ocr_verify`.

Highlighted click scans record `icon.exact_label_fast` when they check a
slot-aligned hover label before template search. If the required templates
are cold, `inventory.normal_label_fast` measures the alternate grid crop's
high-confidence label check before the search. If the highlighted scan
finds no item, `inventory.normal_label_fallback` measures normal-grid slot
selection and exact label verification. The fallback returns an item only
when the label uniquely identifies a catalog entry of the correct size.
The template timings report loading and comparison separately for both
upright and rotated passes. A cold batch reuses the rendered background for
templates of the same pixel size and tint. The cache stores the same final
template pixels with or without batch reuse.

## Replaying multiple targets in one inventory image

An inventory replay can add an `inventoryTargets` array to its manifest. Each
target has a stable `id` and bitmap-relative integer coordinates `x` and `y`.
Use `expectedItemIds: ["item-id"]` to assert an exact match and
`expectedItemIds: []` to assert that no result is accepted. Omit the field to
report the detection without scoring it. The runner reuses the same inventory
and writes one result per target.

Set `minimumDetectionConfidence` to the host's acceptance floor (the default is
0). The report preserves the raw candidate and reports whether the host would
accept it. Misses, wrong item IDs and false positives on empty cells count as
failures. Separate the correct item count from the correct rejection count
when comparing runs.

The benchmark also accepts `--projected-items <path>` in place of `--items` and
`--locale`. Supply a frozen JSON array of item objects with `id`, `name`,
`shortName`, `width`, `height` and `backgroundColor` fields. This lets the
benchmark use the same item data as the host without a live catalog fetch.
Keep the icon bundle, trained data, catalog and manifest fixed across runs.

See the [Junk box replay](../benchmarks/junk-box/README.md) for a real screenshot
case and the command to run it.

### Reviewing a batch side by side

Use one PNG capture per inventory layout. Label one point per item and add
empty controls once, then reuse the fixture across builds. For a whole-grid
screenshot use normal grid processing. A static capture cannot reproduce
hover states for every item.

The optional report script requires Python 3.9 or later. Run it from the
repository root with the fixture folder, frozen catalog, and runtime data.

```powershell
$runner = 'RatEye.Benchmarks\bin\Release\net10.0-windows10.0.22621.0\RatEye.Benchmarks.exe'
$fixtures = 'C:\RatEyeData\captures'
$catalog = 'C:\RatEyeData\catalog.json'
$icons = 'C:\RatEyeData\icons'
$trainedData = 'C:\RatEyeData\traineddata'
python RatEye.Benchmarks/report_inventory.py --runner $runner --fixtures $fixtures --catalog $catalog --icons $icons --traineddata $trainedData --report inventory-results.json --output inventory-comparison.html
```

Open the HTML report locally to see the original capture next to the detected
items. Use the **Differences** filter to review misses and wrong matches.
The command writes the comparison on success or a score mismatch. Exit code 2
indicates a failed inventory check or another mismatch reported by the runner.
The runner checks all manifests under `--fixtures`. Other runner exit codes are
returned directly. The command clears any prior generated comparison when a new
replay starts. Omit `--runner` to render an existing JSON report.

## Fixture contribution guidance

- Prefer Escape from Tarkov's screenshot key so overlays are excluded and
  native resolution is preserved.
- For name scans, include the full inspect window or the exact crop exported by
  the host.
- For icon scans, preserve the inventory/stash capture and cursor-relative
  position.
- Record expected item IDs, language, display size, DPI scale, and RatEye scale.
- Remove unrelated personal information from screenshots before sharing.
- Do not add large game-screenshot sets to consumer repositories. Keep them in
  a separately reviewed fixture source or use a local directory.
- Preserve known failures in reports; do not change expected IDs merely to make
  a benchmark pass.
