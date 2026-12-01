using Newtonsoft.Json;
using RatStash;

internal static class ProjectedCatalog
{
	internal static Database Load(string path)
	{
		var catalog = JsonConvert.DeserializeObject<ProjectedItem[]>(File.ReadAllText(path));
		if (catalog is null || catalog.Length == 0)
			throw new InvalidDataException("Projected item catalog must contain at least one item.");
		var items = new List<Item>(catalog.Length);
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (ProjectedItem item in catalog)
		{
			if (item is null || string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
				throw new InvalidDataException("Projected catalog entries must have unique, nonempty item IDs.");
			_ = Enum.TryParse(item.BackgroundColor, ignoreCase: true, out TaxonomyColor background);
			items.Add(new Item
			{
				Id = item.Id,
				Name = item.Name,
				ShortName = item.ShortName,
				Width = Math.Max(1, item.Width),
				Height = Math.Max(1, item.Height),
				BackgroundColor = background,
			});
		}
		return Database.FromItems(items);
	}

	private sealed class ProjectedItem
	{
		public string Id { get; set; } = "";
		public string? Name { get; set; }
		public string? ShortName { get; set; }
		public int Width { get; set; }
		public int Height { get; set; }
		public string? BackgroundColor { get; set; }
	}
}
