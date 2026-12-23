#nullable enable

using System;
using System.Drawing;
using System.IO;
using System.Linq;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using RatEye;
using RatStash;
using Xunit;

namespace RatEyeTest;

public class TemplateTieTests
{
	[Fact]
	public void A_cached_normal_label_is_not_reused_as_strong_evidence()
	{
		using Fixture fixture = new(sameLabel: false, trainedData: true, unrelatedSharesLabel: false);
		using var icon = fixture.NewIcon();
		Assert.True(icon.TryIdentifyInventoryLabel());
		Assert.False(icon.TryIdentifyInventoryLabel(requireStrongEvidence: true));
		Assert.True(icon.TryIdentifyInventoryLabel());
		Assert.Equal("wanted", icon.Item?.Id);
		Assert.Equal(1f, icon.DetectionConfidence);
		Assert.False(icon.TryIdentifyFaintSlot());
	}

	[Fact]
	public void A_label_that_corrects_a_close_template_match_anchors_the_result_to_the_slot()
	{
		using Fixture fixture = new(sameLabel: false, trainedData: true, unrelatedSharesLabel: false);
		fixture.UseShiftedIncorrectTemplate();
		using var icon = fixture.NewIcon(position: new Vector2(20, 30));

		Assert.Equal("wanted", icon.Item?.Id);
		Assert.Equal(new Vector2(28, 38), icon.Position + icon.ItemPosition);
		Assert.Equal(1f, icon.DetectionConfidence);
		Assert.False(icon.TryIdentifyFaintSlot());
	}

	[Fact]
	public void A_faint_slot_can_be_accepted_by_artwork_for_the_selected_item()
	{
		using Fixture fixture = new(sameLabel: false, trainedData: false);
		fixture.UseSingleTemplate("wanted", new Rect(8, 8, 64, 64));
		using var icon = fixture.NewIcon();

		Assert.True(icon.TryIdentifyFaintSlot());
		Assert.Equal("wanted", icon.Item?.Id);
	}

	[Theory]
	[InlineData("different", "rotated")]
	[InlineData("tie", null)]
	[InlineData("oversize", null)]
	public void Ambiguous_labels_require_distinct_artwork_in_slot_orientation(
		string artworkComparison, string? expectedItemId
	)
	{
		string root = Path.Combine(Path.GetTempPath(), "RatEye-rotated-artwork-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			using Mat artwork = new(64, 128, MatType.CV_8UC4, new Scalar(25, 25, 25, 255));
			Cv2.Rectangle(artwork, new Rect(16, 15, 37, 24), new Scalar(190, 70, 30, 255), -1);
			Cv2.Circle(artwork, new OpenCvSharp.Point(90, 36), 11, new Scalar(30, 160, 210, 255), -1);
			using Mat tall = new();
			Cv2.Rotate(artwork, tall, RotateFlags.Rotate90Counterclockwise);
			if (artworkComparison == "oversize")
				Cv2.CopyMakeBorder(tall, tall, 0, 32, 0, 0, BorderTypes.Constant, Scalar.Black);
			Assert.True(Cv2.ImWrite(Path.Combine(root, "rotated.png"), tall));

			using Mat upright = artwork.Clone();
			if (artworkComparison == "different")
				Cv2.Rectangle(upright, new Rect(12, 15, 81, 30), new Scalar(20, 210, 40, 255), -1);
			Assert.True(Cv2.ImWrite(Path.Combine(root, "upright.png"), upright));

			Item[] items = [
				new() { Id = "upright", ShortName = "TOOLS", Width = 2, Height = 1 },
				new() { Id = "rotated", ShortName = "TOOLS", Width = 1, Height = 2 },
			];
			Config config = new()
			{
				PathConfig = new Config.Path { StaticIcons = root },
				ProcessingConfig = new Config.Processing
				{
					UseCache = false,
					Scale = 1,
					IconConfig = new Config.Processing.Icon { UseStaticIcons = true },
				},
			};
			using RatEyeEngine engine = new(config, Database.FromItems(items));
			engine.WarmUpIconTemplates(new Vector2(2, 1));
			Assert.All(items, item => Assert.NotNull(engine.Config.IconManager.GetIconPath(item)));
			using Mat capture = new(80, 144, MatType.CV_8UC4, Scalar.Black);
			using (Mat slot = new(capture, new Rect(8, 8, 128, 64)))
				artwork.CopyTo(slot);
			using Bitmap screenshot = capture.ToBitmap();
			using var icon = new RatEye.Processing.Icon(
				screenshot, Vector2.Zero, new Vector2(capture.Width, capture.Height), config,
				ownsIcon: false, slotBounds: new Rectangle(8, 8, 128, 64)
			);

			Assert.Equal(expectedItemId, icon.FindVerifiedShortNameWithArtwork(items, "TOOLS")?.Id);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void A_better_rotated_template_replaces_an_earlier_tie(bool hasAlpha) =>
		AssertRotatedTemplateResult(hasAlpha, wishlistBorder: false);

	[Theory]
	[InlineData(Config.Processing.Icon.ScanModes.TemplateMatching)]
	[InlineData(Config.Processing.Icon.ScanModes.OCR)]
	public void Wishlist_outline_requires_label_verification_in_either_scan_mode(
		Config.Processing.Icon.ScanModes mode
	) =>
		AssertRotatedTemplateResult(hasAlpha: false, wishlistBorder: true, mode: mode);

	[Theory]
	[InlineData(Config.Processing.Icon.ScanModes.TemplateMatching, 21, 15)]
	[InlineData(Config.Processing.Icon.ScanModes.TemplateMatching, -5, -7)]
	[InlineData(Config.Processing.Icon.ScanModes.OCR, 21, 15)]
	[InlineData(Config.Processing.Icon.ScanModes.OCR, -5, -7)]
	public void Wishlist_outline_anchors_exact_label_matches_to_the_slot(
		Config.Processing.Icon.ScanModes mode, int cropX, int cropY
	)
	{
		using Fixture fixture = new(sameLabel: false, trainedData: true, unrelatedSharesLabel: false);
		using var icon = fixture.NewIcon(wishlistBorder: true, mode: mode, position: new Vector2(cropX, cropY));
		Assert.Equal("wanted", icon.Item?.Id);
		Assert.Equal(
			new Vector2(Math.Max(0, cropX) + 8, Math.Max(0, cropY) + 8),
			icon.Position + icon.ItemPosition
		);
	}

	private static void AssertRotatedTemplateResult(
		bool hasAlpha, bool wishlistBorder,
		Config.Processing.Icon.ScanModes mode = Config.Processing.Icon.ScanModes.TemplateMatching
	)
	{
		string root = Path.Combine(Path.GetTempPath(), "RatEye-rotated-tie-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			using Mat source = new(64, 64, MatType.CV_8UC3, new Scalar(40, 90, 130));
			Cv2.Rectangle(source, new Rect(5, 10, 14, 29), new Scalar(180, 230, 50), -1);
			Cv2.Circle(source, new OpenCvSharp.Point(46, 47), 9, new Scalar(200, 30, 80), -1);
			using Mat encoded = source.CvtColor(ColorConversionCodes.BGR2BGRA);
			foreach (string id in new[] { "first", "second", "rotated" })
				Assert.True(Cv2.ImWrite(Path.Combine(root, id + ".png"), encoded));
			Config config = new()
			{
				PathConfig = new Config.Path { StaticIcons = root, TrainedData = Path.Combine(root, "missing") },
				ProcessingConfig = new Config.Processing
				{
					UseCache = false,
					IconConfig = new Config.Processing.Icon
					{
						UseStaticIcons = true,
						ScanRotatedIcons = true,
						ScanMode = mode,
					},
				},
			};
			Item[] items = new[] { "first", "second", "rotated" }
				.Select(id => new Item { Id = id, ShortName = id, Width = 1, Height = 1 })
				.ToArray();
			using RatEyeEngine engine = new(config, Database.FromItems(items));
			engine.WarmUpIconTemplates(new Vector2(1, 1));
			var templates = engine.Config.IconManager.StaticIcons[new Vector2(1, 1)];
			foreach (string key in templates.Keys.ToArray())
			{
				templates[key].Dispose();
				Mat replacement = source.Clone();
				if (Path.GetFileNameWithoutExtension(key) == "rotated")
					Cv2.Rotate(source, replacement, RotateFlags.Rotate90Counterclockwise);
				else
					Cv2.Rectangle(replacement, new Rect(1, 1, 3, 3), Scalar.White, -1);
				templates[key] = replacement;
			}
			using Bitmap screenshot = hasAlpha ? encoded.ToBitmap() : source.ToBitmap();
			using var icon = new RatEye.Processing.Icon(
				screenshot,
				Vector2.Zero,
				new Vector2(64, 64),
				config,
				ownsIcon: false,
				slotBounds: wishlistBorder ? new Rectangle(0, 0, 64, 64) : null,
				wishlistBorder: wishlistBorder
			);
			if (wishlistBorder)
			{
				Assert.Null(icon.Item);
				Assert.Equal(0f, icon.DetectionConfidence);
				return;
			}
			Assert.Equal("rotated", icon.Item?.Id);
			Assert.True(icon.DetectionConfidence > 0.99f);
			Assert.True(icon.Rotated);
			Assert.Equal(Vector2.Zero, icon.ItemPosition);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	[Fact]
	public void Identical_templates_are_resolved_by_their_own_unique_label()
	{
		using Fixture fixture = new(sameLabel: false, trainedData: true);
		for (int attempt = 0; attempt < 5; attempt++)
		{
			using var icon = fixture.NewIcon();
			Assert.Equal("wanted", icon.Item?.Id);
			Assert.Equal(1f, icon.DetectionConfidence);
			Assert.NotNull(icon.ItemPosition);
		}
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, true)]
	public void Identical_templates_without_distinguishing_text_remain_unaccepted(
		bool sameLabel,
		bool trainedData
	)
	{
		using Fixture fixture = new(sameLabel, trainedData);
		for (int attempt = 0; attempt < 5; attempt++)
		{
			using var icon = fixture.NewIcon();
			Assert.Null(icon.Item);
			Assert.Equal(0f, icon.DetectionConfidence);
		}
	}

	[Theory]
	[InlineData(false, true)]
	[InlineData(true, true)]
	[InlineData(false, false)]
	[InlineData(true, false)]
	public void Identical_faction_dogtag_artwork_needs_a_visible_level(bool wishlistBorder, bool hasLevel)
	{
		using Fixture fixture = new(sameLabel: false, trainedData: true, factionDogtags: true, dogtagLevel: hasLevel);
		using var icon = fixture.NewIcon(wishlistBorder: wishlistBorder, position: new Vector2(-5, -7));
		Assert.Null(icon.Item);
		Assert.Equal(hasLevel, icon.TryIdentifySharedDogtag());
		if (!hasLevel)
		{
			Assert.Null(icon.Item);
			return;
		}
		Assert.Equal("customdogtags12345678910", icon.Item?.Id);
		Assert.True(icon.DetectionConfidence > 0.9f);
		Assert.Equal(new Vector2(8, 8), icon.Position + icon.ItemPosition);
	}

	[Fact]
	public void Failed_wishlist_dogtag_search_can_be_requested_again()
	{
		using Fixture fixture = new(
			sameLabel: false, trainedData: true, factionDogtags: true, genericDogtagAvailable: false
		);
		using var icon = fixture.NewIcon(wishlistBorder: true);
		Assert.Null(icon.Item);
		Assert.False(icon.TryIdentifySharedDogtag());
		double firstSearch = icon.Timings.Snapshot()["icon.template_match"];
		Assert.False(icon.TryIdentifySharedDogtag());
		Assert.Equal(firstSearch, icon.Timings.Snapshot()["icon.template_match"]);
		Assert.Null(icon.Item);
	}

	[Theory]
	[InlineData("BD dogtag Green", 0.76, 0.64, true)]
	[InlineData("BD dogtag Green", 0.76, 0.73, false)]
	[InlineData("BD dogtag Green", 0.68, 0.54, false)]
	[InlineData("Black Division keycard", 0.96, 0.64, false)]
	[InlineData("BD dogtag Green", 0.96, double.NegativeInfinity, false)]
	public void Black_division_artwork_requires_a_clear_dogtag_winner(
		string name, double score, double runnerUp, bool expected
	)
	{
		Item item = new() { Id = "candidate", Name = name, ShortName = "BD", Width = 1, Height = 1 };
		Assert.Equal(expected, RatEye.Processing.Icon.IsDistinctBlackDivisionDogtag(item, score, runnerUp));
	}

	private sealed class Fixture : IDisposable
	{
		private readonly string _root = Path.Combine(
			Path.GetTempPath(), "RatEye-tied-templates-" + Guid.NewGuid().ToString("N")
		);
		private readonly RatEyeEngine _engine;
		private readonly Bitmap _source;

		internal Fixture(
			bool sameLabel, bool trainedData, bool unrelatedSharesLabel = true, bool factionDogtags = false,
			bool dogtagLevel = true, bool genericDogtagAvailable = true
		)
		{
			Directory.CreateDirectory(_root);
			using Mat template = new(64, 64, MatType.CV_8UC4, new Scalar(25, 25, 25, 255));
			Cv2.Rectangle(template, new Rect(5, 25, 24, 15), new Scalar(190, 70, 30, 255), -1);
			Cv2.Circle(template, new OpenCvSharp.Point(44, 48), 10, new Scalar(30, 160, 210, 255), -1);
			if (factionDogtags)
				Cv2.Rectangle(template, new Rect(38, 15, 22, 20), new Scalar(230, 230, 230, 255), -1);
			foreach (string id in new[] { "wanted", "other" })
				Assert.True(Cv2.ImWrite(Path.Combine(_root, id + ".png"), template));

			Item wanted = new() { Id = "wanted", ShortName = "TOOLS", Width = 1, Height = 1 };
			Item other = new() { Id = "other", ShortName = sameLabel ? "TOOLS" : "OTHER", Width = 1, Height = 1 };
			// This same-size catalog item deliberately shares the label, but has no tied template.
			Item unrelated = new() { Id = "unrelated", ShortName = unrelatedSharesLabel ? "TOOLS" : "EXTRA", Width = 1, Height = 1 };
			if (factionDogtags)
			{
				wanted.Name = "Dogtag BEAR";
				wanted.ShortName = "BEAR";
				other.Name = "Dogtag USEC";
				other.ShortName = "USEC";
				if (genericDogtagAvailable)
					unrelated = new Item { Id = "customdogtags12345678910", Name = "Dogtag", ShortName = "Dogtag", Width = 1, Height = 1 };
			}
			Config config = new()
			{
				PathConfig = new Config.Path
				{
					StaticIcons = _root,
					TrainedData = trainedData
						? Path.Combine(AppContext.BaseDirectory, "Data", "traineddata", "fast")
						: Path.Combine(_root, "missing-traineddata"),
				},
				ProcessingConfig = new Config.Processing
				{
					UseCache = false,
					Scale = 1,
					IconConfig = new Config.Processing.Icon
					{
						UseStaticIcons = true,
						ScanRotatedIcons = false,
					},
				},
			};
			_engine = new RatEyeEngine(config, Database.FromItems([wanted, other, unrelated]));
			_engine.WarmUpIconTemplates(new Vector2(1, 1));
			var icons = _engine.Config.IconManager.StaticIcons[new Vector2(1, 1)];
			Assert.Equal(2, icons.Count);
			using Mat loaded = icons.Values.First().Clone();
			Assert.Equal(0, Cv2.Norm(loaded, icons.Values.Last(), NormTypes.L2));
			using Mat canvas = new(80, 80, MatType.CV_8UC3, Scalar.Black);
			using (Mat target = new(canvas, new Rect(8, 8, 64, 64)))
				loaded.CopyTo(target);
			_source = canvas.ToBitmap();
			if (!factionDogtags)
			{
				using Graphics graphics = Graphics.FromImage(_source);
				graphics.FillRectangle(Brushes.Black, 9, 9, 62, 14);
				using Font font = new(FontFamily.GenericSansSerif, 10, FontStyle.Bold, GraphicsUnit.Pixel);
				graphics.DrawString("TOOLS", font, Brushes.White, 20, 9);
			}
			else if (dogtagLevel)
			{
				using Graphics graphics = Graphics.FromImage(_source);
				using Font font = new("Arial", 11, FontStyle.Bold, GraphicsUnit.Pixel);
				graphics.DrawString("53", font, Brushes.White, 9, 57, StringFormat.GenericTypographic);
			}
		}

		internal void UseShiftedIncorrectTemplate() =>
			UseSingleTemplate("other", new Rect(11, 8, 64, 64), perturb: true);

		internal void UseSingleTemplate(string id, Rect bounds, bool perturb = false)
		{
			var templates = _engine.Config.IconManager.StaticIcons[Vector2.One];
			string key = templates.Keys.Single(path => Path.GetFileNameWithoutExtension(path) == id);
			foreach (var template in templates.Values)
				template.Dispose();
			templates.Clear();
			using var bitmap = _source.ToMat();
			using var source = bitmap.CvtColor(ColorConversionCodes.BGRA2BGR);
			using var crop = new Mat(source, bounds);
			var replacement = crop.Clone();
			if (perturb)
				Cv2.Rectangle(replacement, new Rect(56, 55, 5, 5), Scalar.White, -1);
			templates.Add(key, replacement);
		}

		internal RatEye.Processing.Icon NewIcon(
			bool wishlistBorder = false,
			Config.Processing.Icon.ScanModes mode = Config.Processing.Icon.ScanModes.TemplateMatching,
			Vector2? position = null
		)
		{
			_engine.Config.ProcessingConfig.IconConfig.ScanMode = mode;
			return new RatEye.Processing.Icon(
				_source,
				position ?? Vector2.Zero,
				new Vector2(_source.Width, _source.Height),
				_engine.Config,
				ownsIcon: false,
				slotBounds: new Rectangle(8, 8, 64, 64),
				wishlistBorder: wishlistBorder
			);
		}

		public void Dispose()
		{
			_source.Dispose();
			_engine.Dispose();
			Directory.Delete(_root, recursive: true);
		}
	}
}
