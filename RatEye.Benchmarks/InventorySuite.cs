using System.Diagnostics;
using System.Drawing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RatEye;
using RatEye.Diagnostics;
using RatStash;

internal static class InventorySuite
{
	internal static IReadOnlyList<BenchmarkCaseReport> Run(
		ScanReplayManifest manifest,
		string imagePath,
		string relativeManifestPath,
		JToken targetData,
		float minimumConfidence,
		Config config,
		Database database
	)
	{
		if (!string.Equals(manifest.ScanType, "inventory", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("inventoryTargets require an inventory scan.");
		if (!float.IsFinite(minimumConfidence) || minimumConfidence < 0 || minimumConfidence > 1)
			throw new InvalidDataException("minimumDetectionConfidence must be between 0 and 1.");
		var targets = targetData.ToObject<InventoryTarget[]>() ?? [];
		if (targets.Length == 0)
			throw new InvalidDataException("inventoryTargets must contain at least one target.");

		using Bitmap image = new(imagePath);
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (InventoryTarget target in targets)
		{
			if (target is null || string.IsNullOrWhiteSpace(target.Id) || !ids.Add(target.Id))
				throw new InvalidDataException("Each inventory target must have a unique, nonempty ID.");
			if (target.X < 0 || target.Y < 0 || target.X >= image.Width || target.Y >= image.Height)
				throw new InvalidDataException($"Inventory target '{target.Id}' is outside the image.");
			if (target.ExpectedItemIds is { Length: > 1 }
				|| target.ExpectedItemIds?.Any(string.IsNullOrWhiteSpace) == true)
				throw new InvalidDataException($"Inventory target '{target.Id}' must expect zero or one item.");
		}

		using var engine = new RatEyeEngine(config, database);
		using RatEye.Processing.Inventory inventory = engine.NewInventory(image);
		List<BenchmarkCaseReport> cases = new(targets.Length);
		foreach (InventoryTarget target in targets)
		{
			Stopwatch elapsed = Stopwatch.StartNew();
			RatEye.Processing.Icon? icon = inventory.LocateIcon(new Vector2(target.X, target.Y));
			Item? candidate = icon?.Item;
			float confidence = icon?.DetectionConfidence ?? 0f;
			string? accepted = confidence >= minimumConfidence ? candidate?.Id : null;
			string? expected = target.ExpectedItemIds?.SingleOrDefault();
			bool? correct = target.ExpectedItemIds is null
				? null
				: string.Equals(expected, accepted, StringComparison.Ordinal);
			string outcome = (correct, expected, accepted) switch
			{
				(null, _, _) => "Unscored",
				(true, null, _) => "Correct rejection",
				(true, _, _) => "Correct",
				(false, null, _) => "False positive",
				(false, _, null) => "Miss",
				_ => "Wrong item",
			};
			var timings = icon is null
				? new Dictionary<string, double>()
				: new Dictionary<string, double>(icon.Timings.Snapshot());
			if (cases.Count == 0)
				foreach (var stage in inventory.Timings.Snapshot())
					timings[stage.Key] = stage.Value;
			timings["total"] = elapsed.Elapsed.TotalMilliseconds;
			cases.Add(new BenchmarkCaseReport
			{
				Id = $"{manifest.Id}/{target.Id}",
				Manifest = relativeManifestPath,
				ScanType = manifest.ScanType,
				ExpectedItemIds = target.ExpectedItemIds?.ToList() ?? [],
				Detections = icon is null ? [] : [new()
				{
					ItemId = candidate?.Id,
					ItemName = candidate?.Name,
					Confidence = confidence,
				}],
				StageMilliseconds = timings,
				MatchesExpected = correct,
				Outcome = outcome,
				AcceptedItemId = accepted,
			});
		}
		return cases;
	}

	private sealed class InventoryTarget
	{
		public string Id { get; set; } = "";
		[JsonProperty(Required = Required.Always)]
		public int X { get; set; }
		[JsonProperty(Required = Required.Always)]
		public int Y { get; set; }
		public string[]? ExpectedItemIds { get; set; }
	}
}
