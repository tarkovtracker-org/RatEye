using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using RatStash;
using Tesseract;

namespace RatEye.Processing
{
	/// <summary>
	/// Represents an icon in the inventory
	/// </summary>
	public class Icon : IDisposable
	{
		private const float OcrVerificationThreshold = 0.7f;
		private const float InventoryOcrVerificationThreshold = 0.85f;
		private const float OneCellOcrVerificationThreshold = 0.95f;
		private const float StrongTemplateConfidence = 0.8f;
		private const float MinimumOcrConfidenceForOverride = 0.75f;
		private const double MinimumFaintSlotTemplateConfidence = 0.92;
		private const float MinimumSharedDogtagConfidence = 0.9f;
		private const float MinimumBlackDivisionLabelConfidence = 0.85f;
		private const double MinimumDogtagArtworkConfidence = 0.72;
		private const double MinimumDogtagArtworkLead = 0.08;
		private const string GenericDogtagId = "customdogtags12345678910";
		private static readonly Regex OcrShortNameSanitizer = new(@"[^\p{L}\p{N} \-.]");

		private readonly Config _config;
		private readonly Bitmap _icon;
		private readonly bool _ownsIcon;
		private readonly Rectangle? _slotBounds;
		private readonly bool _wishlistBorder;
		private readonly bool _reconstructedGrid;
		private Bitmap _scaledIcon;
		private Item _item;
		private ItemExtraInfo _itemExtraInfo;
		private double _bestTemplateConfidence;
		private string _bestTemplateItemId;
		private Dictionary<string, (Item Item, Vector2 Position, bool Rotated)> _tiedTemplates;
		private Item _sharedDogtagCandidate;
		private bool _wishlistDogtagArtworkChecked;
		private float _detectionConfidence;
		private Vector2 _itemPosition;
		private bool _rotated;
		private string _ocrTitle = "";
		private bool _disposed;

		/// <summary>
		/// Elapsed processing time recorded for this icon.
		/// </summary>
		public ProcessingTimings Timings { get; } = new ProcessingTimings();

		private Config.Processing ProcessingConfig => _config.ProcessingConfig;
		private Config.Path PathConfig => _config.PathConfig;
		private Config.Processing.Icon IconConfig => ProcessingConfig.IconConfig;

		/// <summary>
		/// Sync object to synchronize control flow of multiple threads
		/// </summary>
		private readonly object _sync = new();

		/// <summary>
		/// Top-left of the icon capture, including padding around the item.
		/// </summary>
		public Vector2 Position { get; }

		internal bool ContainsInventoryPosition(Vector2 position)
		{
			Rectangle bounds = InventoryBounds;
			if (_wishlistBorder)
				return ContainsWishlistPosition(bounds, position);
			if (_reconstructedGrid && !bounds.IsEmpty)
			{
				// Both adjacent slots own the divider for hit testing. Keep the OCR crop unchanged.
				bounds.Width++;
				bounds.Height++;
			}
			return bounds.Contains(position.X, position.Y);
		}

		internal static bool ContainsWishlistPosition(Rectangle bounds, Vector2 position) =>
			Rectangle.Inflate(bounds, -1, -1).Contains(position.X, position.Y);

		internal Rectangle InventoryBounds => _slotBounds is Rectangle slot
			? new Rectangle(slot.X + Math.Max(0, Position.X), slot.Y + Math.Max(0, Position.Y), slot.Width, slot.Height)
			: Rectangle.Empty;

		/// <summary>
		/// Size of the icon image, measured in pixel
		/// </summary>
		/// <remarks>
		/// This might not be the exact size of the item and does not account for rotation
		/// </remarks>
		public Vector2 Size { get; }

		/// <summary>
		/// Size of the item, measured in pixels
		/// </summary>
		public Vector2 ItemSize
		{
			get
			{
				var size = IconSlotSize();
				size.X = (int)(size.X * ProcessingConfig.ScaledSlotSize);
				size.Y = (int)(size.Y * ProcessingConfig.ScaledSlotSize);
				return size;
			}
		}

		/// <summary>
		/// The detected item
		/// </summary>
		public Item Item
		{
			get
			{
				SatisfyState(State.Scanned);
				return _item;
			}
		}

		/// <summary>
		/// The detected item extra info
		/// </summary>
		public ItemExtraInfo ItemExtraInfo
		{
			get
			{
				SatisfyState(State.Scanned);
				return _itemExtraInfo;
			}
		}

		/// <summary>
		/// The path to the icon of the detected item
		/// </summary>
		public string IconPath =>
			Item == null
				? null
				: _config.IconManager.GetIconPath(Item);

		/// <summary>
		/// Confidence with which the <see cref="Item"/> was detected/>
		/// </summary>
		public float DetectionConfidence
		{
			get
			{
				SatisfyState(State.Scanned);
				return _detectionConfidence;
			}
		}

		/// <summary>
		/// The exact position of the item
		/// </summary>
		public Vector2 ItemPosition
		{
			get
			{
				SatisfyState(State.Scanned);
				return _itemPosition;
			}
		}

		/// <summary>
		/// <see langword="true"/> if the icon is rotated
		/// </summary>
		public bool Rotated
		{
			get
			{
				SatisfyState(State.Scanned);
				return _rotated;
			}
		}

		internal Icon(
			Bitmap icon,
			Vector2 position,
			Vector2 size,
			Config config,
			bool ownsIcon,
			Rectangle? slotBounds = null,
			bool wishlistBorder = false,
			bool reconstructedGrid = false
		)
		{
			_config = config;
			_icon = icon;
			_ownsIcon = ownsIcon;
			_slotBounds = slotBounds;
			_wishlistBorder = wishlistBorder;
			_reconstructedGrid = reconstructedGrid;
			Position = position;
			Size = size;
		}

		private enum State
		{
			Default,
			Rescaled,
			Scanned,
		}

		private State _currentState = State.Default;
		private bool _hasStrongInventoryLabel;

		private void SatisfyState(State targetState)
		{
			while (_currentState < targetState)
			{
				switch (_currentState + 1)
				{
					case State.Default:
						break;
					case State.Rescaled:
						RescaleIcon();
						break;
					case State.Scanned:
						if (_wishlistBorder)
							VerifyLowConfidenceTemplateMatchWithOcr();
						else if (
							IconConfig.ScanMode == Config.Processing.Icon.ScanModes.TemplateMatching
						)
						{
							TemplateMatch();
							if (IconConfig.ScanRotatedIcons)
								TemplateMatch(true);
							VerifyLowConfidenceTemplateMatchWithOcr();
							if (_tiedTemplates != null)
							{
								// No evidence distinguished the remaining best candidates.
								_sharedDogtagCandidate = FindSharedDogtagCandidate();
								ClearTemplateMatch();
							}
						}
						else if (IconConfig.ScanMode == Config.Processing.Icon.ScanModes.OCR)
							OCR();
						break;
					default:
						throw new InvalidOperationException("Cannot satisfy unknown state.");
				}

				_currentState++;
			}
		}

		private void RescaleIcon()
		{
			long started = ProcessingTimings.Start();
			Logger.LogDebugBitmap(_icon, "icon/_icon");
			var mul = IconConfig.ScanMode == Config.Processing.Icon.ScanModes.OCR ? 2 : 1;
			_scaledIcon = _icon.Rescale(ProcessingConfig.InverseScale * mul);
			Logger.LogDebugBitmap(_scaledIcon, "icon/_scaledIcon");
			Timings.RecordSince("icon.rescale", started);
		}

		private void TemplateMatch(bool rotated = false)
		{
			long started = ProcessingTimings.Start();
			SatisfyState(State.Rescaled);

			// NOTE The source image is scaled hence all outgoing pixel values need to be adjusted accordingly
			using var source = _scaledIcon.ToMat();
			if (source.Channels() == 4)
				Cv2.CvtColor(source, source, ColorConversionCodes.BGRA2BGR);
			if (rotated)
				Cv2.Rotate(source, source, RotateFlags.Rotate90Counterclockwise);

			Logger.LogDebugMat(source, "icon/source");

			if (!IconConfig.UseStaticIcons)
			{
				throw new InvalidOperationException(
					"No icons for template matching can be used."
						+ nameof(IconConfig.UseStaticIcons)
						+ " is false."
				);
			}

			var iconManager = _config.IconManager;
			var iconSlotSize = IconSlotSize();
			var slotSize = rotated ? new Vector2(iconSlotSize.Y, iconSlotSize.X) : iconSlotSize;
			long loadStarted = ProcessingTimings.Start();
			iconManager.EnsureStaticIconsLoaded(slotSize);
			Timings.RecordSince(rotated ? "icon.template_load_rotated" : "icon.template_load", loadStarted);
			iconManager.StaticIconsLock.EnterReadLock();
			try
			{
				if (iconManager.StaticIcons.TryGetValue(slotSize, out var icons))
				{
					long searchStarted = ProcessingTimings.Start();
					var (confidence, matches) = FindBestTemplates(source, icons);
					Timings.RecordSince(rotated ? "icon.template_search_rotated" : "icon.template_search", searchStarted);
					if (confidence >= _bestTemplateConfidence)
					{
						foreach (var (key, position) in matches)
						{
							Item item = iconManager.GetItem(key);
							if (item != null)
								RecordTemplateMatch(
									item, confidence, MapTemplatePosition(position, icons[key].Rows, rotated), rotated
								);
						}
					}
				}
			}
			finally
			{
				iconManager.StaticIconsLock.ExitReadLock();
			}

			Timings.RecordSince(
				rotated ? "icon.template_match_rotated" : "icon.template_match",
				started
			);
		}

		private Vector2 MapTemplatePosition(Vector2 position, int templateHeight, bool rotated)
		{
			// A 90-degree counter-clockwise rotation maps an original pixel (x, y) to
			// (y, W - 1 - x), so the inverse origin includes the template height.
			Vector2 unrotatedPosition = rotated
				? new Vector2(_scaledIcon.Width - position.Y - templateHeight, position.X)
				: position;
			float scale = _config.ProcessingConfig.Scale;
			return new Vector2(
				(int)Math.Round(unrotatedPosition.X * scale),
				(int)Math.Round(unrotatedPosition.Y * scale)
			);
		}

		private void RecordTemplateMatch(Item item, double confidence, Vector2 position, bool rotated)
		{
			if (confidence > _bestTemplateConfidence)
			{
				_bestTemplateConfidence = confidence;
				_bestTemplateItemId = item.Id;
				_detectionConfidence = (float)confidence;
				_tiedTemplates = null;
				_item = item;
				_itemExtraInfo = null;
				_itemPosition = position;
				_rotated = rotated;
			}
			else if (item.Id != _item.Id)
			{
				_tiedTemplates ??= new Dictionary<string, (Item, Vector2, bool)>(StringComparer.Ordinal)
				{
					[_item.Id] = (_item, _itemPosition, _rotated),
				};
				if (!_tiedTemplates.ContainsKey(item.Id))
					_tiedTemplates.Add(item.Id, (item, position, rotated));
			}
		}

		private Item FindSharedDogtagCandidate()
		{
			if (!_slotBounds.HasValue || IconSlotSize() != Vector2.One
				|| _detectionConfidence < MinimumSharedDogtagConfidence || _tiedTemplates?.Count != 2)
				return null;
			var bear = _tiedTemplates.Values.FirstOrDefault(candidate => candidate.Item.Name == "Dogtag BEAR");
			var usec = _tiedTemplates.Values.FirstOrDefault(candidate => candidate.Item.Name == "Dogtag USEC");
			if (bear.Item == null || usec.Item == null
				|| bear.Position != usec.Position || bear.Rotated != usec.Rotated
				|| !_config.IconManager.ShareStaticIconArtwork(bear.Item, usec.Item))
				return null;

			// Identical templates establish the dogtag family. The catalog has a generic
			// entry for that family when the artwork cannot establish a faction.
			return _config.RatStashDB.GetItem(GenericDogtagId);
		}

		internal bool TryIdentifySharedDogtag()
		{
			if (_item != null || IconSlotSize() != Vector2.One
				|| (_wishlistBorder ? _wishlistDogtagArtworkChecked : _sharedDogtagCandidate == null)
				|| !HasDogtagLevel())
				return false;
			if (_wishlistBorder)
			{
				// The outline path normally uses OCR alone. A visible level justifies
				// one upright template search for a tag with shared faction artwork.
				_wishlistDogtagArtworkChecked = true;
				try
				{
					TemplateMatch();
					_sharedDogtagCandidate = FindSharedDogtagCandidate();
				}
				finally
				{
					ClearTemplateMatch();
				}
			}
			if (_sharedDogtagCandidate == null)
				return false;
			_item = _sharedDogtagCandidate;
			_detectionConfidence = (float)_bestTemplateConfidence;
			AnchorToInventorySlot();
			return true;
		}

		internal void TryIdentifyBlackDivisionDogtag()
		{
			if (_item != null || !_wishlistBorder || IconSlotSize() != Vector2.One
				|| !HasRequiredTrainedData(GetTesseractLanguage()))
				return;
			long started = ProcessingTimings.Start();
			try
			{
				using var title = GetVerificationTitle(compact: true);
				if (title == null || NormalizeOcrShortName(ReadVerificationTitle(
					title, MinimumBlackDivisionLabelConfidence, scaleGrayscale: true)) != "bd")
					return;

				// Check all one-cell items with the observed label, including the keycard.
				using var bitmap = _scaledIcon.ToMat();
				using var source = bitmap.Channels() == 4 ? bitmap.CvtColor(ColorConversionCodes.BGRA2BGR) : bitmap.Clone();
				var candidates = _config.RatStashDB.GetItems(item =>
					NormalizeOcrShortName(item.ShortName) == "bd" && new Vector2(item.GetSlotSize()) == Vector2.One
				);
				Item best = null;
				double bestScore = double.NegativeInfinity;
				double runnerUp = double.NegativeInfinity;
				foreach (var candidate in candidates)
				{
					// Use the lower artwork to distinguish the red, green, and ferrum designs.
					double score = ScoreOpaqueArtwork(
						source, _config.IconManager.GetIconPath(candidate), topFraction: 0.58, bottomFraction: 1
					);
					if (double.IsNaN(score) || double.IsInfinity(score))
						return;
					if (score > bestScore)
					{
						runnerUp = bestScore;
						bestScore = score;
						best = candidate;
					}
					else if (score > runnerUp)
						runnerUp = score;
				}

				if (!IsDistinctBlackDivisionDogtag(best, bestScore, runnerUp))
					return;
				_item = best;
				_detectionConfidence = (float)bestScore;
				AnchorToInventorySlot();
			}
			finally
			{
				Timings.RecordSince("icon.bd_dogtag_artwork", started);
			}
		}

		private static double ScoreOpaqueArtwork(
			Mat source, string path, double topFraction, double bottomFraction, bool rotated = false
		)
		{
			if (string.IsNullOrEmpty(path))
				return double.NaN;
			using var artwork = Cv2.ImRead(path, ImreadModes.Unchanged);
			if (artwork.Empty() || artwork.Channels() != 4)
				return double.NaN;
			// TemplateMatch undoes a clockwise slot rotation; here orient the artwork
			// instead, so the mask still excludes the top and bottom of the visible slot.
			if (rotated)
				Cv2.Rotate(artwork, artwork, RotateFlags.Rotate90Clockwise);
			// A template larger than the padded crop cannot represent this slot.
			if (artwork.Width > source.Width || artwork.Height > source.Height)
				return double.NegativeInfinity;
			using var alpha = new Mat();
			Cv2.ExtractChannel(artwork, alpha, 3);
			using var mask = alpha.Threshold(200, 255, ThresholdTypes.Binary);
			int top = (int)Math.Round(artwork.Height * topFraction);
			int bottom = (int)Math.Round(artwork.Height * bottomFraction);
			mask.Rectangle(new OpenCvSharp.Rect(0, 0, mask.Width, top), Scalar.Black, -1);
			if (bottom < mask.Height)
				mask.Rectangle(new OpenCvSharp.Rect(0, bottom, mask.Width, mask.Height - bottom), Scalar.Black, -1);
			if (Cv2.CountNonZero(mask) == 0)
				return double.NaN;
			using var color = artwork.CvtColor(ColorConversionCodes.BGRA2BGR);
			using var scores = new Mat();
			Cv2.MatchTemplate(source, color, scores, TemplateMatchModes.CCoeffNormed, mask);
			scores.MinMaxLoc(out _, out double score, out _, out _);
			return score;
		}

		internal static bool IsDistinctBlackDivisionDogtag(Item item, double score, double runnerUp) =>
			item?.Name?.StartsWith("BD dogtag ", StringComparison.Ordinal) == true
			&& !double.IsInfinity(runnerUp) && score >= MinimumDogtagArtworkConfidence
			&& score - runnerUp >= MinimumDogtagArtworkLead;

		private void AnchorToInventorySlot()
		{
			var bounds = InventoryBounds;
			_itemPosition = new Vector2(bounds.Left, bounds.Top) - Position;
		}

		private void ClearTemplateMatch()
		{
			_item = null;
			_bestTemplateItemId = null;
			_detectionConfidence = 0;
			_itemPosition = Vector2.Zero;
			_rotated = false;
			_tiedTemplates = null;
		}

		private bool HasDogtagLevel()
		{
			if (_slotBounds is not Rectangle slot || !HasRequiredTrainedData(GetTesseractLanguage()))
				return false;
			int inset = Math.Max(1, (int)Math.Round(ProcessingConfig.Scale));
			int height = (int)Math.Round(slot.Height * 0.19);
			int width = (int)Math.Round(slot.Width * 0.30);
			var region = new Rectangle(slot.Left + inset, slot.Bottom - inset - height, width, height);
			if (width < 2 || height < 2 || !new Rectangle(0, 0, _icon.Width, _icon.Height).Contains(region))
				return false;
			using var level = _icon.Crop(region.X, region.Y, region.Width, region.Height);
			string text = ReadVerificationTitle(level, MinimumOcrConfidenceForOverride, scaleGrayscale: true).Trim();
			return (text.Length is 1 or 2) && text[0] != '0' && text.All(character => character is >= '0' and <= '9');
		}

		private (double Confidence, List<(string Key, Vector2 Position)> Matches) FindBestTemplates(
			Mat source,
			Dictionary<string, Mat> icons
		)
		{
			double bestConfidence = 0;
			var bestMatches = new List<(string, Vector2)>();

			Parallel.ForEach(
				icons,
				icon =>
				{
					if (source.Width < icon.Value.Width || source.Height < icon.Value.Height)
						return;
					using var matches = source.MatchTemplate(icon.Value, TemplateMatchModes.SqDiffNormed);
					matches.MinMaxLoc(out var distance, out _, out var position, out _);
					double confidence = 1 - distance;
					if (!(confidence > 0))
						return;

					lock (_sync)
					{
						if (confidence > bestConfidence)
						{
							bestConfidence = confidence;
							bestMatches.Clear();
						}
						if (confidence == bestConfidence)
							bestMatches.Add((icon.Key, new Vector2(position)));
					}
				}
			);

			return (bestConfidence, bestMatches);
		}

		/// <summary>
		/// Converts the pixel unit of the icon into the slot unit
		/// </summary>
		/// <returns>Slot size of the icon</returns>
		private Vector2 IconSlotSize()
		{
			// Use converter class to round to nearest int instead of always rounding down
			var x = (Size.X - 1) / ProcessingConfig.ScaledSlotSize;
			var y = (Size.Y - 1) / ProcessingConfig.ScaledSlotSize;
			return new Vector2((int)x, (int)y);
		}

		internal bool RequiresTemplateLoad()
		{
			var slotSize = IconSlotSize();
			var iconManager = _config.IconManager;
			return !iconManager.HasCurrentStaticIconSize(slotSize)
				|| (IconConfig.ScanRotatedIcons && !iconManager.HasCurrentStaticIconSize(slotSize.Flipped));
		}

		/// <summary>
		/// Perform optical character recognition on the scaled icon image.
		/// </summary>
		private void OCR()
		{
			var topCutoff = 0;
			var leftCutoff = 4;

			// Setup tesseract
			using var scaledIconMat = _scaledIcon.ToMat();
			Logger.LogDebugMat(scaledIconMat);
			using var topText = _scaledIcon.Crop(
				leftCutoff,
				topCutoff,
				_scaledIcon.Width - leftCutoff,
				24
			);
			using var topTextMat = topText.ToMat();

			// Gray scale image
			//Logger.LogDebug("Gray scaling...");
			//var cvu83 = topTextMat.CvtColor(ColorConversionCodes.BGR2GRAY, 1);
			//Logger.LogDebugMat(cvu83);

			// Binarize image
			//Logger.LogDebug("Binarizing...");
			//cvu83 = cvu83.Threshold(120, 255, ThresholdTypes.BinaryInv);
			//Logger.LogDebugMat(cvu83);

			using var hsv = topTextMat.CvtColor(ColorConversionCodes.BGR2HSV_FULL);
			using var colorFilter = hsv.InRange(
				new Scalar(93 * (255f / 180f), 16, 97),
				new Scalar(113 * (255f / 180f), 24, 217)
			);

			using var morphologyStructure = new Mat(2, 2, MatType.CV_8U, Scalar.All(1));
			Cv2.MorphologyEx(colorFilter, colorFilter, MorphTypes.Close, morphologyStructure);
			Cv2.BitwiseNot(colorFilter, colorFilter);
			Logger.LogDebugMat(colorFilter);

			using var filteredBitmap = colorFilter.ToBitmap();
			Bitmap final = filteredBitmap.Rescale(2);
			try
			{
				Logger.LogDebugBitmap(final);

				// Convert to Pix
				using var pix = PixConverter.ToPix(final);

				// OCR
				Logger.LogDebug("Applying OCR...");
				string text;
				lock (IconConfig.TesseractSync)
				{
					using var result = GetTesseractEngineUnsafe().Process(pix);
					text = result.GetText();
					foreach (
						var region in result.GetSegmentedRegions(PageIteratorLevel.TextLine)
					)
					{
						Logger.LogDebug("TEXT: " + region);
					}
				}
				Logger.LogDebugMat(topTextMat, "lalalla");

				_itemPosition = Vector2.Zero;
				_ocrTitle = OcrShortNameSanitizer
					.Replace(text.CyrillicToLatin().Trim(), "")
					.Trim();
				Logger.LogDebug("Read: " + _ocrTitle);
				SetOCRItem();
			}
			finally
			{
				if (!ReferenceEquals(final, filteredBitmap))
					final.Dispose();
			}
		}

		internal bool TryIdentifyInventoryLabel(bool fast = false, bool requireStrongEvidence = false)
		{
			if (_currentState == State.Scanned)
				return _item != null && (!requireStrongEvidence || _hasStrongInventoryLabel);
			VerifyLowConfidenceTemplateMatchWithOcr(
				anchorToInventorySlot: true, fastInventoryLabel: fast, requireStrongEvidence: requireStrongEvidence
			);
			if (_item == null)
				return false;
			_hasStrongInventoryLabel = fast || requireStrongEvidence;
			_currentState = State.Scanned;
			return true;
		}

		internal bool TryIdentifyFaintSlot()
		{
			if (TryIdentifyInventoryLabel(requireStrongEvidence: true))
				return true;

			SatisfyState(State.Scanned);
			// OCR can change the item or raise DetectionConfidence without strengthening the artwork match.
			return _item != null && _item.Id == _bestTemplateItemId && _bestTemplateConfidence >= MinimumFaintSlotTemplateConfidence;
		}

		private void VerifyLowConfidenceTemplateMatchWithOcr(
			bool anchorToInventorySlot = false, bool fastInventoryLabel = false, bool requireStrongEvidence = false
		)
		{
			// With a located slot, OCR can read the full label without including adjoining items.
			float threshold = _slotBounds.HasValue
				? InventoryOcrVerificationThreshold
				: OcrVerificationThreshold;
			// Plain hover backgrounds can inflate a one-cell template score. Keep checking
			// the label for these common slot sizes even after a plausible artwork match.
			bool verifyOneCellTitle = _slotBounds.HasValue && IconSlotSize() == Vector2.One
				&& _detectionConfidence >= threshold && _detectionConfidence < OneCellOcrVerificationThreshold;
			if (_tiedTemplates == null && _detectionConfidence >= threshold && !verifyOneCellTitle)
				return;

			var tesseractLanguage = GetTesseractLanguage();
			if (!HasRequiredTrainedData(tesseractLanguage))
				return;

			long started = ProcessingTimings.Start();
			try
			{
				var slotSize = IconSlotSize();
				var slotItems = _config.RatStashDB.GetItems(item =>
				{
					var size = new Vector2(item.GetSlotSize());
					return size == slotSize || size == slotSize.Flipped;
				});
				var items = _tiedTemplates?.Values.Select(candidate => candidate.Item) ?? slotItems;
				using Bitmap title = GetVerificationTitle();
				// A blue outline can locate a slot without supporting a reliable comparison
				// to the template backgrounds. Accept that fallback only on exact label evidence.
				float minimumOcrConfidence = requireStrongEvidence || _wishlistBorder || _tiedTemplates != null || _detectionConfidence >= StrongTemplateConfidence
					? MinimumOcrConfidenceForOverride
					: 0f;
				if (fastInventoryLabel && title == null)
					return;
				var verifiedItem = fastInventoryLabel
					? FindVerifiedShortName(items, ReadVerificationTitle(title, MinimumOcrConfidenceForOverride))
					: VerifyTitle(items, title, minimumOcrConfidence,
						readRightAlignedLabel: (anchorToInventorySlot || verifyOneCellTitle) && slotSize == Vector2.One
					);
				if (verifiedItem == null && anchorToInventorySlot && !fastInventoryLabel && slotSize.X > 1)
				{
					// A long right-aligned name can extend beyond the compact crop, while
					// artwork on the left of the full crop can overwhelm OCR.
					using var wideTitle = GetVerificationTitle(compact: true, compactSlotWidth: 1.25f);
					if (wideTitle != null)
						verifiedItem = FindVerifiedShortName(items, ReadVerificationTitle(
							wideTitle, MinimumOcrConfidenceForOverride, scaleGrayscale: true, threshold: 150
						));
				}
				if (verifiedItem == null)
					return;

				bool labelOverridesTemplate = verifyOneCellTitle && _item?.Id != verifiedItem.Id;
				_item = verifiedItem;
				_itemExtraInfo = null;
				_detectionConfidence = 1;
				if ((anchorToInventorySlot || _wishlistBorder || labelOverridesTemplate) && _slotBounds.HasValue)
				{
					// The outline locates the slot. Convert its capture coordinates
					// to the padded crop's origin, including crops clipped at an image edge.
					AnchorToInventorySlot();
				}
				else
					_itemPosition ??= Vector2.Zero;
				_rotated = new Vector2(verifiedItem.GetSlotSize()) != slotSize;
				if (_tiedTemplates != null)
				{
					var match = _tiedTemplates[verifiedItem.Id];
					_bestTemplateItemId = verifiedItem.Id;
					_itemPosition = match.Position;
					_rotated = match.Rotated;
					_tiedTemplates = null;
				}
				Logger.LogDebug(
					$"Verified inventory item '{verifiedItem.ShortName}' using its label."
				);
			}
			finally
			{
				Timings.RecordSince(fastInventoryLabel ? "icon.exact_label_fast" : "icon.ocr_verify", started);
			}
		}

		private Item VerifyTitle(
			IEnumerable<Item> items, Bitmap title, float minimumOcrConfidence, bool readRightAlignedLabel
		)
		{
			var verified = title == null
				? null
				: FindVerifiedShortName(items, ReadVerificationTitle(title, minimumOcrConfidence));
			if (verified != null || !_slotBounds.HasValue)
				return verified;

			using Bitmap compactTitle = GetVerificationTitle(compact: true);
			if (compactTitle == null)
				return null;
			verified = FindVerifiedShortName(items, ReadVerificationTitle(compactTitle, minimumOcrConfidence))
				// Small glyphs can lose strokes when thresholded at capture resolution.
				?? FindVerifiedShortNameWithArtwork(
					items, ReadVerificationTitle(compactTitle, MinimumOcrConfidenceForOverride, scaleGrayscale: true)
				);
			// A hover tint can brighten the artwork behind the letters. Retrying with
			// a higher luminance threshold keeps that artwork out of the label.
			if (verified == null && (_reconstructedGrid || readRightAlignedLabel))
				verified = FindVerifiedShortName(items, ReadVerificationTitle(
					compactTitle, MinimumOcrConfidenceForOverride, scaleGrayscale: true,
					threshold: readRightAlignedLabel ? 150 : 125
				));
			return verified ?? (readRightAlignedLabel
				? FindVerifiedShortNameWithArtwork(items, ReadVerificationTitle(
					compactTitle, MinimumOcrConfidenceForOverride, scaleGrayscale: true, threshold: 130, removeBottomArtwork: true
				)) ?? VerifyRightAlignedTitle(items, compactTitle)
				: null);
		}

		internal Item FindVerifiedShortNameWithArtwork(IEnumerable<Item> items, string label)
		{
			Item exact = FindVerifiedShortName(items, label);
			if (exact != null || _tiedTemplates != null || !_slotBounds.HasValue)
				return exact;
			string text = NormalizeOcrShortName(label);
			if (text.Length < 3)
				return null;
			string catalogLabel = GetInventoryCatalogLabel(text);
			var candidates = items.Where(item => MatchesShortName(item, text, catalogLabel)).ToArray();
			if (candidates.Length < 2 || candidates.Length > 8)
				return null;

			SatisfyState(State.Rescaled);
			using var bitmap = _scaledIcon.ToMat();
			using var source = bitmap.Channels() == 4 ? bitmap.CvtColor(ColorConversionCodes.BGRA2BGR) : bitmap.Clone();
			var slotSize = IconSlotSize();
			// The title determines the candidate set. Compare only opaque artwork away
			// from the label, the count, and the status glyphs to choose between variants.
			var ranked = candidates.Select(item => (
				Item: item,
				Score: ScoreOpaqueArtwork(
					source, _config.IconManager.GetIconPath(item), topFraction: 0.2, bottomFraction: 0.8,
					rotated: new Vector2(item.GetSlotSize()) != slotSize
				)
			)).OrderByDescending(result => result.Score).ToArray();
			double bestScore = ranked[0].Score;
			double minimumLead = bestScore >= 0.95 ? 0.06 : 0.10;
			return ranked.All(result => !double.IsNaN(result.Score) && !double.IsInfinity(result.Score))
				&& bestScore >= 0.80 && bestScore - ranked[1].Score >= minimumLead
				? ranked[0].Item
				: null;
		}

		private Item VerifyRightAlignedTitle(IEnumerable<Item> items, Bitmap title)
		{
			// Item art can overlap the left side of a one-cell title. A second, narrower
			// read must agree with the ending of the wider read before accepting the label.
			int width = (int)Math.Round(title.Width * 0.45f);
			if (width < 2)
				return null;
			using var right = title.Crop(title.Width - width, 0, width, title.Height);
			string wideText = null;
			var item = ReadRightLabel(right, 110) ?? ReadRightLabel(right, 150);
			if (item != null)
				return item;

			// Longer right-aligned labels can extend past the narrow retry.
			int widerWidth = (int)Math.Round(title.Width * 0.65f);
			using var widerRight = title.Crop(title.Width - widerWidth, 0, widerWidth, title.Height);
			return ReadRightLabel(widerRight, 110);

			Item ReadRightLabel(Bitmap crop, int threshold)
			{
				var candidate = FindUniqueExactShortName(items, ReadVerificationTitle(
					crop, MinimumOcrConfidenceForOverride, scaleGrayscale: true, threshold: threshold
				));
				if (candidate == null)
					return null;
				wideText ??= ReadVerificationTitle(title, 0f, scaleGrayscale: true);
				return CorroboratesRightAlignedShortName(items, wideText, candidate.ShortName) ? candidate : null;
			}
		}

		internal static bool CorroboratesRightAlignedShortName(
			IEnumerable<Item> items, string wideText, string shortName
		)
		{
			string label = NormalizeOcrShortName(shortName);
			string read = NormalizeOcrShortName(wideText);
			if (label.Length == 0)
				return false;
			return read == label || (read.Length == label.Length + 2 && read[1] == ' '
				&& read.EndsWith(label, StringComparison.Ordinal)
				&& !items.Any(item => NormalizeOcrShortName(item.ShortName) == read));
		}

		private Item FindVerifiedShortName(IEnumerable<Item> items, string ocrText) =>
			FindUniqueExactShortName(items, ocrText, allowInventoryAlias: _slotBounds.HasValue && _tiedTemplates == null);

		private string ReadVerificationTitle(
			Bitmap title, float minimumOcrConfidence, bool scaleGrayscale = false, int threshold = 110,
			bool removeBottomArtwork = false
		)
		{
			using var titleMat = title.ToMat();
			using var gray = titleMat.Channels() == 1
				? titleMat.Clone()
				: titleMat.CvtColor(ColorConversionCodes.BGR2GRAY);
			using var scaledGray = scaleGrayscale
				? gray.Resize(new OpenCvSharp.Size(), 4, 4, InterpolationFlags.Cubic)
				: null;
			using var binary = (scaledGray ?? gray).Threshold(threshold, 255, ThresholdTypes.BinaryInv);
			if (removeBottomArtwork)
			{
				// Bright artwork can enter from below the label. An outline around the
				// foreground letters keeps their pixels separate from that artwork.
				int bottom = binary.Height - 1;
				int width = binary.Width;
				for (int x = 0; x < width; x++)
				{
					if (binary.At<byte>(bottom, x) == 0)
						Cv2.FloodFill(binary, new OpenCvSharp.Point(x, bottom), Scalar.White);
				}
			}
			using var enlarged = scaleGrayscale ? null : binary.Resize(
				new OpenCvSharp.Size(), 3, 3, InterpolationFlags.Cubic
			);
			Mat text = enlarged ?? binary;
			using var bordered = new Mat();
			if (_slotBounds.HasValue)
				Cv2.CopyMakeBorder(text, bordered, 8, 8, 8, 8, BorderTypes.Constant, Scalar.White);
			using var filteredBitmap = (_slotBounds.HasValue ? bordered : text).ToBitmap();
			using var pix = PixConverter.ToPix(filteredBitmap);
			lock (IconConfig.TesseractSync)
			{
				using var result = GetTesseractEngineUnsafe().Process(pix, PageSegMode.SingleLine);
				return result.GetMeanConfidence() >= minimumOcrConfidence ? result.GetText() : "";
			}
		}

		private Bitmap GetVerificationTitle(bool compact = false, float compactSlotWidth = 0.75f)
		{
			if (_slotBounds is Rectangle slot)
			{
				// The label can fill the slot width. Keep capture padding and nearby items out of OCR.
				int inset = Math.Max(1, (int)Math.Round(ProcessingConfig.Scale * (compact ? 1 : 2)));
				int height = compact
					? (int)Math.Round(ProcessingConfig.ScaledSlotSize * 0.18f) - inset
					: (int)Math.Round(ProcessingConfig.ScaledSlotSize * 0.23f);
				int width = slot.Width - 2 * inset;
				// On wide slots the short name is right-aligned, often beside bright artwork.
				if (compact && slot.Width > ProcessingConfig.ScaledSlotSize * 1.5f)
					width = Math.Min(width, (int)Math.Round(ProcessingConfig.ScaledSlotSize * compactSlotWidth));
				var title = new Rectangle(
					slot.Right - inset - width, slot.Y + inset, width, height
				);
				var imageBounds = new Rectangle(0, 0, _icon.Width, _icon.Height);
				return title.Width > 0 && title.Height > 0 && imageBounds.Contains(title)
					? _icon.Crop(title.X, title.Y, title.Width, title.Height)
					: null;
			}

			Bitmap scaled = _icon.Rescale(ProcessingConfig.InverseScale * 2);
			try
			{
				int height = Math.Min(
					scaled.Height, (int)Math.Round(ProcessingConfig.BaseSlotSize * (40f / 63f))
				);
				int left = Math.Min(scaled.Width - 1, (int)Math.Floor(scaled.Width * 0.55f));
				return scaled.Crop(left, 0, scaled.Width - left, height);
			}
			finally
			{
				if (!ReferenceEquals(scaled, _icon))
					scaled.Dispose();
			}
		}

		internal static Item FindUniqueExactShortName(
			IEnumerable<Item> items, string ocrText, bool allowInventoryAlias = false
		)
		{
			var normalizedText = NormalizeOcrShortName(ocrText);
			if (string.IsNullOrWhiteSpace(normalizedText))
				return null;

			string catalogLabel = allowInventoryAlias ? GetInventoryCatalogLabel(normalizedText) : normalizedText;
			var matches = items
				.Where(item => MatchesShortName(item, normalizedText, catalogLabel))
				.Take(2)
				.ToList();
			return matches.Count == 1 ? matches[0] : null;
		}

		private static bool MatchesShortName(Item item, string visibleLabel, string catalogLabel)
		{
			string shortName = NormalizeOcrShortName(item.ShortName);
			return shortName == visibleLabel || shortName == catalogLabel;
		}

		// The inventory renders some names shorter than the catalog's short labels.
		private static string GetInventoryCatalogLabel(string label) => label switch
		{
			"toothpast" => "toothpaste",
			"aks-74u b" => "aks-74u bak.",
			"bunkhous" => "bunkhouse",
			"mosin mn" => "mosin mng",
			"shestyork" => "shestyorka",
			"ultra nosl" => "ultra nosler",
			_ => label,
		};

		internal static string NormalizeOcrShortName(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return "";

			string normalized = OcrShortNameSanitizer
				.Replace(value.CyrillicToLatin().Trim(), "")
				.Trim()
				.ToLowerInvariant();
			// OCR can return a disconnected pixel as a separate punctuation token.
			return normalized.StartsWith(". ", StringComparison.Ordinal)
				? normalized.Substring(2).TrimStart()
				: normalized;
		}

		/// <summary>
		/// Set the item to one, best matching the scanned title
		/// </summary>
		private void SetOCRItem()
		{
			var slotSize = IconSlotSize();
			var items = _config.RatStashDB.GetItems(i =>
			{
				var v = new Vector2(i.GetSlotSize());
				return v == slotSize || v == slotSize.Flipped;
			});
			_item = null;
			_detectionConfidence = 0;
			if (string.IsNullOrWhiteSpace(_ocrTitle))
				return;

			foreach (Item item in items)
			{
				float confidence = item
					.ShortName.Replace("I", "T")
					.CyrillicToLatin()
					.NormedLevenshteinDistance(_ocrTitle);
				if (confidence <= _detectionConfidence)
					continue;

				_item = item;
				_detectionConfidence = confidence;
			}
			if (_item == null)
				return;
			_rotated = new Vector2(_item.GetSlotSize()) != slotSize;
		}

		/// <summary>
		/// Creates an instance of the OCRTesseract class. Initializes Tesseract.
		/// </summary>
		/// <returns>Tesseract instance trained for the bender font</returns>
		private TesseractEngine GetTesseractEngineUnsafe()
		{
			if (IconConfig.TesseractReleased)
				throw new ObjectDisposedException(nameof(RatEyeEngine));

			// Return if tesseract instance was already created
			var tesseractEngine = IconConfig.TesseractEngine;
			if (tesseractEngine != null)
				return tesseractEngine;

			var language = GetTesseractLanguage();
			foreach (string trainedDataPath in GetRequiredTrainedDataPaths(language))
			{
				if (!System.IO.File.Exists(trainedDataPath))
				{
					var message = "Could not find traineddata at: " + trainedDataPath;
					throw new System.IO.FileNotFoundException(message, trainedDataPath);
				}
			}

			// Create a tesseract instance
			IconConfig.TesseractEngine = new TesseractEngine(
				PathConfig.TrainedData,
				language,
				EngineMode.LstmOnly
			)
			{
				DefaultPageSegMode = PageSegMode.RawLine,
			};

			return IconConfig.TesseractEngine;
		}

		private string GetTesseractLanguage()
		{
			var langCode = ProcessingConfig.Language.ToISO3Code();
			var addLang = _config.ProcessingConfig.Language switch
			{
				//Language.Chinese => "eng",
				Language.Czech => "+eng",
				Language.Japanese => "+eng",
				Language.Korean => "+eng",
				Language.Russian => "+eng",
				_ => "",
			};

			return langCode + addLang;
		}

		private bool HasRequiredTrainedData(string language)
		{
			return GetRequiredTrainedDataPaths(language).All(System.IO.File.Exists);
		}

		private IEnumerable<string> GetRequiredTrainedDataPaths(string language) =>
			language
				.Split('+')
				.Select(languageCode =>
					System.IO.Path.Combine(
						PathConfig.TrainedData,
						$"{languageCode}.traineddata"
					)
				);

		/// <summary>
		/// Releases bitmap resources owned by this icon result.
		/// </summary>
		public void Dispose()
		{
			if (_disposed)
				return;

			if (_scaledIcon != null && !ReferenceEquals(_scaledIcon, _icon))
				_scaledIcon.Dispose();
			if (_ownsIcon)
				_icon.Dispose();
			_disposed = true;
			GC.SuppressFinalize(this);
		}
	}
}
