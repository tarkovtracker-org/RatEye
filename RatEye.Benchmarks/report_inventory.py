"""Render an inventory replay as a self-contained comparison, optionally running RatEye first."""

import argparse
import base64
from collections import Counter
import json
from pathlib import Path
import struct
import subprocess


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def png_data(root, manifest_path, image_file):
    image_path = (manifest_path.parent / image_file).resolve()
    if not image_path.is_relative_to(root):
        raise ValueError(f"Capture is outside the fixture folder: {image_path}")
    raw = image_path.read_bytes()
    if raw[:8] != b"\x89PNG\r\n\x1a\n" or raw[12:16] != b"IHDR":
        raise ValueError(f"Expected a PNG capture: {image_path}")
    width, height = struct.unpack(">II", raw[16:24])
    return width, height, "data:image/png;base64," + base64.b64encode(raw).decode("ascii")


def build_comparisons(root, report, catalog):
    item_names = {}
    for item in catalog:
        fields = {key.lower(): value for key, value in item.items()}
        item_names[fields["id"]] = fields["name"]
    cases = {}
    for case in report["Cases"]:
        if case.get("Outcome") is None:
            continue
        key = (Path(case["Manifest"].replace("\\", "/")).as_posix(), case["Id"])
        if key in cases:
            raise ValueError(f"Duplicate replay result: {key}")
        cases[key] = case
    comparisons = []
    for path in sorted(root.rglob("*.ratdiag.json")):
        manifest = read_json(path)
        if "inventoryTargets" not in manifest:
            continue
        file = path.relative_to(root).as_posix()
        width, height, screenshot = png_data(root, path, manifest["imageFile"])
        markers = []
        for target in manifest["inventoryTargets"]:
            target_id = target["id"]
            case_id = f'{manifest["id"]}/{target_id}'
            result = cases.pop((file, case_id), None)
            if result is None or not (0 <= target["x"] < width and 0 <= target["y"] < height):
                raise ValueError(f"Missing replay result or invalid point: {file} {target_id}")
            expected_ids = target.get("expectedItemIds")
            asserted = result.get("MatchesExpected") is not None
            if (expected_ids is not None) != asserted or (expected_ids or []) != result["ExpectedItemIds"]:
                raise ValueError(f"Ground truth changed since running the replay: {file} {target_id}")
            accepted_id = result.get("AcceptedItemId")
            detections = result.get("Detections") or []
            accepted = next((d for d in detections if d["ItemId"] == accepted_id), {}) if accepted_id else {}
            markers.append({
                "id": target_id,
                "x": round(100 * target["x"] / width, 4),
                "y": round(100 * target["y"] / height, 4),
                "expected": (
                    "Unlabeled target" if expected_ids is None else
                    item_names.get(expected_ids[0], expected_ids[0]) if expected_ids else "Empty slot"
                ),
                "detected": item_names.get(accepted_id, accepted.get("ItemName") or accepted_id)
                if accepted_id else "No match",
                "candidate": detections[0].get("ItemName") if detections and not accepted_id else None,
                "confidence": accepted.get("Confidence"),
                "outcome": result["Outcome"],
            })
        comparisons.append({
            "name": manifest["id"].replace("-", " ").capitalize(),
            "mode": "Highlighted slots"
            if (manifest.get("configuration") or {}).get("optimizeHighlighted", False)
            else "Normal grid",
            "image": screenshot,
            "markers": markers,
            "counts": Counter(marker["outcome"] for marker in markers),
        })
    if not comparisons or cases:
        raise ValueError("The supplied report does not match the inventory fixture set.")
    return comparisons


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fixtures", type=Path, required=True)
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--runner", type=Path, help="Optional path to RatEye.Benchmarks.exe")
    parser.add_argument("--icons", type=Path)
    parser.add_argument("--traineddata", type=Path)
    options = parser.parse_args()
    status = 0
    root = options.fixtures.resolve()
    if options.runner:
        if not options.icons or not options.traineddata:
            parser.error("--runner requires --icons and --traineddata")
        if options.output.resolve() in (path.resolve() for path in (options.catalog, options.report, options.runner)):
            parser.error("--output must be separate from the catalog, report, and runner")
        if options.output.is_file():
            with options.output.open("rb") as previous:
                generated_comparison = b"<title>Junk box scan comparison</title>" in previous.read(512)
            if generated_comparison:
                options.output.unlink(missing_ok=True)
        status = subprocess.run([
            str(options.runner.resolve()), "--fixtures", str(root),
            "--projected-items", str(options.catalog.resolve()),
            "--icons", str(options.icons.resolve()), "--traineddata", str(options.traineddata.resolve()),
            "--output", str(options.report.resolve()),
        ], check=False).returncode
        if status not in (0, 2):
            return status
    comparisons = build_comparisons(root, read_json(options.report), read_json(options.catalog))
    payload = json.dumps(comparisons, ensure_ascii=False).replace("<", "\\u003c")
    options.output.write_text(PAGE.replace("__COMPARISONS__", payload), encoding="utf-8")
    print(f"Comparison written to {options.output.resolve()}")
    passing = {"Correct", "Correct rejection", "Unscored"}
    if any(comparison["counts"].keys() - passing for comparison in comparisons):
        return 2
    return status


PAGE = """<!doctype html>
<html lang="en">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Junk box scan comparison</title>
<style>
  :root { color-scheme: dark; --ink:#e8ecf4; --muted:#a2b0c3; --panel:#171e2a; --line:#364459;
    --good:#73dfac; --bad:#ff9b91; --unknown:#cfb8ff; }
  * { box-sizing:border-box; }
  body { margin:auto; max-width:1550px; padding:22px clamp(12px,3vw,40px) 32px; background:#10151e;
    color:var(--ink); font:15px/1.4 "Segoe UI",system-ui,sans-serif; }
  h1 { font-size:clamp(24px,4vw,36px); margin:0 0 10px; }
  h2 { font-size:16px; margin:0 0 7px; }
  header { display:flex; align-items:center; gap:12px; flex-wrap:wrap; margin:0 0 12px; }
  label, #mode { color:var(--muted); }
  select, button { background:var(--panel); color:var(--ink); border:1px solid var(--line);
    border-radius:5px; padding:6px 9px; font:inherit; }
  :focus-visible { outline:2px solid #90cfff; outline-offset:2px; }
  #counts { margin:0 0 13px; font-variant-numeric:tabular-nums; }
  #counts span { margin-right:14px; display:inline-block; }
  .panes { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:12px; }
  figure { margin:0; min-width:0; }
  .frame { position:relative; background:#090b0f; border:1px solid var(--line); }
  .frame img { width:100%; height:auto; display:block; }
  #result-frame img { filter:brightness(.65); }
  .pin, #focus-pin { position:absolute; width:clamp(12px,1.8vw,23px); height:clamp(12px,1.8vw,23px);
    border-radius:50%; transform:translate(-50%,-50%); display:grid; place-items:center;
    padding:0; border:1px solid currentColor; line-height:1; font-size:clamp(10px,1.5vw,15px);
    background:#161d28; font-weight:bold; cursor:pointer; }
  .good { color:var(--good); } .bad { color:var(--bad); } .unknown { color:var(--unknown); }
  .pin[aria-pressed=true], #focus-pin { outline:2px solid #90cfff; outline-offset:2px; }
  #focus-pin { display:none; pointer-events:none; background:#10151e33; }
  #details { min-height:51px; padding:8px 10px; background:var(--panel); border:1px solid var(--line);
    margin:0 0 12px; }
  table { margin-top:16px; width:100%; border-collapse:collapse; }
  th, td { text-align:left; padding:6px 8px; border-bottom:1px solid var(--line); }
  caption { text-align:left; font-weight:600; padding-bottom:6px; }
  @media(max-width:580px) { .pin, #focus-pin { width:11px; height:11px; font-size:8px; }
    .panes { gap:6px; } th,td { padding:4px; font-size:12px; } }
</style>
<h1>Junk box scan comparison</h1>
<header>
  <label for="capture">Capture</label><select id="capture"></select>
  <span id="mode"></span>
  <label for="filter">Show</label>
  <select id="filter">
    <option value="issues">Differences</option><option value="all">All positions</option>
    <option value="unscored">Unlabeled positions</option>
  </select>
</header>
<p id="counts"></p>
<p id="details" aria-live="polite">Select a marker to compare the expected and detected items.</p>
<div class="panes">
  <figure><h2>Original capture</h2><div class="frame">
    <img id="original" alt="Original inventory screenshot"><span id="focus-pin" aria-hidden="true"></span>
  </div></figure>
  <figure><h2>Scan results</h2><div class="frame" id="result-frame">
    <img id="prediction" alt="Inventory screenshot with scan result markers">
  </div></figure>
</div>
<table><caption id="table-title">Selected results</caption>
  <thead><tr><th>Slot</th><th>Expected</th><th>Detected</th><th>Outcome</th></tr></thead>
  <tbody id="rows"></tbody>
</table>
<script type="application/json" id="report-data">__COMPARISONS__</script>
<script>
  const get = id => document.getElementById(id);
  const comparisons = JSON.parse(get('report-data').textContent);
  const values = Object.assign(Object.create(null), {
    'Correct': ['good','✓'], 'Correct rejection': ['good','−'],
    'Miss': ['bad','!'], 'Wrong item': ['bad','×'], 'False positive': ['bad','+'],
    'Unscored': ['unknown','?']
  });
  function position(element, marker) {
    element.style.left = marker.x + '%';
    element.style.top = marker.y + '%';
  }
  function select(marker, pin) {
    document.querySelectorAll('.pin[aria-pressed=true]').forEach(p => p.setAttribute('aria-pressed','false'));
    pin.setAttribute('aria-pressed','true');
    const focus = get('focus-pin');
    position(focus, marker);
    focus.style.display = 'block';
    const confidence = marker.confidence === null ? '' : ' · ' + Math.round(marker.confidence * 100) + '% confidence';
    const candidate = marker.candidate ? ' · Rejected candidate: ' + marker.candidate : '';
    get('details').textContent = marker.id + ' · Expected ' + marker.expected + ' · Detected ' +
      marker.detected + confidence + candidate;
  }
  function render() {
    const view = comparisons[Number(get('capture').value)];
    const frame = get('result-frame');
    const rows = get('rows');
    const filter = get('filter').value;
    get('counts').replaceChildren();
    get('mode').textContent = view.mode + ' · ' + view.markers.length + ' positions';
    get('original').src = get('prediction').src = view.image;
    get('focus-pin').style.display = 'none';
    get('details').textContent = 'Select a marker to compare the expected and detected items.';
    frame.querySelectorAll('.pin').forEach(pin => pin.remove());
    rows.replaceChildren();
    for (const [outcome, count] of Object.entries(view.counts)) {
      const summary = document.createElement('span');
      summary.className = values[outcome]?.[0] ?? 'bad';
      summary.textContent = outcome + ' ' + count;
      get('counts').append(summary);
    }
    let visible = 0;
    for (const marker of view.markers) {
      const [style, symbol] = values[marker.outcome] ?? ['bad','!'];
      if (filter !== 'all' && style !== (filter === 'issues' ? 'bad' : 'unknown')) continue;
      visible++;
      const pin = document.createElement('button');
      pin.className = 'pin ' + style;
      pin.textContent = symbol;
      pin.title = marker.id + ' · ' + marker.outcome + ' · ' + marker.detected;
      pin.setAttribute('aria-label',pin.title);
      pin.setAttribute('aria-pressed','false');
      position(pin, marker);
      pin.addEventListener('click', () => select(marker, pin));
      frame.append(pin);
      const row = rows.insertRow();
      const tab = document.createElement('button');
      tab.textContent = marker.id;
      tab.addEventListener('click', () => select(marker, pin));
      row.insertCell().append(tab);
      row.insertCell().textContent = marker.expected;
      row.insertCell().textContent = marker.detected;
      const outcome = row.insertCell();
      outcome.className = style;
      outcome.textContent = marker.outcome;
    }
    get('table-title').textContent = visible ? 'Listed positions · ' + visible : 'No positions match this filter';
    if (!visible && filter === 'issues') get('details').textContent = 'No scored differences on this capture.';
  }
  comparisons.forEach((view, index) => get('capture').add(new Option(view.name, index)));
  get('capture').addEventListener('change', render);
  get('filter').addEventListener('change', render);
  render();
</script>
</html>
"""


if __name__ == "__main__":
    raise SystemExit(main())
