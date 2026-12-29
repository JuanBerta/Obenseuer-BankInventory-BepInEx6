using System.Reflection;
using BepInEx;
using BepInEx.Unity.Mono;
using BepInEx.Unity.Mono.Configuration;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using OS.Items;

namespace BankInventoryMod
{
	[BepInPlugin("com.juanberta.obenseuer.bankinventory", "Obenseuer Bank Inventory", "1.14.4")]
	public class BankInventoryPlugin : BaseUnityPlugin
	{
		private BankStorage bank;
		private bool bankOpen;

		private ConfigEntry<KeyboardShortcut> openKey;
		private ConfigEntry<KeyboardShortcut> nextPageKey;
		private ConfigEntry<KeyboardShortcut> prevPageKey;
		private ConfigEntry<int> baseCapacity;
		private ConfigEntry<int> pageSize;
		private ConfigEntry<bool> stackButton;

		private static BankInventoryPlugin _instance;
		public static BankInventoryPlugin Instance { get { return _instance; } }

		private void Awake()
		{
			_instance = this;
			openKey = Config.Bind("General", "OpenBankKey", new KeyboardShortcut(KeyCode.O),
				"Key that opens/closes the bank inventory. Default O because B is used by the game for Head Lamp Use.");
			nextPageKey = Config.Bind("General", "NextPageKey", new KeyboardShortcut(KeyCode.RightBracket),
				"Key to go to the next bank page.");
			prevPageKey = Config.Bind("General", "PreviousPageKey", new KeyboardShortcut(KeyCode.LeftBracket),
				"Key to go to the previous bank page.");
			baseCapacity = Config.Bind("Storage", "BaseCapacity", 30,
				"Initial number of slots. The bank expands automatically when it becomes full.");
			pageSize = Config.Bind("Storage", "PageSize", 88,
				"How many slots are shown per page (the game UI grid supports 88 slots).");
			stackButton = Config.Bind("General", "StackButton", true,
				"Show the mod's STACK button next to Sort / Take All in the bank panel. Set to false if you use Inventory Tweaks and don't want a second STACK button.");

			// Optional one-page scrolling view (off by default).
			BankScroll.Init(Config);

			// Take ingredients from the bank at crafting stations and furniture workbenches.
			CraftFromBank.Init(Config, Logger, gameObject);
			BankSearch.Init(gameObject, new Harmony("com.juanberta.obenseuer.bankinventory.search"));
			AltHoverMove.Init(Config, Logger, gameObject, new Harmony("com.juanberta.obenseuer.bankinventory.althover"));
			gameObject.AddComponent<RecipeListReuse>();
			AutoLoot.Init(Config, Logger, gameObject, new Harmony("com.juanberta.obenseuer.bankinventory.autoloot"));

			SceneManager.sceneLoaded += OnSceneLoaded;
			EnsureBankExists();
			BankBackup.Init();

			// Harmony patches:
			//  1) Storage.TakeAll() empties the bank data but never refreshes the page
			//     state or the slot UIs, which leaves ghost icons ("overflow") and a
			//     ForeignSlots/page desync. Postfix re-syncs everything.
			//  2) MoveToOtherInventory() silently returns false when an item stack has a
			//     null ItemReference (SlotController.cs:666); Take All can leave some
			//     backpack stacks in exactly that state, so "put back" fails until Sort
			//     rebuilds every reference. Prefix rebuilds the reference up-front.
			try
			{
				Harmony harmony = new Harmony("com.juanberta.obenseuer.bankinventory.takeallfix");
				try { harmony.Patch(AccessTools.Method(typeof(Storage), "TakeAll"),
					postfix: new HarmonyMethod(typeof(BankPatches), nameof(BankPatches.StorageTakeAllPostfix))); } catch (System.Exception ex) { Logger.LogError("Patch skipped (Take All fix): " + ex.Message); }
				try { harmony.Patch(AccessTools.Method(typeof(SlotController), "MoveToOtherInventory",
						new System.Type[] { typeof(SlotController), typeof(int), typeof(int).MakeByRefType() }),
					prefix: new HarmonyMethod(typeof(BankPatches), nameof(BankPatches.MoveToOtherInventoryPrefix))); } catch (System.Exception ex) { Logger.LogError("Patch skipped (move fix): " + ex.Message); }
				// 3) Cold loads (Continue / Load from the main menu) keep the bank
				//    GameObject inactive because the world doesn't exist yet. The game's
				//    save/load hook loop (SaveController.ExecuteChildSaveLoadFunctions)
				//    only dispatches hooks to active-in-hierarchy objects, so the bank's
				//    OnLoadingGameSpecial() is skipped and it keeps its empty
				//    freshly-created storageSlots while the saved items stay in the global
				//    save ("items vanished after resuming"). Activate the bank around the
				//    DontDestroyOnLoad hook pass so the special hooks always fire (it
				//    stays active once the world loads).
				try { harmony.Patch(AccessTools.Method(typeof(SaveController), "ExecuteDontDestroyOnLoadSaveLoadFunctions"),
					prefix: new HarmonyMethod(typeof(BankPatches), nameof(BankPatches.DontDestroyOnLoadHooksPrefix))); } catch (System.Exception ex) { Logger.LogError("Patch skipped (cold load hook): " + ex.Message); }
				// 4) The bank is a freezer: stored food doesn't spoil.
				try { BankFreezer.Patch(harmony); } catch (System.Exception ex) { Logger.LogError("Patch skipped (freezer): " + ex.Message); }
				// 5) Tooltip guard: the game's ToolTip.ValueToString crashes for items marked
				//    not-usable that carry an owner whose shop isn't loaded, which leaves the
				//    info panel half-updated (stale icon, wrong item shown).
				try { TooltipGuard.Patch(harmony); } catch (System.Exception ex) { Logger.LogError("Patch skipped (tooltip guard): " + ex.Message); }
				// 6) Auto-fill: Fill on a liquid station brings the needed containers from inventory and bank.
				try { ManufacturingAutoFill.Patch(harmony); } catch (System.Exception ex) { Logger.LogError("Patch skipped (auto fill): " + ex.Message); }
			}
			catch (System.Exception e)
			{
				Logger.LogError("Failed to install BankInventory harmony patches: " + e);
			}
		}

		internal void BankLog(string message) { Logger.LogInfo("[BankInventory] " + message); }

		private void OnDestroy()
		{
			SceneManager.sceneLoaded -= OnSceneLoaded;
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			EnsureBankExists();
		}

		/// <summary>The bank object is created once and kept alive across scenes through
		/// DontDestroyOnLoad + the save system's DontDestroyOnLoadObjects list (its data is
		/// serialized through the special save hooks into Globals.tnmt).</summary>
		private void EnsureBankExists()
		{
			if (bank == null)
			{
				GameObject go = new GameObject("BankInventory_Storage");
				go.SetActive(false); // keep the game's Storage.Start() away until the world exists
				bank = go.AddComponent<BankStorage>();
				bank.Setup(baseCapacity.Value, pageSize.Value);
				Object.DontDestroyOnLoad(go);
				SaveController.DontDestroyOnLoadObjects.Add(go);
			}

			if (!bank.gameObject.activeSelf && Inventory.instance != null)
			{
				bank.gameObject.SetActive(true);
			}
		}

		private void Update()
		{
			EnsureBankExists();

			// Freezer: keep every stored stack in freezer state (food doesn't spoil).
			if (bank != null)
				bank.EnforceFreezer();

			if (Inventory.instance == null || GameUIController.instance == null)
				return;

			if (openKey.Value.IsDown())
			{
				if (!bankOpen)
					TryOpenBank();
				else
					CloseBank();
				return;
			}

			if (!bankOpen)
				return;

			// Another storage took over the panel (the backpack with its hotkey, a container...):
			// release the bank's slot UIs so they don't stay in the panel next to the new ones.
			if (Inventory.instance.ForeignSlots != null && Inventory.instance.ForeignSlots != bank.Slots)
			{
				ReleaseBankPanel();
				return;
			}

			// Page navigation.
			if (!BankSearch.Typing && !BankSearch.Active)
				DetectPageKeys();

			// Infinite storage: if every slot is occupied, grow by one page immediately.
			// This also guarantees the player can never "drop" items on the floor when
			// dragging them into a full bank (there is always at least one free slot).
			if (Time.unscaledTime >= nextFullCheck)
			{
			nextFullCheck = Time.unscaledTime + 0.2f;
			if (bank.IsStorageFull())
			{
				bank.ExpandByPage(pageSize.Value);
				BindAllSlots();

				// ExpandByPage() replaces the Slots array (Array.Resize). The game keeps
				// rendering/interacting through Inventory.instance.ForeignSlots, which
				// still points at the pre-expansion array here; re-point it at the new
				// array so UI, F-key moves and storage navigation see the fresh slots.
				if (Inventory.instance != null)
					Inventory.instance.ForeignSlots = bank.Slots;

				// Jump to the newly added page so the player immediately sees the fresh
				// empty slots. Otherwise items dragged into the full page land in hidden
				// slots with no visual feedback, which looks like "bank is full".
				bank.CurrentPage = bank.TotalPages - 1;
				ApplyPageVisibility();
				UpdateTitle();
				// Scrollable view: scroll down to the new empty slots instead.
				if (BankScroll.Active) BankScroll.ScrollToEnd();
			}
			}

			// If the game closed the storage panel by itself (Esc, another UI flow...),
			// release our UI bindings too.
			if (Inventory.instance.storagePanelUI != null &&
			    !Inventory.instance.storagePanelUI.gameObject.activeInHierarchy)
			{
				CloseBank();
			}
		}

		private bool TryOpenBank()
		{
			if (GameUIController.instance.IsAnyMenuOpen())
				return false; // don't hijack other open menus (character, map, ...)

			if (Inventory.instance == null ||
			    Inventory.instance.inventoryPanelUI == null ||
			    Inventory.instance.storagePanelUI == null)
				return false;

			var timer = System.Diagnostics.Stopwatch.StartNew();
			bankOpen = true;
			bank.CurrentPage = 0;
			bank.title = "Bank Inventory";

			GameUIController.instance.ShowGameMenu(false, true, MenuPanels.Storage, MenuPageNames.Inventory);
			Inventory.instance.ForeignSlots = bank.Slots;
			long menuMs = timer.ElapsedMilliseconds;

			// Create the slot UIs once, then show only the current page.
			BindAllSlots();
			long framesMs = timer.ElapsedMilliseconds;
			ApplyPageVisibility();
			long itemsMs = timer.ElapsedMilliseconds;
			UpdateTitle();
			EnsureQuickStackButton();
			long totalMs = timer.ElapsedMilliseconds;
			BankLog("Bank opened in " + totalMs + " ms (" + bank.Slots.Length + " slots): game menu " + menuMs +
				", slot frames " + (framesMs - menuMs) + ", visible items " + (itemsMs - framesMs) + ", header " + (totalMs - itemsMs) + ".");
			// The screen is only redrawn after this method ends, so also time the first frame.
			StartCoroutine(LogFirstFrame(timer));
			return true;
		}

		private System.Collections.IEnumerator LogFirstFrame(System.Diagnostics.Stopwatch timer)
		{
			yield return null;
			BankLog("Bank first frame after " + timer.ElapsedMilliseconds + " ms.");
		}

		/// <summary>A save is loading and the bank's slots are about to be rebuilt: close the panel first so it
		/// never shows slot UIs that are being destroyed. The next open binds the new slots.</summary>
		internal void CloseBankForReload()
		{
			CloseBank();
		}

		private void CloseBank()
		{
			if (!bankOpen)
				return;

			bankOpen = false;
			UnbindAllSlots();

			if (Inventory.instance != null && Inventory.instance.ForeignSlots == bank.Slots)
				Inventory.instance.ForeignSlots = null;

			if (GameUIController.instance != null)
				GameUIController.instance.HideGameMenu();
		}

		/// <summary>The panel now shows another storage: drop the bank's slot UIs and state,
		/// but leave the game's menu open (it belongs to the other storage now).</summary>
		private void ReleaseBankPanel()
		{
			if (!bankOpen)
				return;
			bankOpen = false;
			UnbindAllSlots();
			bank.title = "Bank Inventory";
		}

		private void ChangePage(int delta)
		{
			// Scrollable view has no pages: [ and ] scroll one screen up/down instead.
			if (BankScroll.Active)
			{
				BankScroll.ScrollPages(delta);
				return;
			}
			int total = bank.TotalPages;
			if (total <= 1)
				return;
			bank.CurrentPage = (bank.CurrentPage + delta + total) % total;
			// Keep the game's foreign-slot reference aligned with the current array
			// (safety net; normally it is already the latest bank.Slots).
			if (Inventory.instance != null)
				Inventory.instance.ForeignSlots = bank.Slots;
			ApplyPageVisibility();
			UpdateTitle();
		}

		/// <summary>Detect the page-turn keys. Uses both the configured BepInEx
		/// KeyboardShortcut and a character-based check on Input.inputString: on
		/// non-US keyboard layouts (e.g. Spanish) '[' and ']' require AltGr chords
		/// and Unity reports different KeyCodes, so KeyCode.LeftBracket/RightBracket
		/// shortcuts never fire even though the right characters are typed.</summary>
		private void DetectPageKeys()
		{
			bool next = nextPageKey.Value.IsDown();
			bool prev = prevPageKey.Value.IsDown();

			string input = UnityEngine.Input.inputString;
			for (int i = 0; i < input.Length; i++)
			{
				if (input[i] == ']')
					next = true;
				else if (input[i] == '[')
					prev = true;
			}

			if (next)
				ChangePage(1);
			if (prev)
				ChangePage(-1);
		}

		/// <summary>Instantiate a slot UI for every slot that does not have one yet.</summary>
		// The game builds one slot UI per slot (88 per page). They are kept between openings, parked in a
		// hidden holder while the bank is closed, so opening the bank doesn't rebuild every page's slots.
		private float nextFullCheck;
		private static Transform slotHolder;

		private static Transform SlotHolder()
		{
			if (slotHolder == null)
			{
				var go = new GameObject("BankInventory_SlotHolder");
				go.SetActive(false);
				Object.DontDestroyOnLoad(go);
				slotHolder = go.transform;
			}
			return slotHolder;
		}

		private void BindAllSlots()
		{
			if (Inventory.instance == null || Inventory.instance.storagePanelUI == null)
				return;

			Transform panel = Inventory.instance.storagePanelUI.storageSlotPanel.transform;
			for (int i = 0; i < bank.Slots.Length; i++)
			{
				SlotController sc = bank.Slots[i];
				sc.SetAllowedCategories(bank.AllowedCategories);
				sc.SetForbiddenCategories(bank.ForbiddenCategories);

				// Only the empty slot frame is prepared here; its item icon is drawn by ShowSlot when the
				// slot is really on screen. Drawing every slot on each opening made a big bank lag.
				if (sc.slot == null)
				{
					// Created under the inactive holder so Unity does no work for it until it is shown.
					GameObject go = Object.Instantiate(Inventory.instance.inventoryPanelUI.inventorySlot, SlotHolder());
					go.SetActive(false);
					sc.slot = go.GetComponent<Slot>();
				}
				// appended in slot order, so the grid keeps the bank's order
				sc.slot.transform.SetParent(panel, false);

				// The bank slot UI is instantiated from the player inventory prefab,
				// which may carry playerSlot=true. The game decides "cross storage"
				// dragging through Slot.playerSlot (Slot.IsOtherStorage), so bank slots
				// must always be marked as non-player slots.
				sc.slot.playerSlot = false;
			}

			// Scrollable view: wrap the slot panel in a clipped, scrolling viewport (does nothing when the setting is off).
			if (BankScroll.Active)
				BankScroll.Attach(panel.gameObject);
		}

		/// <summary>Switch a slot on and, the first time since the bank was opened, draw its item.</summary>
		internal static void ShowSlot(SlotController sc)
		{
			if (!sc.slot.gameObject.activeSelf) sc.slot.gameObject.SetActive(true);
			if (sc.slot.GetActiveController() != sc) sc.slot.SetSlotController(sc);
		}

		/// <summary>Show only the slots belonging to the current page, hide the rest.
		/// Hidden slots keep their UI objects (so "Take All" and other game code that
		/// touches every slot never hits a null slot) but are not laid out by the grid.</summary>
		internal bool BankOpen { get { return bankOpen; } }

		/// <summary>Re-apply the page/search view and the header (used by the search box).</summary>
		internal void RefreshView()
		{
			if (!bankOpen) return;
			ApplyPageVisibility();
			UpdateTitle();
		}

		private string lastTitle;

		private void ApplyPageVisibility()
		{
			if (BankScroll.Active)
			{
				// One long page: the scroll view shows only the rows on screen (thousands of active slots made the
				// game lag), so switch everything off here and hand it the slots to lay out (all, or the search matches).
				var list = new System.Collections.Generic.List<SlotController>(bank.Slots.Length);
				for (int i = 0; i < bank.Slots.Length; i++)
				{
					SlotController sc = bank.Slots[i];
					if (sc == null || sc.slot == null || sc.slot.gameObject == null) continue;
					if (sc.slot.gameObject.activeSelf) sc.slot.gameObject.SetActive(false);
					if (!BankSearch.Active || BankSearch.Matches(sc.itemStack)) list.Add(sc);
				}
				BankScroll.SetItems(list);
				return;
			}

			if (BankSearch.Active)
			{
				// Searching: show the matching stacks from every page (one page worth at most).
				int shown = 0;
				for (int i = 0; i < bank.Slots.Length; i++)
				{
					SlotController sc = bank.Slots[i];
					if (sc == null || sc.slot == null || sc.slot.gameObject == null) continue;
					bool show = shown < bank.PageSize && BankSearch.Matches(sc.itemStack);
					if (show) shown++;
					if (show) ShowSlot(sc);
					else if (sc.slot.gameObject.activeSelf) sc.slot.gameObject.SetActive(false);
				}
				return;
			}

			int start = bank.GetPageStart(bank.CurrentPage);
			int end = bank.GetPageEnd(bank.CurrentPage);

			for (int i = 0; i < bank.Slots.Length; i++)
			{
				SlotController sc = bank.Slots[i];
				if (sc == null || sc.slot == null || sc.slot.gameObject == null) continue;
				if (i >= start && i < end) ShowSlot(sc);
				else sc.slot.gameObject.SetActive(false);
			}
		}

		/// <summary>Destroy all bank slot UIs (used when closing the bank).</summary>
		private void UnbindAllSlots()
		{
			if (bank == null)
				return;

			// Give the panel its normal layout back before the slots leave it.
			BankScroll.Detach();

			Transform holder = SlotHolder();
			for (int i = 0; i < bank.Slots.Length; i++)
			{
				SlotController sc = bank.Slots[i];
				if (sc == null)
					continue;
				if (sc.slot != null)
				{
					sc.RelaseSlot(destroy: false);
					sc.slot.gameObject.SetActive(false);
					sc.slot.transform.SetParent(holder, false);
				}
				sc.ResetAllowedCategories();
				sc.ResetForbiddenCategories();
			}
			SweepHolder();
		}

		/// <summary>Destroy parked slot UIs that no slot controller owns any more (safety net
		/// against the pile-up that made the game stutter after long sessions).</summary>
		private void SweepHolder()
		{
			if (slotHolder == null || bank == null || bank.Slots == null)
				return;
			if (slotHolder.childCount <= bank.Slots.Length)
				return;
			var keep = new System.Collections.Generic.HashSet<Transform>();
			for (int i = 0; i < bank.Slots.Length; i++)
			{
				SlotController sc = bank.Slots[i];
				if (sc != null && sc.slot != null)
					keep.Add(sc.slot.transform);
			}
			int destroyed = 0;
			for (int i = slotHolder.childCount - 1; i >= 0; i--)
			{
				Transform c = slotHolder.GetChild(i);
				if (!keep.Contains(c))
				{
					Object.Destroy(c.gameObject);
					destroyed++;
				}
			}
			if (destroyed > 0)
				Logger.LogInfo("Bank: removed " + destroyed + " orphaned slot UI objects");
		}

		/// <summary>Refresh the panel header with the current page info.</summary>
		private void UpdateTitle()
		{
			int total = bank.TotalPages;
			string title = "Bank \u2014 Page " + (bank.CurrentPage + 1) + "/" + total;
			if (BankScroll.Active) title = "Bank \u2014 " + bank.Slots.Length + " slots";
			if (BankSearch.Active)
			{
				int found = 0;
				foreach (SlotController sc in bank.Slots) if (sc != null && BankSearch.Matches(sc.itemStack)) found++;
				title = "Bank \u2014 " + found + " found" + (!BankScroll.Active && found > bank.PageSize ? " (first " + bank.PageSize + ")" : "");
			}
			if (BankSearch.Active && title == lastTitle && bank.title == title) return;
			lastTitle = title;
			bank.title = title;

			if (Inventory.instance != null && Inventory.instance.storagePanelUI != null)
				Inventory.instance.storagePanelUI.UpdateStoragePanelUI(bank);
		}

		/// <summary>Called by the Harmony postfix after the game's Take All empties the
		/// bank: restore page visibility and the header title.</summary>
		public void RefreshAfterTakeAll(BankStorage bank)
		{
			ApplyPageVisibility();
			UpdateTitle();
		}

		private const string QuickStackButtonName = "BankInventory_QuickStackButton";

		/// <summary>Create (once) the Stack button on the storage panel header,
		/// next to the existing Sort / Take All buttons, and keep its visibility in
		/// sync with the template button.</summary>
		private void EnsureQuickStackButton()
		{
			if (Inventory.instance == null || Inventory.instance.storagePanelUI == null)
				return;

			StoragePanelUI ui = Inventory.instance.storagePanelUI;
			Transform root = ui.transform;
			Transform existing = FindDeep(root, QuickStackButtonName);

			// Config option: when the STACK button is disabled, remove it (if it was
			// created earlier) and never re-create it.
			if (!stackButton.Value)
			{
				if (existing != null)
					UnityEngine.Object.Destroy(existing.gameObject);
				return;
			}

			if (existing != null)
			{
				// TradePanel flows hide sort/takeAll; keep our button in the same state.
				if (ui.takeAllButton != null)
					existing.gameObject.SetActive(ui.takeAllButton.activeSelf);
				return;
			}

			GameObject template = ui.takeAllButton != null ? ui.takeAllButton : ui.sortButton;
			if (template == null)
				return;

			GameObject btn = Instantiate(template);
			btn.name = QuickStackButtonName;
			btn.SetActive(true);

			Transform parent = template.transform.parent;
			if (parent != null)
				btn.transform.SetParent(parent, false);
			else
				btn.transform.SetParent(root, false);

			int sibling = template.transform.GetSiblingIndex() + 1;
			if (btn.transform.parent != null && sibling < btn.transform.parent.childCount)
				btn.transform.SetSiblingIndex(sibling);

			SetButtonText(btn, "STACK");

			// Bind the click event through reflection so the mod does not depend on the
			// UnityEngine.UI Button member signature (works across Unity UI versions).
			Component btnComp = btn.GetComponent("Button");
			if (btnComp == null)
			{
				Component[] comps = btn.GetComponentsInChildren<Component>(true);
				for (int i = 0; i < comps.Length; i++)
				{
					if (comps[i].GetType().Name == "Button")
					{
						btnComp = comps[i];
						break;
					}
				}
			}
			if (btnComp != null)
			{
				PropertyInfo prop = btnComp.GetType().GetProperty("onClick");
				if (prop != null)
				{
					object evt = prop.GetValue(btnComp, null);
					MethodInfo removeAll = evt.GetType().GetMethod("RemoveAllListeners", System.Type.EmptyTypes);
					if (removeAll != null)
						removeAll.Invoke(evt, null);
					MethodInfo add = evt.GetType().GetMethod("AddListener",
						new System.Type[] { typeof(UnityEngine.Events.UnityAction) });
					if (add != null)
						add.Invoke(evt, new object[] { (UnityEngine.Events.UnityAction)QuickStack });
				}
			}
		}

		/// <summary>Stack: move items of every kind already present in the bank from the
		/// player's main inventory into it — topping up existing stacks first (same item
		/// id + liquid), then filling free slots. Only Inventory.instance.Slots (the main
		/// backpack) is used as the source; BackpackStorage and CharacterSlots are never
		/// touched and the equipped/expensive backpack item itself is explicitly excluded,
		/// so the mod can never generate, move or duplicate it. Implementation follows the
		/// two-pass idea of LOMS' Inventory Tweaks (adapted to our multi-page bank).</summary>
		private void QuickStack()
		{
			if (Inventory.instance == null)
				return;

			SlotController[] foreign = Inventory.instance.ForeignSlots;
			if (foreign == null || foreign.Length == 0)
				return;

			SlotController[] player = Inventory.instance.Slots; // main inventory only (no backpack/equipment)
			bool changed = false;

			for (int p = 0; p < player.Length; p++)
			{
				SlotController source = player[p];
				ItemStack stack = source != null ? source.itemStack : null;
				if (!ItemKind.HasItem(stack) || IsBackpackItem(stack.itemId))
					continue;

				if (MoveToContainer(source, foreign) > 0)
					changed = true;
			}

			if (changed)
			{
				// Refresh both inventories so the moved amounts are shown immediately.
				Inventory.instance.UpdateAllSlotsNow();
				if (bank != null && bankOpen)
					UpdateTitle();
			}
		}

		/// <summary>Move one source stack into the bank: pass 1 tops up stacks of the
		/// same kind (item id + liquid), pass 2 fills free slots. Uses the vanilla
		/// AddItem path (same checks as a drag & drop: OnDroppedCheck, categories, stack
		/// size) and never drops anything. Adapted from LOMS' Inventory Tweaks.</summary>
		private static int MoveToContainer(SlotController source, SlotController[] targets)
		{
			ItemStack stack = source.itemStack;
			Item item = stack.itemReference != null ? stack.itemReference.Item : null;
			if (item == null)
				return 0;

			ItemKind kind = ItemKind.Of(stack);
			int stackAmount = stack.itemAmount;
			int remaining = stackAmount;

			// Pass 1: top up stacks of the same kind (incl. liquid); pass 2: free slots.
			for (int pass = 0; pass < 2 && remaining > 0; pass++)
			{
				for (int t = 0; t < targets.Length; t++)
				{
					SlotController target = targets[t];
					if (target == null)
						continue;

					bool suitable = pass == 0
						? ItemKind.HasItem(target.itemStack) && ItemKind.Of(target.itemStack) == kind
						: target.itemStack.itemId == -1;
					if (!suitable)
						continue;

					// Vanilla checks (OnDroppedCheck, categories, stack size); never drops.
					target.AddItem(item, ref remaining, stack.ownerId, stack.Meta,
						isSibling: true, onlycheck: false, mergingLiquidStackAlways: false, stackAmount);
					if (remaining <= 0)
						break;
				}
			}

			int moved = stackAmount - remaining;
			if (moved <= 0)
				return 0;

			// Shrink the source the same way the vanilla MoveToOtherInventory does.
			stack.itemAmount = stackAmount - moved;
			if (stack.itemAmount == 0)
				source.RemoveItem();
			else if (source.slot != null)
				source.slot.UpdateSlot();
			return moved;
		}

		/// <summary>Empty Backpack (item id 14930, BackpackStorage) is an expensive,
		/// equipped-slot-driven item; the mod must never move it.</summary>
		private static bool IsBackpackItem(int itemId)
		{
			return itemId == 14930;
		}

		/// <summary>Recursive transform lookup by name.</summary>
		private static Transform FindDeep(Transform root, string name)
		{
			if (root == null)
				return null;
			if (root.name == name)
				return root;
			for (int i = 0; i < root.childCount; i++)
			{
				Transform found = FindDeep(root.GetChild(i), name);
				if (found != null)
					return found;
			}
			return null;
		}

		/// <summary>Set a UI text label without depending on the TextMeshPro assembly.</summary>
		private static void SetButtonText(GameObject go, string text)
		{
			if (go == null)
				return;
			Component[] comps = go.GetComponentsInChildren<Component>(true);
			for (int i = 0; i < comps.Length; i++)
			{
				System.Type t = comps[i].GetType();
				if (t.Name == "TextMeshProUGUI" || t.Name == "Text")
				{
					PropertyInfo prop = t.GetProperty("text");
					if (prop != null)
					{
						prop.SetValue(comps[i], text, null);
						break;
					}
				}
			}
		}
	}

	/// <summary>Harmony patches that fix the "Take All" page/UI desync and the
	/// "put back fails until Sort is pressed" item-reference issue.</summary>
	internal static class BankPatches
	{
		/// <summary>After the game's Storage.TakeAll() empties the bank, re-sync the
		/// page state, the ForeignSlots binding and every slot UI (the game only clears
		/// item stacks and never refreshes the visible slots, leaving ghost icons and an
		/// "overflow" look; hidden-page slots also keep stale icons until touched again).</summary>
		internal static void StorageTakeAllPostfix(Storage __instance)
		{
			BankStorage bank = __instance as BankStorage;
			if (bank == null || Inventory.instance == null)
				return;

			// Keep the game's foreign-slot reference aligned with the current array.
			Inventory.instance.ForeignSlots = bank.Slots;

			// Safety clamp of the page pointer (never leave an out-of-range page).
			if (bank.CurrentPage < 0 || bank.CurrentPage >= bank.TotalPages)
				bank.CurrentPage = 0;

			// Refresh the header (page counter).
			if (Inventory.instance.storagePanelUI != null)
				Inventory.instance.storagePanelUI.UpdateStoragePanelUI(bank);

			// Force every slot UI to rebuild from its (now empty) stack. TakeAll calls
			// RemoveItem() and returns before UpdateSlot when a stack is fully moved, so
			// ghost icons would remain without this explicit refresh.
			for (int i = 0; i < bank.Slots.Length; i++)
			{
				SlotController sc = bank.Slots[i];
				if (sc != null && sc.slot != null)
					sc.slot.UpdateSlot();
			}

			// Re-apply page visibility so only the current page stays active.
			if (BankInventoryPlugin.Instance != null)
				BankInventoryPlugin.Instance.RefreshAfterTakeAll(bank);
		}

		/// <summary>Before any move-into-storage operation, rebuild a null item
		/// reference. TakeAll leaves some backpack stacks without an ItemReference and
		/// MoveToOtherInventory() then silently fails (SlotController.cs:666). Sort
		/// "fixes" it by re-adding every item; this patch fixes the root cause instead.</summary>
		internal static void MoveToOtherInventoryPrefix(SlotController __instance)
		{
			ItemStack stack = __instance.itemStack;
			if (stack != null && stack.itemId > -1 && stack.itemAmount > 0 && stack.itemReference == null)
			{
				stack.SetItemReference();
			}
		}

		/// <summary>Before the game dispatches the "special" save/load hooks to
		/// DontDestroyOnLoad objects, make sure the bank GameObject is active: the hook
		/// loop (SaveController.ExecuteChildSaveLoadFunctions) only calls SavableScript
		/// hooks on active-in-hierarchy objects, and on a cold load (Continue / Load from
		/// the main menu) the bank is still inactive because the world doesn't exist yet.
		/// Without this, OnLoadingGameSpecial() is skipped and the bank starts from its
		/// empty freshly-created storageSlots even though its items are in the save file —
		/// the "items vanished after resuming (mines autosave)" report. Activating is
		/// safe here: the bank needs no Storage.Start()/Initialize() while active
		/// (BankStorage.Setup marks the base lifecycle done), and once the world loads
		/// the bank is supposed to be active anyway.</summary>
		internal static void DontDestroyOnLoadHooksPrefix()
		{
			BankStorage bank = BankStorage.Instance;
			if (bank != null && !bank.gameObject.activeSelf)
			{
				bank.gameObject.SetActive(true);
			}
		}
	}

	/// <summary>"Same kind of item" for the Stack feature: the item ID plus, for liquid
	/// containers, the liquid inside (inspired by LOMS' Inventory Tweaks).</summary>
	internal readonly struct ItemKind : System.IEquatable<ItemKind>
	{
		private const int NoLiquid = -1;

		public readonly int ItemId;
		public readonly int LiquidId;

		private ItemKind(int itemId, int liquidId)
		{
			ItemId = itemId;
			LiquidId = liquidId;
		}

		public static ItemKind Of(ItemStack stack)
		{
			ItemLiquidData liquid = stack.Meta != null ? ItemMetaUtilities.GetMetaOfType<ItemLiquidData>(stack.Meta) : null;
			bool hasLiquid = liquid != null && liquid.liquidItem != null
				&& ItemLiquidData.IsGreaterThan(liquid.GetLiquidAmount(stack.itemAmount), 0f);
			return new ItemKind(stack.itemId, hasLiquid ? liquid.liquidItem.ID : NoLiquid);
		}

		/// <summary>True for a stack holding at least one item.</summary>
		public static bool HasItem(ItemStack stack)
		{
			return stack != null && stack.itemId != -1 && stack.itemAmount > 0;
		}

		public bool Equals(ItemKind other) => ItemId == other.ItemId && LiquidId == other.LiquidId;

		public override bool Equals(object obj) => obj is ItemKind other && Equals(other);

		public override int GetHashCode() => ItemId * 397 ^ LiquidId;

		public static bool operator ==(ItemKind a, ItemKind b) => a.Equals(b);

		public static bool operator !=(ItemKind a, ItemKind b) => !a.Equals(b);
	}
}

