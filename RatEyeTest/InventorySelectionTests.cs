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

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Mixed_wishlist_borders_still_locate_the_item_slot(bool optimizeHighlighted)
	{
		using Bitmap source = new(250, 250);
		using (Graphics graphics = Graphics.FromImage(source))
		{
			graphics.Clear(Color.Black);
			using SolidBrush background = new(Color.FromArgb(26, 52, 63));
			using Pen regularBorder = new(Color.FromArgb(73, 81, 84));
			using Pen wishlistBorder = new(Color.FromArgb(71, 87, 104));
			graphics.FillRectangle(background, 11, 36, 84, 84);
			graphics.DrawLine(regularBorder, 11, 36, 95, 36);
			graphics.DrawLine(regularBorder, 11, 36, 11, 120);
			graphics.DrawLine(wishlistBorder, 95, 36, 95, 120);
			graphics.DrawLine(wishlistBorder, 11, 120, 95, 120);
		}

		using RatEyeEngine engine = CreateEngine(optimizeHighlighted);
		using var inventory = engine.NewInventory(source);
		Assert.NotNull(inventory.LocateIcon(new Vector2(53, 78)));
		Assert.Null(inventory.LocateIcon(new Vector2(105, 78)));
	}

	[Fact]
	public void A_cached_wishlist_icon_still_rejects_clicks_on_its_outline()
	{
		using Bitmap source = new(150, 150);
		using (Graphics graphics = Graphics.FromImage(source))
		{
			graphics.Clear(Color.Black);
			using Pen wishlistBorder = new(Color.FromArgb(71, 87, 104));
			graphics.DrawRectangle(wishlistBorder, 11, 36, 84, 84);
		}

		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		var icon = inventory.LocateIcon(new Vector2(53, 78));
		Assert.NotNull(icon);

		var bounds = icon!.InventoryBounds;
		Assert.Null(inventory.LocateIcon(new Vector2(bounds.Left, 78)));
		Assert.Null(inventory.LocateIcon(new Vector2(bounds.Right - 1, 78)));
		Assert.Null(inventory.LocateIcon(new Vector2(53, bounds.Top)));
		Assert.Null(inventory.LocateIcon(new Vector2(53, bounds.Bottom - 1)));
		Assert.Same(icon, inventory.LocateIcon(new Vector2(53, 78)));
	}

	[Fact]
	public void An_incomplete_wishlist_outline_cannot_select_a_slot()
	{
		using Bitmap source = new(150, 150);
		using (Graphics graphics = Graphics.FromImage(source))
		{
			graphics.Clear(Color.Black);
			using Pen wishlistBorder = new(Color.FromArgb(71, 87, 104));
			graphics.DrawLine(wishlistBorder, 11, 36, 95, 36);
			graphics.DrawLine(wishlistBorder, 11, 36, 11, 120);
		}

		using RatEyeEngine engine = CreateEngine(optimizeHighlighted: true);
		using var inventory = engine.NewInventory(source);
		Assert.Null(inventory.LocateIcon(new Vector2(53, 78)));
	}

	[Fact]
	public void Hover_tint_and_cursor_gaps_do_not_merge_neighboring_slots()
	{
		const int left = 20;
		const int top = 20;
		const int slot = 84;
		int middle = left + slot;
		using Bitmap source = new(210, 300);
		using (Graphics graphics = Graphics.FromImage(source))
		{
			graphics.Clear(Color.Black);
			using Pen grid = new(Color.FromArgb(73, 81, 84), 2);
			using Pen tint = new(Color.FromArgb(71, 87, 104), 2);
			graphics.DrawRectangle(grid, left, top, 2 * slot, 3 * slot);
			for (int row = 1; row <= 2; row++)
			{
				int y = top + row * slot;
				graphics.DrawLine(grid, left, y, middle - 24, y);
				graphics.DrawLine(tint, middle - 24, y, middle + 24, y);
				graphics.DrawLine(grid, middle + 24, y, left + 2 * slot, y);
			}
			graphics.DrawLine(grid, middle, top, middle, top + slot);
			graphics.DrawLine(tint, middle, top + slot, middle, top + slot + 27);
			graphics.DrawLine(tint, middle, top + 2 * slot - 27, middle, top + 2 * slot);
			graphics.DrawLine(grid, middle, top + 2 * slot, middle, top + 3 * slot);
		}

		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		var hits = (
			from row in Enumerable.Range(0, 3)
			from column in Enumerable.Range(0, 2)
			select inventory.LocateIcon(new Vector2(left + column * slot + slot / 2, top + row * slot + slot / 2))
		).ToArray();
		Assert.All(hits, hit => Assert.NotNull(hit));
		Assert.Equal(6, hits.Distinct().Count());

		var verticalBorder = new Vector2(hits[1]!.InventoryBounds.Left, top + slot / 2);
		var horizontalBorder = new Vector2(left + slot / 2, hits[2]!.InventoryBounds.Top);
		Assert.Equal(2, inventory.Icons.Count(icon => icon.ContainsInventoryPosition(verticalBorder)));
		Assert.Equal(2, inventory.Icons.Count(icon => icon.ContainsInventoryPosition(horizontalBorder)));
		Assert.Null(inventory.LocateIcon(verticalBorder));
		Assert.Null(inventory.LocateIcon(horizontalBorder));
	}

	[Fact]
	public void A_tinted_line_inside_a_wide_item_does_not_split_the_slot()
	{
		using Bitmap source = new(210, 130);
		using (Graphics graphics = Graphics.FromImage(source))
		{
			graphics.Clear(Color.Black);
			using Pen grid = new(Color.FromArgb(73, 81, 84), 2);
			using Pen tint = new(Color.FromArgb(71, 87, 104), 2);
			graphics.DrawRectangle(grid, 20, 20, 168, 84);
			graphics.DrawLine(tint, 104, 37, 104, 96);
		}

		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		var first = inventory.LocateIcon(new Vector2(62, 62));
		Assert.NotNull(first);
		Assert.Same(first, inventory.LocateIcon(new Vector2(146, 62)));
	}

	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public void A_narrow_right_crop_preserves_the_item_slot(int columns)
	{
		using Bitmap source = CreateRightEdgeSlot(columns, clippedPixels: 3);
		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);

		var first = inventory.LocateIcon(new Vector2(20 + 42 * columns, 62));
		var second = inventory.LocateIcon(new Vector2(20 + 42 * columns, 146));
		Assert.NotNull(first);
		Assert.NotNull(second);
		Assert.NotSame(first, second);
		Assert.Null(inventory.LocateIcon(new Vector2(20 + 42 * columns, 210)));
	}

	[Fact]
	public void A_substantially_cropped_item_is_not_inferred_from_the_image_edge()
	{
		const int left = 40;
		using Bitmap source = CreateRightEdgeSlot(columns: 1, clippedPixels: 24, left: left);
		using RatEyeEngine engine = CreateEngine();
		using var inventory = engine.NewInventory(source);
		var target = new Vector2(left + 42, 62);
		Assert.DoesNotContain(inventory.Icons, icon => icon.ContainsInventoryPosition(target));
	}

	private static Bitmap CreateRightEdgeSlot(int columns, int clippedPixels, int left = 20)
	{
		int width = 84 * columns;
		Bitmap source = new(left + width + 1 - clippedPixels, 220);
		using Graphics graphics = Graphics.FromImage(source);
		graphics.Clear(Color.Black);
		using Pen grid = new(Color.FromArgb(73, 81, 84), 2);
		graphics.DrawRectangle(grid, left, 20, width, 84);
		graphics.DrawRectangle(grid, left, 104, width, 84);
		graphics.FillRectangle(Brushes.Black, source.Width - 2, 0, 2, source.Height);
		return source;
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

	private static RatEyeEngine CreateEngine(bool optimizeHighlighted = false) => new(
		new Config
		{
			ProcessingConfig = new Config.Processing
			{
				Scale = 4f / 3f,
				InventoryConfig = new Config.Processing.Inventory
				{
					OptimizeHighlighted = optimizeHighlighted,
				},
			},
		},
		RatStash.Database.FromItems([])
	);
}
