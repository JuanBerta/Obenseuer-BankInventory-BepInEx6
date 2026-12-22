using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using OS.Items;
using UnityEngine;
using UnityEngine.UI;

namespace BankInventoryMod
{
	/// <summary>
	/// Auto loot. Point at an item in any open inventory and press the middle mouse button: that kind of item is marked.
	/// From then on, whenever you open a container that is not yours, every marked item in it is moved to you:
	/// first into your inventory (the game's own move, so its normal checks and the backpack rules apply),
	/// and whatever does not fit goes into the bank.
	///
	/// "Not yours" = a Storage that is not part of placed furniture (placed furniture carries a FurniturePlaceable
	/// component). Workstations (CraftingBase), the bank, the backpack and trade windows are never looted.
	/// The marks belong to one game save: they are kept in autoloot.txt inside the save folder, next to the bank backup.
	/// </summary>
	internal class AutoLoot : MonoBehaviour
	{
		private static ConfigEntry<bool> enabled;
		private static ManualLogSource log;
		private static AutoLoot host;

		// Item ids that are marked in the current save. One line per id in autoloot.txt.
		private static readonly HashSet<int> marked = new HashSet<int>();
		private static string loadedFor;   // "character/save" the set above belongs to

		internal static void Init(ConfigFile config, ManualLogSource logger, GameObject hostObject, Harmony harmony)
		{
			log = logger;
			enabled = config.Bind("AutoLoot", "Enabled", true,
				"Middle mouse on an item marks it for auto loot: when you open a container that is not yours (not your furniture, and never a workstation), every marked item in it moves to your inventory, and to the bank if the inventory is full.");
			host = hostObject.AddComponent<AutoLoot>();

			// Installed on its own, so if it does not fit a game build the other patches still work.
			try
			{
				harmony.Patch(AccessTools.Method(typeof(Storage), "EnterExternally"),
					postfix: new HarmonyMethod(typeof(AutoLoot), nameof(OnOpened)));
			}
			catch (Exception ex) { logger.LogError("Patch skipped (auto loot): " + ex.Message); }
		}

		private float nextBadgeSweep;

		private void Update()
		{
			if (!enabled.Value) return;
			if (Input.GetMouseButtonDown(2))
			{
				try { ToggleHovered(); }
				catch (Exception ex) { log.LogWarning("Auto loot (mark): " + ex.Message); }
				nextBadgeSweep = 0f;   // show the change right away
			}
			// Keep the green frame on marked items up to date a few times a second, only while a game menu is open.
			if (Time.unscaledTime >= nextBadgeSweep)
			{
				nextBadgeSweep = Time.unscaledTime + 0.25f;
				try { SweepBadges(); }
				catch (Exception ex) { log.LogWarning("Auto loot (badges): " + ex.Message); nextBadgeSweep = Time.unscaledTime + 5f; }
			}
		}

		// ---- the green frame on marked items --------------------------------------------------------------------------------

		private const string BadgeName = "AutoLootBadge";
		private static Sprite frameSprite;

		// A 32x32 hollow square with a 2 px green edge, stretched over the item picture. Built in code, no image file needed.
		private static Sprite FrameSprite()
		{
			if (frameSprite != null) return frameSprite;
			const int n = 32, edge = 2;
			var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
			Color green = new Color(0.25f, 0.9f, 0.35f, 0.95f), clear = new Color(0f, 0f, 0f, 0f);
			for (int y = 0; y < n; y++)
				for (int x = 0; x < n; x++)
					tex.SetPixel(x, y, (x < edge || y < edge || x >= n - edge || y >= n - edge) ? green : clear);
			tex.Apply();
			frameSprite = Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f);
			frameSprite.hideFlags = HideFlags.HideAndDontSave;
			return frameSprite;
		}

		private static void SweepBadges()
		{
			bool menuOpen = GameUIController.instance != null && GameUIController.instance.IsMenuVisible;
			// Nothing marked or no menu: only switch off frames that are still showing.
			bool any = menuOpen;
			if (any) Load();
			foreach (ItemData data in UnityEngine.Object.FindObjectsOfType<ItemData>())
			{
				if (data == null) continue;
				Transform badge = data.transform.Find(BadgeName);
				bool want = menuOpen && data.item != null && data.amount > 0 && marked.Contains(data.item.ID);
				if (want && badge == null) badge = MakeBadge(data.transform);
				if (badge != null && badge.gameObject.activeSelf != want) badge.gameObject.SetActive(want);
			}
		}

		private static Transform MakeBadge(Transform parent)
		{
			var go = new GameObject(BadgeName, typeof(RectTransform), typeof(Image));
			go.transform.SetParent(parent, false);
			var rt = (RectTransform)go.transform;
			rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
			rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
			var img = go.GetComponent<Image>();
			img.sprite = FrameSprite();
			img.raycastTarget = false;   // never steals hover or clicks from the item
			return go.transform;
		}

		private static void ToggleHovered()
		{
			ItemData data = ItemData.currentHoverItemData;
			if (data == null || data.item == null || data.amount <= 0) return;   // "== null" also catches destroyed objects
			Load();
			int id = data.item.ID;
			bool nowOn = marked.Add(id);
			if (!nowOn) marked.Remove(id);
			Save();
			string text = data.item.Title + (nowOn ? ": auto loot ON" : ": auto loot OFF");
			if (Notifications.instance != null) Notifications.instance.CreateNotification("Auto loot", text);
			log.LogInfo(text);
		}

		// ---- opening a container ---------------------------------------------------------------------------------------

		// Runs right after the game's Storage.EnterExternally (a container was just opened).
		private static void OnOpened(Storage __instance)
		{
			if (enabled == null || !enabled.Value || host == null || __instance == null) return;
			try
			{
				if (__instance is BankStorage) return;
				if (BackpackStorage.instance != null && BackpackStorage.instance.GetStorage() == __instance) return;
				if (__instance.GetComponentInParent<FurniturePlaceable>() != null) return;   // your furniture
				// Workstations keep their materials, whoever owns them: what is in there is waiting to be crafted. Every
				// station (drill, stove, garden plot...) is a CraftingBase with its Storage on the same object.
				if (__instance.GetComponent<CraftingBase>() != null) return;
				Load();
				if (marked.Count == 0) return;
				host.StartCoroutine(LootWhenReady(__instance));
			}
			catch (Exception ex) { log.LogWarning("Auto loot (open): " + ex.Message); }
		}

		private static IEnumerator LootWhenReady(Storage storage)
		{
			// The slot objects are filled in a moment after the container opens.
			yield return null;
			yield return null;
			try
			{
				if (storage == null || storage.Slots == null) yield break;
				if (Inventory.instance == null || Inventory.instance.ForeignSlots != storage.Slots) yield break;   // closed again, or another one is open
				if (TradePanel.instance != null && TradePanel.instance.activeTrade != null) yield break;
				// Counted per item name, so each kind of item gets its own message with its own amounts.
				var order = new List<string>();
				var taken = new Dictionary<string, int>();
				var banked = new Dictionary<string, int>();
				foreach (SlotController sc in storage.Slots)
				{
					ItemStack st = sc != null ? sc.itemStack : null;
					if (st == null || st.itemId < 0 || st.itemAmount <= 0 || !marked.Contains(st.itemId)) continue;
					if (st.itemReference == null) st.SetItemReference();
					if (st.itemReference == null || st.itemReference.Item == null) continue;
					// Never take what belongs to someone else (taking it would be stealing: the game treats owner ids above 1 as other
					// people's), nor items already flagged as stolen. Those stay where they are, so auto loot can never start a crime.
					if (st.ownerId > 1 || st.GetMetaOfType<ItemStolenData>() != null) continue;
					Item item = st.itemReference.Item;
					string name = item.Title;
					int got = 0, stored = 0;
					if (Inventory.instance.InventoryIsNotFull(item.ID, st.ownerId, 1, st.Meta))
					{
						int moved;
						sc.MoveToInventory(out moved, st.itemAmount);   // the game's own move out of a container
						got = moved;
					}
					if (sc.itemStack.itemId >= 0 && sc.itemStack.itemAmount > 0 && BankStorage.Instance != null)
						stored = ToBank(sc);
					if (got + stored <= 0) continue;
					if (!taken.ContainsKey(name)) { order.Add(name); taken[name] = 0; banked[name] = 0; }
					taken[name] += got;
					banked[name] += stored;
				}
				if (order.Count > 0)
				{
					foreach (string name in order)
					{
						int total = taken[name] + banked[name];
						string text = "Looted " + name + " x" + total + (banked[name] > 0 ? " (" + banked[name] + " to the bank)" : "");
						if (Notifications.instance != null) Notifications.instance.CreateNotification("Auto loot", text);
					}
					try { Inventory.instance.UpdateAllSlots(); } catch (Exception) { }
				}
			}
			catch (Exception ex) { log.LogWarning("Auto loot (take): " + ex.Message); }
		}

		// What did not fit in the inventory goes into the bank. Same call the bank uses for its own deposits.
		private static int ToBank(SlotController sc)
		{
			ItemStack st = sc.itemStack;
			Item item = st.itemReference.Item;
			int amount = st.itemAmount;
			int remaining = BankStorage.Instance.AddItemAndReturnRemaining(item, amount, st.ownerId, Item.CloneMeta(st.Meta));
			int moved = amount - remaining;
			if (moved <= 0) return 0;
			st.itemAmount -= moved;
			if (st.itemAmount <= 0) sc.RemoveItem();
			else if (sc.slot != null) sc.slot.UpdateSlot();
			return moved;
		}

		// ---- the marks, saved per game save --------------------------------------------------------------------------------

		private static string StaticString(string field)
		{
			FieldInfo f = typeof(SaveController).GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			return f == null ? null : f.GetValue(null) as string;
		}

		private static string FilePath(out string key)
		{
			key = null;
			string character = StaticString("CharacterName"), save = StaticString("SaveName");
			if (string.IsNullOrEmpty(character) || string.IsNullOrEmpty(save)) return null;
			key = character + "/" + save;
			string folder = Path.Combine(Path.Combine(Path.Combine(Application.persistentDataPath, "Saves"), character), save);
			return Directory.Exists(folder) ? Path.Combine(folder, "autoloot.txt") : null;
		}

		// Reads the marks of the current save. Called before every use; it only reads the file again when the save changed.
		private static void Load()
		{
			string key;
			string path = FilePath(out key);
			if (key == loadedFor) return;
			marked.Clear();
			loadedFor = key;
			if (path == null || !File.Exists(path)) return;
			foreach (string line in File.ReadAllLines(path))
			{
				int id;
				if (int.TryParse(line.Trim(), out id)) marked.Add(id);
			}
		}

		private static void Save()
		{
			string key;
			string path = FilePath(out key);
			if (path == null) { log.LogWarning("Auto loot: save folder unknown, the marks are kept only until the game closes."); return; }
			string[] lines = new string[marked.Count];
			int i = 0;
			foreach (int id in marked) lines[i++] = id.ToString();
			File.WriteAllLines(path, lines);
		}
	}
}
