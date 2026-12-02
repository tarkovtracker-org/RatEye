# Junk box screenshot replay

This fixture describes 105 exact item IDs, six empty slots, and three unscored
positions (two player dogtags and a locked slot). It uses the unhighlighted
inventory path because the screenshot has no hover highlight. Case IDs give
the one-based grid row and column of each target's top-left slot.

Place the original 1190 × 1220 screenshot at `benchmarks/junk-box/capture.png`.
Its SHA-256 is
`e21490cca12cb1839d9b8098bbbcd30ef559a4413f317869153e3355d9055644`.
The screenshot stays local. The suite runs against a saved projected catalog
and a specific RatScannerData bundle. Use the same files before and after an
engine change.

```powershell
dotnet run --project RatEye.Benchmarks -c Release -- `
  --fixtures benchmarks/junk-box `
  --projected-items C:/Benchmarks/catalog.json `
  --icons C:/Benchmarks/Data/icons `
  --traineddata C:/Benchmarks/Data/traineddata `
  --output C:/Benchmarks/junk-box-report.json
```

Exit code 2 means that the report contains mismatches. Compare `Outcome` and
`AcceptedItemId` by case ID, including all six empty cells. The `Detections`
array preserves the raw candidate and its score.
