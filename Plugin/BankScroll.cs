using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BankInventoryMod
{
	/// <summary>
	/// Optional "one page" bank: instead of 88-slot pages, every bank slot is shown in one long grid that you
	/// scroll with the mouse wheel. Off by default (config Storage > ScrollableBank); the paged view is untouched.
	///
	/// How it works (layout numbers read from the real panel with UnityExplorer):
	///   Slots                 572 x 779, no scroll components  -> becomes the VIEWPORT (we add a RectMask2D)
	///     Storage Slot Panel  stretched to fill Slots, has the GridLayoutGroup (8 columns, 69 px cells)
	///                         -> becomes the CONTENT: anchored to the top and as tall as all its rows
	/// The bank's slot UIs stay children of "Storage Slot Panel", so the game's own code that walks the slots
	/// (Take All, Sort, drag and drop, tooltips) keeps working. Moving the content up/down is the scrolling.
	/// </summary>
	internal static class BankScroll
	{
		private static ConfigEntry<bool> scrollOn;
		private static BankScrollView view;

		internal static void Init(ConfigFile config)
		{
			scrollOn = config.Bind("Storage", "ScrollableBank", false,
				"Show the whole bank as one long page that you scroll with the mouse wheel, instead of pages of 88 slots. [ and ] then scroll one screen. Applies the next time you open the bank.");
		}

		/// <summary>True when the scrollable view is the one in use.</summary>
		internal static bool Active { get { return scrollOn != null && scrollOn.Value; } }

		/// <summary>Turn the slot panel into a scrolling view (safe to call again; it does nothing if already set up).</summary>
		internal static void Attach(GameObject slotPanel)
		{
			if (slotPanel == null) return;
			RectTransform content = slotPanel.transform as RectTransform;
			RectTransform viewport = slotPanel.transform.parent as RectTransform;
			if (content == null || viewport == null) return;

			view = viewport.GetComponent<BankScrollView>();
			if (view == null) view = viewport.gameObject.AddComponent<BankScrollView>();
			view.Setup(viewport, content);
		}

		/// <summary>Put the slot panel back exactly as the game made it (other storages must look normal).</summary>
		internal static void Detach()
		{
			if (view != null) view.Teardown();
		}

		internal static void ScrollPages(int direction) { if (view != null) view.ScrollPages(direction); }
		internal static void ScrollToEnd() { if (view != null) view.ScrollToEnd(); }
	}

	/// <summary>Lives on the "Slots" object. Receives the mouse wheel from any slot under the pointer
	/// (uGUI passes scroll events up the hierarchy until something handles them) and moves the content.</summary>
	internal class BankScrollView : MonoBehaviour, IScrollHandler
	{
		// One wheel notch moves this many grid rows.
		private const int RowsPerNotch = 2;

		private RectTransform viewport;
		private RectTransform content;
		private GridLayoutGroup grid;
		private bool attached;

		// What the game had before we touched it, so Teardown can restore it.
		private Vector2 oldAnchorMin, oldAnchorMax, oldPivot, oldPosition, oldSizeDelta;

		private RectMask2D mask;
		private bool addedMask;
		private ContentSizeFitter fitter;
		private RectTransform thumb;

		internal void Setup(RectTransform viewportRect, RectTransform contentRect)
		{
			if (attached && content == contentRect) return;
			if (attached) Teardown();

			viewport = viewportRect;
			content = contentRect;
			grid = content.GetComponent<GridLayoutGroup>();

			oldAnchorMin = content.anchorMin;
			oldAnchorMax = content.anchorMax;
			oldPivot = content.pivot;
			oldPosition = content.anchoredPosition;
			oldSizeDelta = content.sizeDelta;

			// 1) Clip everything that sticks out of the viewport.
			mask = viewport.GetComponent<RectMask2D>();
			addedMask = mask == null;
			if (mask == null) mask = viewport.gameObject.AddComponent<RectMask2D>();

			// 2) Anchor the content to the top edge, full width, and let it grow downwards.
			//    ContentSizeFitter sets its height from the GridLayoutGroup (rows x cell height + padding).
			content.anchorMin = new Vector2(0f, 1f);
			content.anchorMax = new Vector2(1f, 1f);
			content.pivot = new Vector2(0.5f, 1f);
			content.anchoredPosition = Vector2.zero;
			content.sizeDelta = Vector2.zero;
			fitter = content.gameObject.AddComponent<ContentSizeFitter>();
			fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
			fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

			// 3) A thin scroll indicator on the right edge (it ignores the mouse, it only shows where you are).
			GameObject t = new GameObject("BankInventory_ScrollThumb", typeof(RectTransform), typeof(Image));
			thumb = (RectTransform)t.transform;
			thumb.SetParent(viewport, false);
			thumb.anchorMin = thumb.anchorMax = thumb.pivot = new Vector2(1f, 1f);
			Image img = t.GetComponent<Image>();
			img.color = new Color(1f, 1f, 1f, 0.35f);
			img.raycastTarget = false;
			t.SetActive(false);

			attached = true;
			LayoutRebuilder.ForceRebuildLayoutImmediate(content);
		}

		internal void Teardown()
		{
			if (!attached) return;
			attached = false;

			if (fitter != null)
			{
				fitter.enabled = false; // stop it driving the size before we restore it
				Destroy(fitter);
			}
			if (thumb != null) Destroy(thumb.gameObject);
			if (mask != null && addedMask) Destroy(mask);

			if (content != null)
			{
				content.anchorMin = oldAnchorMin;
				content.anchorMax = oldAnchorMax;
				content.pivot = oldPivot;
				content.anchoredPosition = oldPosition;
				content.sizeDelta = oldSizeDelta;
				LayoutRebuilder.MarkLayoutForRebuild(content);
			}
		}

		public void OnScroll(PointerEventData eventData)
		{
			if (!attached) return;
			// scrollDelta.y > 0 means "wheel up" = show earlier rows = content moves down = offset gets smaller.
			SetOffset(Offset() - eventData.scrollDelta.y * RowHeight() * RowsPerNotch);
		}

		/// <summary>Scroll one screen (minus one row, so you keep your bearings) up or down.</summary>
		internal void ScrollPages(int direction)
		{
			if (!attached) return;
			SetOffset(Offset() + direction * (viewport.rect.height - RowHeight()));
		}

		internal void ScrollToEnd()
		{
			if (!attached) return;
			LayoutRebuilder.ForceRebuildLayoutImmediate(content); // new slots were just shown: measure first
			SetOffset(float.MaxValue);
		}

		private void Update()
		{
			if (!attached || content == null) return;
			// Keep the offset valid when the content gets shorter (search, Take All, ...) and move the indicator.
			SetOffset(Offset());
			UpdateThumb();
		}

		// How far the content has been pushed up (0 = top row visible).
		private float Offset() { return content.anchoredPosition.y; }

		private float RowHeight()
		{
			return grid != null ? grid.cellSize.y + grid.spacing.y : 69f;
		}

		private float MaxOffset()
		{
			return Mathf.Max(0f, content.rect.height - viewport.rect.height);
		}

		private void SetOffset(float value)
		{
			content.anchoredPosition = new Vector2(0f, Mathf.Clamp(value, 0f, MaxOffset()));
		}

		private void UpdateThumb()
		{
			if (thumb == null) return;
			float max = MaxOffset();
			bool show = max > 1f;
			if (thumb.gameObject.activeSelf != show) thumb.gameObject.SetActive(show);
			if (!show) return;

			float viewH = viewport.rect.height;
			float h = Mathf.Max(24f, viewH * viewH / content.rect.height);
			float y = Offset() / max * (viewH - h);
			thumb.sizeDelta = new Vector2(4f, h);
			thumb.anchoredPosition = new Vector2(-2f, -y);
		}
	}
}
