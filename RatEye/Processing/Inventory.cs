using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;
using OpenCvSharp.Extensions;

namespace RatEye.Processing
{
	/// <summary>
	/// Represents a grid style inventory which can contain multiple <see cref="RatEye.Processing.Icon"/>
	/// </summary>
	public class Inventory : IDisposable
	{
		private readonly Config _config;
		private readonly Mat _image;
		private readonly bool _optimizeHighlighted;
		private Inventory _normalFallback;
		private Mat _normalGridMask;
		private Mat _grid;
		private Mat _vertGrid;
		private List<Rect> _boundingBoxes = new();
		private List<Icon> _icons = new();
		private bool _disposed;

		/// <summary>
		/// Elapsed processing time recorded for this inventory.
		/// </summary>
		public ProcessingTimings Timings { get; } = new ProcessingTimings();

		private Config.Processing ProcessingConfig => _config.ProcessingConfig;

		/// <summary>
		/// All icons, contained inside the inventory
		/// </summary>
		public IEnumerable<Icon> Icons
		{
			get
			{
				SatisfyState(State.GridParsed);
				return _icons;
			}
		}

		/// <summary>
		/// Constructor for inventory view processing object
		/// </summary>
		/// <param name="image">Image of the inventory which will be processed</param>
		/// <param name="config">The config to use for this instance></param>
		internal Inventory(System.Drawing.Bitmap image, Config config)
			: this(image.ToMat(), config, config.ProcessingConfig.InventoryConfig.OptimizeHighlighted)
		{
		}

		private Inventory(Mat image, Config config, bool optimizeHighlighted)
		{
			_config = config;
			_image = image;
			_optimizeHighlighted = optimizeHighlighted;
		}

		private enum State
		{
			Default,
			GridDetected,
			GridParsed,
		}

		private State _currentState = State.Default;

		private void SatisfyState(State targetState)
		{
			while (_currentState < targetState)
			{
				switch (_currentState + 1)
				{
					case State.Default:
						break;
					case State.GridDetected:
						DetectInventoryGrid();
						break;
					case State.GridParsed:
						ParseInventoryGrid();
						break;
					default:
						throw new InvalidOperationException("Cannot satisfy unknown state.");
				}

				_currentState++;
			}
		}

		private void DetectInventoryGrid()
		{
			long started = ProcessingTimings.Start();
			if (_optimizeHighlighted)
				DetectInventoryGridHighlighted();
			else
				DetectInventoryGridNormal();
			Timings.RecordSince("inventory.grid_detect", started);
		}

		private void DetectInventoryGridHighlighted()
		{
			var (minHue, minSaturation, minValue) = _config
				.ProcessingConfig
				.InventoryConfig
				.MinHighlightingColor;
			var (maxHue, maxSaturation, maxValue) = _config
				.ProcessingConfig
				.InventoryConfig
				.MaxHighlightingColor;
			var minBackgroundScalar = new Scalar(minHue, minSaturation, minValue);
			var maxBackgroundScalar = new Scalar(maxHue, maxSaturation, maxValue);
			using var hsv = _image.CvtColor(ColorConversionCodes.BGR2HSV_FULL);
			var colorFilter = hsv.InRange(minBackgroundScalar, maxBackgroundScalar);
			Logger.LogDebugMat(colorFilter, "inventory/colorFilter");

			var scale = _config.ProcessingConfig.Scale;

			int structureSize = Math.Max(1, (int)(2 * scale));
			using var hStructure = new Mat(1, structureSize, MatType.CV_8U, Scalar.All(1));
			using var vStructure = new Mat(structureSize, 1, MatType.CV_8U, Scalar.All(1));

			Cv2.Dilate(colorFilter, colorFilter, hStructure, null, 1);
			Cv2.Dilate(colorFilter, colorFilter, vStructure, null, 1);
			Logger.LogDebugMat(colorFilter, "inventory/colorFilterPostDilate");

			_grid = colorFilter;
		}

		private void DetectInventoryGridNormal()
		{
			var (minHue, minSaturation, minValue) = _config
				.ProcessingConfig
				.InventoryConfig
				.MinGridColor;
			var (maxHue, maxSaturation, maxValue) = _config
				.ProcessingConfig
				.InventoryConfig
				.MaxGridColor;
			var minGridScalar = new Scalar(minHue, minSaturation, minValue);
			var maxGridScalar = new Scalar(maxHue, maxSaturation, maxValue);
			using var hsv = _image.CvtColor(ColorConversionCodes.BGR2HSV_FULL);
			using var colorFilter = hsv.InRange(minGridScalar, maxGridScalar);
			_normalGridMask = colorFilter.Clone();

			Logger.LogDebugMat(colorFilter, "inventory/colorFilter");

			// Extract vertical and horizontal lines
			var scaledSlotSize = (int)ProcessingConfig.ScaledSlotSize;
			var size = scaledSlotSize - (scaledSlotSize % 2) + 1;
			using var lineStructure = new Mat(size, 1, MatType.CV_8U, Scalar.All(1));
			using var horizontalLineStructure = new Mat(1, size, MatType.CV_8U, Scalar.All(1));
			var verticalLines = colorFilter.Erode(lineStructure);
			Cv2.Dilate(verticalLines, verticalLines, lineStructure);
			using var horizontalLines = colorFilter.Erode(horizontalLineStructure);
			Cv2.Dilate(horizontalLines, horizontalLines, horizontalLineStructure);

			SmoothJaggedLines(verticalLines, false);
			SmoothJaggedLines(horizontalLines, true);

			var grid = CombineWithoutPeeks(verticalLines, horizontalLines);
			using var closeStructure = new Mat(2, 2, MatType.CV_8U, Scalar.All(1));
			Cv2.Dilate(grid, grid, closeStructure);
			Cv2.Erode(grid, grid, closeStructure);

			_grid = grid;
			_vertGrid = verticalLines;
		}

		private void ParseInventoryGrid()
		{
			long started = ProcessingTimings.Start();
			if (_optimizeHighlighted)
				ParseInventoryGridHighlighted();
			else
				ParseInventoryGridNormal();
			Timings.RecordSince("inventory.grid_parse", started);
		}

		private void ParseInventoryGridHighlighted()
		{
			var contours = _grid.FindContoursAsArray(
				RetrievalModes.External,
				ContourApproximationModes.ApproxSimple
			);

			// Only pay for a full-image copy when debug images are actually written.
			// Read the flag once so allocation and drawing cannot disagree if it changes mid-parse.
			bool logDebug = Logger.DebugImagesEnabled;
			using var debugMat = logDebug ? _image.Clone() : null;
			if (logDebug)
				Cv2.DrawContours(debugMat, contours, -1, new(255, 0, 0));

			var boundingBoxes = contours.Select(Cv2.BoundingRect).ToList();
			if (logDebug)
				boundingBoxes.ForEach(b => debugMat.Rectangle(b, new(0, 255, 0)));

			// Merge overlapping bounding boxes
			for (var b = 0; b < boundingBoxes.Count; b++)
			{
				for (var i = b + 1; i < boundingBoxes.Count; i++)
				{
					if (!boundingBoxes[b].IntersectsWith(boundingBoxes[i]))
						continue;
					boundingBoxes[b] = boundingBoxes[b].Union(boundingBoxes[i]);
					boundingBoxes.RemoveAt(i);
					i = b;
				}
			}

			if (logDebug)
			{
				boundingBoxes.ForEach(b => debugMat.Rectangle(b, new(0, 0, 255)));
				Logger.LogDebugMat(debugMat, "inventory/boundingBoxes");
			}

			_boundingBoxes = boundingBoxes;
		}

		/// <summary>
		/// Scan along multiple spaced apart rows of the processed input image
		/// If the pixel under the scan position is white, check if there is
		/// a valid icon at that position and add it as done by the
		/// <see cref="TryAddIcon"/> method.
		/// At last, remove detected icons which are overlapping.
		/// </summary>
		private void ParseInventoryGridNormal()
		{
			var gridIndexer = GetByteGridIndexer(_grid, nameof(_grid));
			var vertGridIndexer = GetByteGridIndexer(_vertGrid, nameof(_vertGrid));
			using var image = _image.ToBitmap();
			var scaledSlotSize = (int)(_config.ProcessingConfig.ScaledSlotSize);
			if (scaledSlotSize < 2)
			{
				throw new InvalidOperationException(
					"The scaled inventory slot size must be at least two pixels for grid parsing."
				);
			}

			var maxRows = _vertGrid.Rows;
			var vertGridCols = _vertGrid.Cols;
			var gridRows = _grid.Rows;
			var gridCols = _grid.Cols;
			if (gridRows != maxRows || gridCols != vertGridCols)
				throw new InvalidOperationException(
					"Inventory grid matrices must have matching dimensions."
				);

			var maxCols = vertGridCols - scaledSlotSize / 2;

			for (var y = scaledSlotSize / 2; y < maxRows; y += scaledSlotSize)
			{
				for (var x = 0; x < maxCols; x++)
				{
					if (vertGridIndexer[y, x] != 0xFF)
						continue;

					TryAddIcon(image, gridIndexer, gridRows, gridCols, x, y);
				}
			}

			AddContourIconsFromNormalGrid(image);
			AddClippedRightSlots(scaledSlotSize);

			// Quarter of the normal sized slot
			var overlapThreshold = scaledSlotSize / 2;

			for (var i = _icons.Count - 1; i >= 0; i--)
			{
				var iconA = _icons[i];
				var iconARect = new Rect(iconA.Position, iconA.Size);

				for (var j = _icons.Count - 1; j >= 0; j--)
				{
					// Skip if comparing to itself
					if (i == j)
						continue;

					var iconB = _icons[j];

					// Only remove icon A from the list if it is bigger then the compare to icon
					if (iconA.Size.Area < iconB.Size.Area)
						continue;

					var iconBRect = new Rect(iconB.Position, iconB.Size);

					var overlapRect = iconARect.Intersect(iconBRect);

					// Remove icon A from the icons and continue to the next one
					if (
						overlapRect.Width > overlapThreshold
						&& overlapRect.Height > overlapThreshold
					)
					{
						iconA.Dispose();
						_icons.RemoveAt(i);
						break;
					}
				}
			}

			SplitMergedSlots(scaledSlotSize);
		}

		private void AddClippedRightSlots(int slotSize)
		{
			int right = _normalGridMask.Cols;
			int rows = _normalGridMask.Rows;
			int railSample = Math.Max(3, slotSize / 4);
			int tolerance = Math.Max(3, (int)Math.Ceiling(slotSize * 0.08));
			if (slotSize <= 2 * tolerance || right < slotSize || rows < slotSize)
				return;

			var pixels = GetByteGridIndexer(_normalGridMask, nameof(_normalGridMask));
			int railEnd = right - 2;
			var rails = new List<int>();
			for (int y = 0; y < rows; y++)
			{
				if (rails.Count > 0 && y - rails[rails.Count - 1] < tolerance)
					continue;
				if (CountGridPixels(pixels, y, railEnd - railSample, railEnd, horizontal: true) >= railSample * 3 / 4)
					rails.Add(y);
			}

			for (int i = 1; i < rails.Count; i++)
			{
				int top = rails[i - 1];
				int bottom = rails[i];
				int height = bottom - top;
				if (!IsSlotAlignedDimension(height, slotSize, tolerance))
					continue;

				// A real closing edge takes precedence. Infer the cropped edge only when
				// two rails reach the image boundary and meet a slot-aligned left edge.
				bool hasRightEdge = false;
				for (int x = right - tolerance; x < right && !hasRightEdge; x++)
					hasRightEdge = CountGridPixels(pixels, x, top, bottom, horizontal: false) >= height * 3 / 4;
				if (hasRightEdge)
					continue;

				int left = FindClippedSlotLeftEdge(pixels, top, bottom, right, slotSize, tolerance);
				if (left < 0)
					continue;

				var slot = new Rect(left, top, right - left, height);
				int padding = slotSize / 8;
				CreateSlotIcon(slot, Rect.Inflate(slot, padding, padding));
			}
		}

		private static int FindClippedSlotLeftEdge(
			Mat.UnsafeIndexer<byte> pixels, int top, int bottom, int right, int slotSize, int tolerance)
		{
			for (int expected = right - slotSize; expected >= -tolerance; expected -= slotSize)
			{
				for (int x = Math.Max(0, expected); x <= expected + tolerance; x++)
				{
					int height = bottom - top;
					int width = right - x;
					if (CountGridPixels(pixels, x, top, bottom, horizontal: false) >= height * 3 / 4
						&& CountGridPixels(pixels, top, x, right, horizontal: true) >= width * 3 / 4
						&& CountGridPixels(pixels, bottom, x, right, horizontal: true) >= width * 3 / 4)
						return x;
				}
			}
			return -1;
		}

		private static int CountGridPixels(
			Mat.UnsafeIndexer<byte> pixels, int coordinate, int start, int end, bool horizontal)
		{
			int count = 0;
			for (int p = start; p < end; p++)
				if ((horizontal ? pixels[coordinate, p] : pixels[p, coordinate]) != 0)
					count++;
			return count;
		}

		private void SplitMergedSlots(int slotSize)
		{
			int tolerance = Math.Max(3, (int)Math.Ceiling(slotSize * 0.08));
			if (slotSize <= 2 * tolerance)
				return;
			for (int index = _icons.Count - 1; index >= 0; index--)
			{
				Icon icon = _icons[index];
				var bounds = icon.InventoryBounds;
				var region = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
				if (!IsSlotAlignedDimension(region.Width, slotSize, tolerance)
					|| !IsSlotAlignedDimension(region.Height, slotSize, tolerance))
					continue;

				int columns = (int)Math.Round(region.Width / (double)slotSize);
				int rows = (int)Math.Round(region.Height / (double)slotSize);
				if (columns * rows <= 1)
					continue;

				// Work inside the original candidate. Grid-colored details elsewhere in the
				// screenshot must not change the contours of otherwise intact slots.
				var search = Rect.Inflate(region, tolerance, tolerance)
					.Intersect(new Rect(0, 0, _image.Width, _image.Height));
				using var source = new Mat(_image, search);
				using var hsv = source.CvtColor(ColorConversionCodes.BGR2HSV_FULL);
				using var outline = GetTintedGridMask(hsv);
				using var gray = new Mat(_normalGridMask, search);
				Cv2.BitwiseOr(outline, gray, outline);

				int[] x = FindSlotDividers(outline, region.X - search.X, region.Right - search.X - 1,
					region.Y - search.Y, region.Bottom - search.Y, columns, rows, tolerance, horizontal: false);
				if (x == null)
					continue;
				int[] y = FindSlotDividers(outline, region.Y - search.Y, region.Bottom - search.Y - 1,
					region.X - search.X, region.Right - search.X, rows, columns, tolerance, horizontal: true);
				if (y == null)
					continue;

				_icons.RemoveAt(index);
				icon.Dispose();
				int padding = slotSize / 8;
				for (int row = 0; row < rows; row++)
					for (int column = 0; column < columns; column++)
					{
						var slot = new Rect(
							search.X + x[column], search.Y + y[row],
							x[column + 1] - x[column], y[row + 1] - y[row]
						);
						CreateSlotIcon(slot, Rect.Inflate(slot, padding, padding), reconstructedGrid: true);
					}
			}
		}

		private static int[] FindSlotDividers(
			Mat outline, int first, int last, int start, int end, int divisions, int segments,
			int tolerance, bool horizontal)
		{
			var pixels = GetByteGridIndexer(outline, nameof(outline));
			int limit = horizontal ? outline.Rows : outline.Cols;
			var dividers = new int[divisions + 1];
			for (int i = 0; i <= divisions; i++)
			{
				int expected = first + (int)Math.Round((last - first) * (double)i / divisions);
				int best = -1;
				int bestSupport = 0;
				for (int candidate = Math.Max(0, expected - tolerance);
					candidate <= Math.Min(limit - 1, expected + tolerance); candidate++)
				{
					int support = 0;
					for (int segment = 0; segment < segments; segment++)
					{
						int from = start + (end - start) * segment / segments;
						int to = start + (end - start) * (segment + 1) / segments;
						int margin = Math.Max(1, (to - from) / 5);
						int hits = 0, leading = 0, trailing = 0;
						for (int p = from; p < to; p++)
						{
							if ((horizontal ? pixels[candidate, p] : pixels[p, candidate]) == 0)
								continue;
							hits++;
							if (p < from + margin)
								leading++;
							if (p >= to - margin)
								trailing++;
						}
						// Permit a cursor-sized gap within a segment. Require the line to
						// reach both ends so long edges in the item artwork cannot split it.
						if (hits * 5 < (to - from) * 3 || leading * 2 < margin || trailing * 2 < margin)
						{
							support = 0;
							break;
						}
						support += hits;
					}
					if (support > bestSupport)
					{
						best = candidate;
						bestSupport = support;
					}
				}
				if (best < 0)
					return null;
				dividers[i] = best;
			}
			return dividers;
		}

		private void AddContourIconsFromNormalGrid(System.Drawing.Bitmap image)
		{
			if (_normalGridMask == null || _normalGridMask.Empty())
				return;

			using var contourSource = _normalGridMask.Clone();
			var contours = contourSource.FindContoursAsArray(
				RetrievalModes.List,
				ContourApproximationModes.ApproxSimple
			);
			var scaledSlotSize = (int)ProcessingConfig.ScaledSlotSize;
			var tolerance = Math.Max(3, (int)Math.Ceiling(scaledSlotSize * 0.08));
			var imageBounds = new Rect(0, 0, _image.Width, _image.Height);

			foreach (var contour in contours)
			{
				var rect = Cv2.BoundingRect(contour);
				if (
					!IsSlotAlignedDimension(rect.Width, scaledSlotSize, tolerance)
					|| !IsSlotAlignedDimension(rect.Height, scaledSlotSize, tolerance)
				)
					continue;

				var scaledSlotSizeVec = new Vector2(scaledSlotSize, scaledSlotSize);
				var topLeft = new Vector2(rect.Location) - scaledSlotSizeVec / 8;
				var size = new Vector2(rect.Size) + scaledSlotSizeVec / 4;
				var paddedRect = new Rect(topLeft, size).Intersect(imageBounds);
				if (paddedRect.Width <= 0 || paddedRect.Height <= 0)
					continue;

				topLeft = new Vector2(paddedRect.Location);
				size = new Vector2(paddedRect.Size);
				if (_icons.Any(icon => icon.Position == topLeft && icon.Size == size))
					continue;

				var iconImage = image.Crop(topLeft.X, topLeft.Y, size.X, size.Y);
				_icons.Add(new Icon(
					iconImage,
					topLeft,
					size,
					_config,
					ownsIcon: true,
					slotBounds: GetRelativeSlotBounds(rect, paddedRect.X, paddedRect.Y)
				));
			}
		}

		private static bool IsSlotAlignedDimension(int pixels, int slotSize, int tolerance)
		{
			if (pixels < slotSize - tolerance)
				return false;

			var slots = Math.Max(1, (int)Math.Round(pixels / (double)slotSize));
			return Math.Abs(pixels - slots * slotSize) <= tolerance;
		}

		/// <summary>
		/// Creates the stride-aware fast indexer used by the grid hot path.
		/// </summary>
		/// <remarks>
		/// OpenCvSharp's unsafe indexer skips per-access type and bounds checks, but retains the matrix row steps so it also
		/// works for non-contiguous submatrices. Validate the matrix contract once before entering the pixel loops.
		/// </remarks>
		private static Mat.UnsafeIndexer<byte> GetByteGridIndexer(Mat mat, string name)
		{
			if (mat.Empty() || mat.Dims != 2 || mat.Type() != MatType.CV_8UC1)
			{
				throw new InvalidOperationException(
					$"Inventory {name} must be a non-empty two-dimensional CV_8UC1 matrix."
				);
			}

			return mat.GetUnsafeGenericIndexer<byte>();
		}

		private void SmoothJaggedLines(Mat mat, bool horizontal)
		{
			using var extendedLines = new Mat();
			using var thickenedLines = new Mat();

			var size = (int)(ProcessingConfig.ScaledSlotSize * 2);
			size = size - (size % 2) + 1;
			var extendStructureSize = horizontal ? new[] { 1, size } : new[] { size, 1 };
			using var extendStructure = new Mat(
				extendStructureSize[0],
				extendStructureSize[1],
				MatType.CV_8U,
				Scalar.All(1)
			);

			var thickenStructureSize = horizontal ? new[] { 3, 1 } : new[] { 1, 3 };
			using var thickenStructure = new Mat(
				thickenStructureSize[0],
				thickenStructureSize[1],
				MatType.CV_8U,
				Scalar.All(1)
			);

			Cv2.Dilate(mat, extendedLines, extendStructure, null, 10);
			Cv2.Dilate(mat, thickenedLines, thickenStructure);

			Cv2.BitwiseAnd(extendedLines, thickenedLines, mat);
		}

		private Mat CombineWithoutPeeks(Mat verticalLines, Mat horizontalLines)
		{
			using var holes = new Mat();
			using var vLinesWithHoles = new Mat();
			using var hLinesWithHoles = new Mat();

			Cv2.BitwiseAnd(verticalLines, horizontalLines, holes);
			Cv2.BitwiseXor(verticalLines, holes, vLinesWithHoles);
			Cv2.BitwiseXor(horizontalLines, holes, hLinesWithHoles);

			var scaledSlotSize = (int)(ProcessingConfig.ScaledSlotSize / 2);
			var size = scaledSlotSize - (scaledSlotSize % 2) + 1;

			using var vStructure = new Mat(size, 1, MatType.CV_8U, Scalar.All(1));
			Cv2.Erode(vLinesWithHoles, vLinesWithHoles, vStructure);
			Cv2.Dilate(vLinesWithHoles, vLinesWithHoles, vStructure);

			using var hStructure = new Mat(1, size, MatType.CV_8U, Scalar.All(1));
			Cv2.Erode(hLinesWithHoles, hLinesWithHoles, hStructure);
			Cv2.Dilate(hLinesWithHoles, hLinesWithHoles, hStructure);

			var grid = new Mat();
			Cv2.BitwiseOr(vLinesWithHoles, hLinesWithHoles, grid);
			Cv2.BitwiseOr(grid, holes, grid);
			return grid;
		}

		/// <summary>
		/// If the position at the indexer is part of a rectangle, it will be added to <see cref="_icons"/>
		/// </summary>
		/// <param name="image">Bitmap source used to crop accepted icons</param>
		/// <param name="indexer">Stride-aware byte indexer of the binary grid mat</param>
		/// <param name="rows">Number of rows in the grid</param>
		/// <param name="cols">Number of columns in the grid</param>
		/// <param name="x">X position of the assumed icon</param>
		/// <param name="y">Y position of the assumed icon</param>
		/// <returns><see langword="true"/> if it is a valid icon, else <see langword="false"/></returns>
		private bool TryAddIcon(
			System.Drawing.Bitmap image,
			Mat.UnsafeIndexer<byte> indexer,
			int rows,
			int cols,
			int x,
			int y
		)
		{
			/*
			 * The idea is, that we walk along the most inner
			 * edge of the assumed rectangle. If we do not find
			 * a left turn before reaching the end of our image,
			 * we know that the assumed rectangle was indeed not
			 * a rectangle and we return false.
			 *
			 * There are some optimizations to reduce the amount
			 * of loop iterations down to a minimum
			 */

			Vector2 bottomLeft = null;
			Vector2 bottomRight = null;
			Vector2 topRight = null;
			Vector2 topLeft = null;

			int a,
				b,
				c,
				d,
				e;

			// Go south
			for (a = y; a < rows; a++)
			{
				if (indexer[a, x] == 0x00)
					return false;
				if (indexer[a, x + 1] == 0xFF)
				{
					bottomLeft = new Vector2(x, a);
					break;
				}

				if (!(a + 1 < rows))
					return false;
			}

			// Go east
			for (b = x + 1; b < cols; b++)
			{
				if (indexer[a, b] == 0x00)
					return false;
				if (indexer[a - 1, b] == 0xFF)
				{
					bottomRight = new Vector2(b, a);
					break;
				}

				if (!(b + 1 < cols))
					return false;
			}

			// Go north
			for (c = a - 1; c > 0; c--)
			{
				if (indexer[c, b] == 0x00)
					return false;
				if (indexer[c, b - 1] == 0xFF)
				{
					topRight = new Vector2(b, c);
					break;
				}

				if (!(c - 1 > 0))
					return false;
			}

			// Go west
			for (d = b - 1; d >= x; d--)
			{
				if (indexer[c, d] == 0x00)
					return false;
				if (indexer[c + 1, d] == 0xFF)
				{
					topLeft = new Vector2(d, c);
					break;
				}

				if (!(d - 1 >= x))
					return false;
			}

			// Go south to origin
			for (e = c + 1; e <= y; e++)
			{
				if (indexer[e, d] == 0x00)
					return false;
				if (!(e == y && d == x))
					continue;

				var size = bottomRight - topLeft + Vector2.One;

				var altWidth = topRight.X - bottomLeft.X + 1;
				var altHeight = bottomLeft.Y - topRight.Y + 1;

				if (size != new Vector2(altWidth, altHeight))
					return false;
				if (size == new Vector2(2, 2))
					return false;
				if (_icons.Any(i => i.Position == topLeft))
					return false;

				var slot = new Rect(topLeft, size);
				// Expand the rect by a small bit to make sure the icon is included
				var scaledSlotSize = (int)_config.ProcessingConfig.ScaledSlotSize;
				var scaledSlotSizeVec = new Vector2(scaledSlotSize, scaledSlotSize);
				topLeft -= scaledSlotSizeVec / 8;
				size += scaledSlotSizeVec / 4;

				var icon = image.Crop(topLeft.X, topLeft.Y, size.X, size.Y);
				_icons.Add(new Icon(
					icon,
					topLeft,
					size,
					_config,
					ownsIcon: true,
					slotBounds: GetRelativeSlotBounds(slot, Math.Max(0, topLeft.X), Math.Max(0, topLeft.Y))
				));
				return true;
			}

			return false;
		}

		/// <summary>
		/// Try to locate a icon at a given position
		/// </summary>
		/// <param name="position">Point inside the item in the original image. <see langword="null"/> = center</param>
		/// <returns><see langword="null"/> if the point does not identify a single icon.</returns>
		/// <remarks><see cref="Vector2.Zero"/> corresponds top left corner of the image</remarks>
		public Icon LocateIcon(Vector2 position = null)
		{
			SatisfyState(State.GridParsed);

			if (position == null)
				position = new Vector2(_grid.Size()) / 2;

			return _optimizeHighlighted ? LocateHighlightedOrVerifyNormalSlot(position) : LocateNormalIcon(position);
		}

		private Icon LocateHighlightedOrVerifyNormalSlot(Vector2 position)
		{
			var highlighted = LocateIconHighlighted(position);
			var primary = highlighted ?? LocateWishlistIcon(position);
			if (!ProcessingConfig.IconConfig.UseStaticIcons
				|| ProcessingConfig.IconConfig.ScanMode != Config.Processing.Icon.ScanModes.TemplateMatching)
				return primary;

			if (highlighted != null && CanReadHighlightedLabel(highlighted, position)
				&& highlighted.TryIdentifyInventoryLabel(fast: true))
				return highlighted;
			// A different grid crop can recover a clear label hidden by the hover tint.
			// Require the same slot geometry and confidence as the direct label path
			// before accepting it ahead of an artwork search.
			if (highlighted?.RequiresTemplateLoad() == true
				&& FindNormalSlotWithVerifiedLabel(position, beforeTemplateSearch: true) is { } exact)
				return exact;
			if (primary?.Item != null)
				return primary;
			if (FindNormalSlotWithVerifiedLabel(position, beforeTemplateSearch: false) is { } normal)
				return normal;
			if (primary?.TryIdentifySharedDogtag() == false)
				primary.TryIdentifyBlackDivisionDogtag();
			return primary?.Item != null ? primary : LocateFaintSlot(position) ?? primary;
		}

		private Icon LocateFaintSlot(Vector2 position)
		{
			long started = ProcessingTimings.Start();
			try
			{
				int slotSize = (int)Math.Round(ProcessingConfig.ScaledSlotSize);
				if (slotSize < 4)
					return null;
				int radius = 3 * slotSize;
				var region = new Rect(position.X - radius, position.Y - radius, 2 * radius, 2 * radius)
					.Intersect(new Rect(0, 0, _image.Width, _image.Height));
				if (region.Width < slotSize || region.Height < slotSize)
					return null;
				using var local = new Mat(_image, region);
				using var hsv = local.CvtColor(ColorConversionCodes.BGR2HSV_FULL);
				// Stash dividers can be almost neutral and brighter than the normal grid range.
				using var lines = hsv.InRange(new Scalar(0, 10, 66), new Scalar(255, 66, 122));
				int lineLength = Math.Max(3, slotSize / 2);
				using var horizontalShape = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(lineLength, 1));
				using var verticalShape = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, lineLength));
				using var horizontal = lines.MorphologyEx(MorphTypes.Open, horizontalShape);
				using var vertical = lines.MorphologyEx(MorphTypes.Open, verticalShape);
				using var grid = new Mat();
				Cv2.BitwiseOr(horizontal, vertical, grid);
				using var close = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
				Cv2.MorphologyEx(grid, grid, MorphTypes.Close, close);

				int tolerance = Math.Max(3, (int)Math.Ceiling(slotSize * 0.08));
				var relative = position - new Vector2(region.X, region.Y);
				var slot = grid.FindContoursAsArray(RetrievalModes.List, ContourApproximationModes.ApproxSimple)
					.Select(Cv2.BoundingRect)
					.Where(bounds => Icon.ContainsWishlistPosition(GetRelativeSlotBounds(bounds, 0, 0), relative)
						&& IsSlotAlignedDimension(bounds.Width, slotSize, tolerance)
						&& IsSlotAlignedDimension(bounds.Height, slotSize, tolerance)
						&& HasGridOutline(grid, bounds))
					.OrderBy(bounds => bounds.Width * bounds.Height)
					.FirstOrDefault();
				if (slot.Width == 0 || slot.Height == 0)
					return null;
				slot.X += region.X;
				slot.Y += region.Y;
				int padding = slotSize / 8;
				var icon = CreateSlotIcon(slot, new Rect(
					slot.X - padding, slot.Y - padding, slot.Width + 2 * padding, slot.Height + 2 * padding
				), reconstructedGrid: true);
				if (icon.TryIdentifyInventoryLabel(requireStrongEvidence: true))
					return icon;
				return icon.Item != null && icon.DetectionConfidence >= 0.92f ? icon : null;
			}
			finally
			{
				Timings.RecordSince("inventory.faint_slot_fallback", started);
			}
		}

		private Icon FindNormalSlotWithVerifiedLabel(Vector2 position, bool beforeTemplateSearch)
		{
			// Hover and wishlist colors can both be absent. Reuse the normal grid for geometry,
			// but require the clicked slot's exact label before trusting that alternate crop.
			long started = ProcessingTimings.Start();
			try
			{
				_normalFallback ??= new Inventory(
					new Mat(_image, new Rect(0, 0, _image.Width, _image.Height)), _config, optimizeHighlighted: false
				);
				_normalFallback.SatisfyState(State.GridParsed);
				var normal = _normalFallback.FindNormalSlot(position);
				if (normal is null || (beforeTemplateSearch && !CanReadHighlightedLabel(normal, position)))
					return null;
				return normal.TryIdentifyInventoryLabel(requireStrongEvidence: beforeTemplateSearch) ? normal : null;
			}
			finally
			{
				Timings.RecordSince(beforeTemplateSearch ? "inventory.normal_label_fast" : "inventory.normal_label_fallback", started);
			}
		}

		private bool CanReadHighlightedLabel(Icon highlighted, Vector2 position)
		{
			var slot = highlighted.InventoryBounds;
			int slotSize = (int)ProcessingConfig.ScaledSlotSize;
			if (slotSize < 4 || !Icon.ContainsWishlistPosition(slot, position))
				return false;
			int tolerance = Math.Max(3, (int)Math.Ceiling(slotSize * 0.08));
			return IsSlotAlignedDimension(slot.Width, slotSize, tolerance)
				&& IsSlotAlignedDimension(slot.Height, slotSize, tolerance);
		}

		private Icon LocateNormalIcon(Vector2 position)
		{
			if (Logger.DebugImagesEnabled)
			{
				Logger.LogDebugMat(_grid, "inventory/_grid");

				using var debugGrid = _grid.CvtColor(ColorConversionCodes.GRAY2BGR);
				for (var i = 0; i < _icons.Count; i++)
				{
					var icon = _icons[i];
					var color = Scalar.RandomColor();
					for (var j = 0; j <= 20; j++)
					{
						var inc = Vector2.One * j;
						var rect = new Rect(icon.Position + inc, icon.Size - inc * 2);
						debugGrid.Rectangle(rect, color.Mul(new Scalar(j / 20f, j / 20f, j / 20f)));
					}
				}
				Logger.LogDebugMat(debugGrid, "inventory/iconRects");
			}

			return FindNormalSlot(position, wishlistWhenMissing: true);
		}

		private Icon FindNormalSlot(Vector2 position, bool wishlistWhenMissing = false)
		{
			Icon matchingIcon = null;
			foreach (Icon icon in _icons)
			{
				if (!icon.ContainsInventoryPosition(position))
					continue;
				// Border pixels can belong to multiple detected rectangles.
				if (matchingIcon != null)
					return null;
				matchingIcon = icon;
			}
			return matchingIcon ?? (wishlistWhenMissing ? LocateWishlistIcon(position) : null);
		}

		private Icon LocateWishlistIcon(Vector2 position)
		{
			int slotSize = (int)ProcessingConfig.ScaledSlotSize;
			if (slotSize < 4)
				return null;

			var settings = ProcessingConfig.InventoryConfig;
			var (minHue, minSaturation, minValue) = settings.MinGridColor;
			var (maxHue, maxSaturation, maxValue) = settings.MaxGridColor;
			using var hsv = _image.CvtColor(ColorConversionCodes.BGR2HSV_FULL);
			using var outline = hsv.InRange(
				new Scalar(minHue, minSaturation, minValue),
				new Scalar(maxHue, maxSaturation, maxValue)
			);
			// The wishlist tint can cover only some edges of a slot and can change under the cursor.
			using var tinted = GetTintedGridMask(hsv);
			using var bright = hsv.InRange(new Scalar(125, 68, 165), new Scalar(142, 158, 255));
			Cv2.BitwiseOr(tinted, bright, tinted);
			Cv2.BitwiseOr(outline, tinted, outline);
			using var close = new Mat(3, 3, MatType.CV_8U, Scalar.All(1));
			Cv2.MorphologyEx(outline, outline, MorphTypes.Close, close);

			int tolerance = Math.Max(3, (int)Math.Ceiling(slotSize * 0.08));
			Rect? selected = null;
			foreach (var contour in outline.FindContoursAsArray(RetrievalModes.List, ContourApproximationModes.ApproxSimple))
			{
				var slot = Cv2.BoundingRect(contour);
				// Reject clicks on the outline, which may be shared with another item.
				if (!Icon.ContainsWishlistPosition(GetRelativeSlotBounds(slot, 0, 0), position)
					|| !IsSlotAlignedDimension(slot.Width, slotSize, tolerance)
					|| !IsSlotAlignedDimension(slot.Height, slotSize, tolerance)
					|| (selected.HasValue && slot.Width * slot.Height >= selected.Value.Width * selected.Value.Height)
					|| !HasGridOutline(outline, slot)
					|| !HasWishlistEdge(tinted, slot))
					continue;
				selected = slot;
			}

			if (!selected.HasValue)
				return null;
			var bounds = selected.Value;
			int padding = slotSize / 8;
			return CreateSlotIcon(bounds, new Rect(
				bounds.X - padding, bounds.Y - padding, bounds.Width + 2 * padding, bounds.Height + 2 * padding
			), wishlistBorder: true);
		}

		private static Mat GetTintedGridMask(Mat hsv) =>
			hsv.InRange(new Scalar(136, 49, 88), new Scalar(156, 124, 138));

		private static bool HasWishlistEdge(Mat mask, Rect slot)
		{
			return HasEdge(mask, slot, horizontal: true, trailing: false)
				|| HasEdge(mask, slot, horizontal: true, trailing: true)
				|| HasEdge(mask, slot, horizontal: false, trailing: false)
				|| HasEdge(mask, slot, horizontal: false, trailing: true);
		}

		private static bool HasGridOutline(Mat mask, Rect slot) =>
			HasEdge(mask, slot, horizontal: true, trailing: false)
			&& HasEdge(mask, slot, horizontal: true, trailing: true)
			&& HasEdge(mask, slot, horizontal: false, trailing: false)
			&& HasEdge(mask, slot, horizontal: false, trailing: true);

		private static bool HasEdge(Mat mask, Rect slot, bool horizontal, bool trailing)
		{
			const int thickness = 3;
			var band = horizontal
				? new Rect(slot.X, trailing ? slot.Bottom - thickness : slot.Y, slot.Width, thickness)
				: new Rect(trailing ? slot.Right - thickness : slot.X, slot.Y, thickness, slot.Height);
			using var edge = new Mat(mask, band);
			return Cv2.CountNonZero(edge) >= (horizontal ? slot.Width : slot.Height) / 2;
		}

		private Icon LocateIconHighlighted(Vector2 position)
		{
			if (_boundingBoxes.Count == 0)
				return null;

			for (var i = 0; i < _boundingBoxes.Count; i++)
			{
			var slot = _boundingBoxes[i];
			var bb = slot;
				if (!bb.Contains(position))
					continue;

				// Compensate more in height as the top and bottom text often interfere
				var scaledSlotSize = (int)_config.ProcessingConfig.ScaledSlotSize;
				bb.X -= scaledSlotSize / 8;
				bb.Y -= scaledSlotSize / 4;
				bb.Width += scaledSlotSize / 4;
				bb.Height += scaledSlotSize / 2;

			if (Logger.DebugImagesEnabled)
				{
					using var debugMat = _image.Clone();
					debugMat.Rectangle(bb, new(255, 128, 0));
					Logger.LogDebugMat(debugMat, "inventory/icon");
				}

				return CreateSlotIcon(slot, bb);
			}
			return null;
		}

		private Icon CreateSlotIcon(Rect slot, Rect bb, bool wishlistBorder = false, bool reconstructedGrid = false)
		{
			var iconPosition = new Vector2(bb.X, bb.Y);
			var iconSize = new Vector2(bb.Width, bb.Height);
			var existingIcon = _icons.FirstOrDefault(icon =>
				icon.Position == iconPosition && icon.Size == iconSize
			);
			if (existingIcon != null)
				return existingIcon;

			// Convert only the (clamped) icon region instead of the whole capture.
			var region = bb.Intersect(new Rect(0, 0, _image.Width, _image.Height));
			if (region.Width <= 0 || region.Height <= 0)
				throw new ArgumentOutOfRangeException(nameof(bb), "The icon region does not intersect the image.");
			using var sourceRegion = new Mat(_image, region);
			using var regionMat = sourceRegion.Clone();
			var iconImage = regionMat.ToBitmap();
			var icon = new Icon(
				iconImage,
				iconPosition,
				iconSize,
				_config,
				ownsIcon: true,
				slotBounds: GetRelativeSlotBounds(slot, region.X, region.Y),
				wishlistBorder: wishlistBorder,
				reconstructedGrid: reconstructedGrid
			);
			_icons.Add(icon);
			return icon;
		}

	private static System.Drawing.Rectangle GetRelativeSlotBounds(Rect slot, int cropX, int cropY) =>
		new(slot.X - cropX, slot.Y - cropY, slot.Width, slot.Height);

		/// <summary>
		/// Inventory destructor
		/// </summary>
		public void Dispose()
		{
			if (_disposed)
				return;

			foreach (Icon icon in _icons)
				icon.Dispose();
			_normalFallback?.Dispose();
			_image.Dispose();
			_normalGridMask?.Dispose();
			_grid?.Dispose();
			_vertGrid?.Dispose();
			_disposed = true;
			GC.SuppressFinalize(this);
		}
	}
}
