using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BankInventoryMod
{
	/// <summary>
	/// Optional "one page" bank: instead of 88-slot pages, the whole bank is one long grid that you scroll
	/// (mouse wheel, or drag the bar on the right). Off by default (config Storage > ScrollableBank).
	///
	/// How it works (layout numbers read from the real panel with UnityExplorer):
	///   Slots                 572 x 779, no scroll components  -> the VIEWPORT (we add a RectMask2D)
	///     Storage Slot Panel  fills Slots, has the GridLayoutGroup (8 columns, 69 px cells)
	///                         -> the CONTENT: anchored to the top and as tall as all the rows
	///
	/// Performance: a bank can hold well over a thousand slots, and having every slot active made the game
	/// lag. So the grid is switched OFF while scrolling is on and we place the slots ourselves, and only the
	/// rows that are on screen (plus one spare row above and below) are active. The rest stay inactive.
	/// The slot UIs remain children of "Storage Slot Panel", so Take All, Sort, drag and drop keep working.
	/// </summary>
	internal static class BankScroll
	{
		private static ConfigEntry<bool> scrollOn;
		private static BankScrollView view;

		internal static void Init(ConfigFile config)
		{
			scrollOn = config.Bind("Storage", "ScrollableBank", false,
				"Show the whole bank as one long page that you scroll with the mouse wheel (or by dragging the bar on the right), instead of pages of 88 slots. [ and ] then scroll one screen. Applies the next time you open the bank.");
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

		/// <summary>The slots to lay out, in order (every slot, or only the search matches).</summary>
		internal static void SetItems(List<SlotController> items) { if (view != null) view.SetItems(items); }
		internal static void ScrollPages(int direction) { if (view != null) view.ScrollPages(direction); }
		internal static void ScrollToEnd() { if (view != null) view.ScrollToEnd(); }
	}

	/// <summary>Lives on the "Slots" object. Receives the mouse wheel from any slot under the pointer
	/// (uGUI passes scroll events up the hierarchy until something handles them) and moves the content.</summary>
	internal class BankScrollView : MonoBehaviour, IScrollHandler
	{
		// One wheel notch moves this many grid rows.
		private const int RowsPerNotch = 2;
		// Extra rows kept active above and below the visible ones, so scrolling never shows a blank edge.
		private const int SpareRows = 1;
		// Width of the draggable bar area (the grid's right padding is 10 px, so it fits next to the slots).
		private const float TrackWidth = 10f;

		private RectTransform viewport;
		private RectTransform content;
		private GridLayoutGroup grid;
		private bool attached;

		// What the game had before we touched it, so Teardown can restore it.
		private Vector2 oldAnchorMin, oldAnchorMax, oldPivot, oldPosition, oldSizeDelta;
		private bool oldGridEnabled;

		private RectMask2D mask;
		private bool addedMask;
		private RectTransform track;
		private RectTransform thumb;

		// The slots being shown and which index range of them is currently active.
		private List<SlotController> items = new List<SlotController>();
		private int activeLo, activeHi;
		private bool dirty;

		private int Columns { get { return Mathf.Max(1, grid.constraintCount); } }

		internal void Setup(RectTransform viewportRect, RectTransform contentRect)
		{
			if (attached && content == contentRect) return;
			if (attached) Teardown();

			viewport = viewportRect;
			content = contentRect;
			grid = content.GetComponent<GridLayoutGroup>();
			if (grid == null) return; // not the layout we expect: leave the panel alone

			oldAnchorMin = content.anchorMin;
			oldAnchorMax = content.anchorMax;
			oldPivot = content.pivot;
			oldPosition = content.anchoredPosition;
			oldSizeDelta = content.sizeDelta;
			oldGridEnabled = grid.enabled;

			// 1) Clip everything that sticks out of the viewport.
			mask = viewport.GetComponent<RectMask2D>();
			addedMask = mask == null;
			if (mask == null) mask = viewport.gameObject.AddComponent<RectMask2D>();

			// 2) The content hangs from the top edge, full width. We position the slots ourselves
			//    (see Refresh), so the grid layout is switched off while we are attached.
			grid.enabled = false;
			content.anchorMin = new Vector2(0f, 1f);
			content.anchorMax = new Vector2(1f, 1f);
			content.pivot = new Vector2(0.5f, 1f);
			content.anchoredPosition = Vector2.zero;
			content.sizeDelta = Vector2.zero;

			// 3) The scroll bar: a dark track on the right edge you can click or drag, with a lighter thumb in it.
			GameObject tg = new GameObject("BankInventory_ScrollTrack", typeof(RectTransform), typeof(Image), typeof(BankScrollTrack));
			track = (RectTransform)tg.transform;
			track.SetParent(viewport, false);
			track.anchorMin = new Vector2(1f, 0f);
			track.anchorMax = new Vector2(1f, 1f);
			track.pivot = new Vector2(1f, 0.5f);
			track.sizeDelta = new Vector2(TrackWidth, 0f);
			track.anchoredPosition = Vector2.zero;
			Image trackImg = tg.GetComponent<Image>();
			trackImg.color = new Color(0f, 0f, 0f, 0.25f); // must not be fully transparent or it gets no clicks
			tg.GetComponent<BankScrollTrack>().owner = this;

			GameObject tt = new GameObject("BankInventory_ScrollThumb", typeof(RectTransform), typeof(Image));
			thumb = (RectTransform)tt.transform;
			thumb.SetParent(track, false);
			thumb.anchorMin = new Vector2(0f, 1f);
			thumb.anchorMax = new Vector2(1f, 1f);
			thumb.pivot = new Vector2(0.5f, 1f);
			Image thumbImg = tt.GetComponent<Image>();
			thumbImg.color = new Color(1f, 1f, 1f, 0.55f);
			thumbImg.raycastTarget = false; // the track handles the mouse
			tg.SetActive(false);

			activeLo = activeHi = 0;
			attached = true;
		}

		internal void Teardown()
		{
			if (!attached) return;
			attached = false;

			if (track != null) Destroy(track.gameObject);
			if (mask != null && addedMask) Destroy(mask);

			if (content != null)
			{
				content.anchorMin = oldAnchorMin;
				content.anchorMax = oldAnchorMax;
				content.pivot = oldPivot;
				content.anchoredPosition = oldPosition;
				content.sizeDelta = oldSizeDelta;
			}
			if (grid != null)
			{
				grid.enabled = oldGridEnabled; // the grid lays the slots out again by itself
				LayoutRebuilder.MarkLayoutForRebuild(content);
			}
			items.Clear();
		}

		/// <summary>Set the slots to show (in order). Plugin code has already switched every slot off;
		/// the visible rows are switched on and placed here.</summary>
		internal void SetItems(List<SlotController> list)
		{
			if (!attached) return;
			items = list;
			int rows = (items.Count + Columns - 1) / Columns;
			float h = grid.padding.top + grid.padding.bottom + rows * grid.cellSize.y + Mathf.Max(0, rows - 1) * grid.spacing.y;
			content.sizeDelta = new Vector2(0f, h);
			dirty = true;
			SetOffset(Offset());
			Refresh();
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
			SetOffset(float.MaxValue);
		}

		/// <summary>The bar was clicked or dragged: put the thumb's centre under the pointer.</summary>
		internal void DragBar(PointerEventData eventData)
		{
			if (!attached || track == null) return;
			Vector2 local;
			if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(track, eventData.position, eventData.pressEventCamera, out local))
				return;
			float trackH = track.rect.height;
			float thumbH = ThumbHeight();
			float fromTop = track.rect.yMax - local.y;                       // pointer distance from the track's top
			float fraction = Mathf.Clamp01((fromTop - thumbH * 0.5f) / Mathf.Max(1f, trackH - thumbH));
			SetOffset(fraction * MaxOffset());
		}

		private void Update()
		{
			if (!attached || content == null) return;
			SetOffset(Offset()); // keep the offset valid when the content gets shorter
			Refresh();
			UpdateThumb();
		}

		/// <summary>Activate and position the slots of the visible rows, deactivate the ones that left the screen.</summary>
		private void Refresh()
		{
			int cols = Columns;
			float pitch = RowHeight();
			float offset = Offset();
			int firstRow = Mathf.Max(0, Mathf.FloorToInt((offset - grid.padding.top) / pitch) - SpareRows);
			int lastRow = Mathf.FloorToInt((offset + viewport.rect.height - grid.padding.top) / pitch) + SpareRows;
			int lo = Mathf.Min(items.Count, firstRow * cols);
			int hi = Mathf.Max(lo, Mathf.Min(items.Count, (lastRow + 1) * cols));
			if (!dirty && lo == activeLo && hi == activeHi) return;

			int from = dirty ? 0 : Mathf.Min(activeLo, lo);
			int to = dirty ? items.Count : Mathf.Max(activeHi, hi);
			for (int i = from; i < to; i++)
			{
				SlotController sc = items[i];
				if (sc == null || sc.slot == null || sc.slot.gameObject == null) continue;
				GameObject go = sc.slot.gameObject;
				if (i >= lo && i < hi)
				{
					Place((RectTransform)sc.slot.transform, i);
					if (!go.activeSelf) go.SetActive(true);
				}
				else if (go.activeSelf)
				{
					go.SetActive(false);
				}
			}
			activeLo = lo;
			activeHi = hi;
			dirty = false;
		}

		/// <summary>Put slot number "index" where the grid would have put it.</summary>
		private void Place(RectTransform rt, int index)
		{
			int cols = Columns;
			int row = index / cols;
			int col = index % cols;
			Vector2 cell = grid.cellSize;
			rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
			rt.sizeDelta = cell;
			// The slot's pivot decides where its anchoredPosition points to, so shift by it.
			float x = grid.padding.left + col * (cell.x + grid.spacing.x) + cell.x * rt.pivot.x;
			float y = grid.padding.top + row * (cell.y + grid.spacing.y) + cell.y * (1f - rt.pivot.y);
			rt.anchoredPosition = new Vector2(x, -y);
		}

		// How far the content has been pushed up (0 = top row visible).
		private float Offset() { return content.anchoredPosition.y; }

		private float RowHeight() { return grid.cellSize.y + grid.spacing.y; }

		private float MaxOffset()
		{
			return Mathf.Max(0f, content.rect.height - viewport.rect.height);
		}

		private void SetOffset(float value)
		{
			content.anchoredPosition = new Vector2(0f, Mathf.Clamp(value, 0f, MaxOffset()));
		}

		private float ThumbHeight()
		{
			float viewH = viewport.rect.height;
			return Mathf.Clamp(viewH * viewH / Mathf.Max(1f, content.rect.height), 24f, viewH);
		}

		private void UpdateThumb()
		{
			if (track == null) return;
			float max = MaxOffset();
			bool show = max > 1f;
			if (track.gameObject.activeSelf != show) track.gameObject.SetActive(show);
			if (!show) return;

			float trackH = track.rect.height;
			float h = ThumbHeight();
			float y = Offset() / max * (trackH - h);
			thumb.sizeDelta = new Vector2(-4f, h); // 2 px margin each side
			thumb.anchoredPosition = new Vector2(0f, -y);
		}
	}

	/// <summary>The clickable/draggable scroll bar track. It only forwards the pointer to the view.</summary>
	internal class BankScrollTrack : MonoBehaviour, IPointerDownHandler, IDragHandler
	{
		internal BankScrollView owner;

		public void OnPointerDown(PointerEventData eventData) { if (owner != null) owner.DragBar(eventData); }
		public void OnDrag(PointerEventData eventData) { if (owner != null) owner.DragBar(eventData); }
	}
}
