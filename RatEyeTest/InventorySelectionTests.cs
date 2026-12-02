#nullable enable

using System.Drawing;
using System.Linq;
using RatEye;
using Xunit;

namespace RatEyeTest;

public class InventorySelectionTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Adjacent_inventory_cells_select_their_own_icon_near_a_shared_edge(bool stacked)
	{
		using Bitmap source = CreateAdjacentCells(stacked);
		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		Assert.Equal(2, inventory.Icons.Count());

		var first = inventory.LocateIcon(new Vector2(53, 78));
		var second = inventory.LocateIcon(stacked ? new Vector2(53, 162) : new Vector2(137, 78));
		Assert.NotNull(first);
		Assert.NotNull(second);
		Assert.NotSame(first, second);

		Assert.Same(first, inventory.LocateIcon(stacked ? new Vector2(53, 114) : new Vector2(89, 78)));
		Assert.Same(second, inventory.LocateIcon(stacked ? new Vector2(53, 126) : new Vector2(101, 78)));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void An_overlapping_grid_border_does_not_select_an_arbitrary_icon(bool stacked)
	{
		using Bitmap source = CreateAdjacentCells(stacked);
		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		var border = stacked ? new Vector2(53, 120) : new Vector2(95, 78);

		Assert.Equal(2, inventory.Icons.Count(icon => icon.ContainsInventoryPosition(border)));
		Assert.Null(inventory.LocateIcon(border));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Empty_space_inside_capture_padding_does_not_select_an_inventory_icon(bool stacked)
	{
		using Bitmap source = CreateAdjacentCells(stacked);
		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		Assert.Equal(2, inventory.Icons.Count());

		var last = inventory.LocateIcon(stacked ? new Vector2(53, 162) : new Vector2(137, 78));
		Assert.NotNull(last);
		var outside = stacked ? new Vector2(53, 210) : new Vector2(185, 78);
		Assert.True(
			outside.X >= last.Position.X && outside.Y >= last.Position.Y
			&& outside.X < last.Position.X + last.Size.X && outside.Y < last.Position.Y + last.Size.Y,
			"The probe must be inside the padded capture to exercise the selection regression."
		);
		Assert.Null(inventory.LocateIcon(outside));
	}

	private static Bitmap CreateAdjacentCells(bool stacked)
	{
		Bitmap source = new(250, 250);
		using Graphics graphics = Graphics.FromImage(source);
		graphics.Clear(Color.Black);
		using Pen gridPen = new(Color.FromArgb(73, 81, 84), 1);
		graphics.DrawRectangle(gridPen, 11, 36, 84, 84);
		graphics.DrawRectangle(gridPen, stacked ? 11 : 95, stacked ? 120 : 36, 84, 84);
		return source;
	}

	private static RatEyeEngine CreateEngine() => new(
		new Config
		{
			ProcessingConfig = new Config.Processing
			{
				Scale = 4f / 3f,
				InventoryConfig = new Config.Processing.Inventory { OptimizeHighlighted = false },
			},
		},
		RatStash.Database.FromItems([])
	);
}
