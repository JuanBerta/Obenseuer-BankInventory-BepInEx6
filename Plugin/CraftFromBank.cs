using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using OS.Items;
using UnityEngine;

namespace BankInventoryMod
{
	/// <summary>
	/// Take ingredients from the bank: while a crafting station is open with a recipe shown, a button moves only
	/// the missing ingredients from the bank into the station's input slots (the game's own matching decides what
	/// counts: item groups, liquids in containers, ammo). At a furniture workbench it moves the missing materials
	/// into your inventory. The items really move, so the game (and other crafting mods) craft as usual.
	/// </summary>
	internal static class CraftFromBank
	{
		internal static ConfigEntry<bool> Enabled;
		internal static ConfigEntry<bool> AutoFill;
		internal static ConfigEntry<bool> UseStolen;
		internal static ConfigEntry<string> FillContainerBy;
		internal static ConfigEntry<bool> SortOnCraft, AutoPower;
		internal static ConfigEntry<string> SortOutputsTo;
		internal static ConfigEntry<bool> ColourRecipes;
		private static ManualLogSource log;
		internal static ManualLogSource DiagLog { get { return log; } }

		internal static void Init(ConfigFile cfg, ManualLogSource logger, GameObject host)
		{
			log = logger;
			Enabled = cfg.Bind("Crafting", "TakeIngredientsButton", true,
				"While a crafting station or furniture workbench is open, show a button that moves the missing ingredients from the bank into the station (or your inventory, for furniture).");
			ManufacturingAutoFill.CtrlFillAll = cfg.Bind("Crafting", "CtrlClickFillsAll", true,
				"Ctrl + click on Fill at a barrel or fermenter keeps filling containers from the station, your inventory and the bank until the liquid or the containers run out.");
			AutoFill = cfg.Bind("Crafting", "AutoFillOnRecipe", false,
				"Move the missing ingredients automatically whenever you pick a recipe (or change the amount) at a crafting station.");
			FillContainerBy = cfg.Bind("Crafting", "FillContainerBy", "HighestMultiplier",
				new ConfigDescription("Which container goes in first for Fill at a barrel or fermenter and for any recipe whose output goes into a Liquid Container (Purify water, Saline...). HighestMultiplier: the container whose price multiplier for the liquid is highest (wine and glass bottles), even when it is small. LargestSize: the container that holds the most liquid, so one fill uses the fewest containers.",
					new AcceptableValueList<string>("HighestMultiplier", "LargestSize")));
			UseStolen = cfg.Bind("Crafting", "UseStolenItems", false,
				"Also use items in the bank that are owned by someone else (stolen).");
			ColourRecipes = cfg.Bind("Crafting", "ColourRecipes", true,
				"In a crafting station's recipe list, colour the name green when your inventory plus the bank (plus what is already in the station) has everything for one craft, and red when something is missing.");
			SortOnCraft = cfg.Bind("Crafting", "SortStationOnCraft", true,
				"Each time a craft starts at a station, sort the station: ingredients and usable containers first, finished outputs (full bottles...) after them, or to the bank with SortOutputsTo = Bank;, then top up the ingredients from your inventory and the bank. Keeps repeated crafting going instead of stopping on full slots or the wrong container.");
			SortOutputsTo = cfg.Bind("Crafting", "SortOutputsTo", "Station",
				new ConfigDescription("Where SortStationOnCraft puts what the recipe can't use (finished outputs). Station: they stay in the station, grouped after the ingredients. Bank: they go to the bank.",
					new AcceptableValueList<string>("Station", "Bank")));
			AutoPower = cfg.Bind("Crafting", "AutoPowerStations", true,
				"Turn a station on when a craft starts there, and off again when its last craft finishes (only stations this turned on).");
			RecipeListReuse.Enabled = cfg.Bind("Crafting", "ReuseRecipeButtons", true,
				"Keep a station's recipe buttons and reuse them instead of recreating them all on every change. Much less stutter when crafting. Takes effect after a restart.").Value;
			if (RecipeListReuse.Enabled)
				try { new Harmony("com.juanberta.obenseuer.bankinventory.listreuse").PatchAll(typeof(RecipeListReuse)); }
				catch (Exception e) { RecipeListReuse.Enabled = false; if (log != null) log.LogError("Patch skipped (recipe button reuse): " + e.Message); }
			try { new Harmony("com.juanberta.obenseuer.bankinventory.assist").PatchAll(typeof(CraftFromBank.Assist)); }
			catch (Exception e) { logger.LogWarning("Station assist patches: " + e.Message); }
			try { new Harmony("com.juanberta.obenseuer.bankinventory.craft").PatchAll(typeof(CraftFromBank.Hooks)); }
			catch (Exception e) { logger.LogWarning("Craft from bank patches: " + e.Message); }
			host.AddComponent<CraftFromBankUI>();
			TenementFromBank.Init(cfg, logger);
		}

		// ---- What the player is looking at ----

		private static Recipe lastRecipe;
		private static CraftingBase lastStation;
		internal static int ShownMultiplier = 1;
		internal static int Amount = 1;   // how many crafts / pieces of furniture to gather for
		private static RecipeInfoUI recipePanel;

		// The recipe to fill for: the one the info panel shows, or else the last one you hovered or
		// picked at this same station (some stations only show the panel while you hover a recipe).
		internal static Recipe ShownRecipe
		{
			get
			{
				try
				{
					CraftingBase cur = CraftingBase.currentCraftingBase;
					if (cur == null || cur != lastStation) return null;
					if (recipePanel != null && recipePanel.gameObject.activeInHierarchy && recipePanel.CurrentRecipe() != null)
						return recipePanel.CurrentRecipe();
					return lastRecipe;
				}
				catch (Exception) { return null; }
			}
		}

		internal static BuildingSystem.FurnitureInfo ShownFurniture;
		private static Recipe autoRecipe;
		private static int autoMultiplier;
		internal static bool AutoPending;

		internal static CraftingBase Station
		{
			get
			{
				try { return CraftingBase.currentCraftingBase != null && CraftingBase.currentCraftingBase.InputOutputStorage != null ? CraftingBase.currentCraftingBase : null; }
				catch (Exception) { return null; }
			}
		}

		internal static bool WorkbenchOpen
		{
			get
			{
				try
				{
					if (ShopController.instance == null || !ShopController.instance.menuIsOpen) return false;
					return Traverse.Create(ShopController.instance).Field("currentCrafting").GetValue<object>() is FurnitureCrafting;
				}
				catch (Exception) { return false; }
			}
		}

		internal static TaskItemBlueprint ShownBlueprint
		{
			get { return ShownFurniture != null ? ShownFurniture.taskItem as TaskItemBlueprint : null; }
		}

		// A cheap fingerprint of everything a craft plan depends on (the station's slots, your inventory, the bank).
		// Plans are only recomputed when it changes, so an open station does not rescan the bank every few frames.
		internal static int StockSignature(CraftingBase st)
		{
			unchecked
			{
				int h = 17;
				try
				{
					if (st != null)
					{
						h = h * 31 + st.GetHashCode();
						SlotController[] io = st.InputOutputStorage != null ? st.InputOutputStorage.Slots : null;
						if (io != null) foreach (SlotController sc in io) if (sc != null && sc.itemStack != null) h = h * 31 + sc.itemStack.itemId * 7 + sc.itemStack.itemAmount;
					}
					if (Inventory.instance != null && Inventory.instance.Slots != null)
						foreach (SlotController sc in Inventory.instance.Slots) if (sc != null && sc.itemStack != null) h = h * 31 + sc.itemStack.itemId * 11 + sc.itemStack.itemAmount;
					BankStorage bank = BankStorage.Instance;
					if (bank != null && bank.Slots != null)
						foreach (SlotController sc in bank.Slots) if (sc != null && sc.itemStack != null) h = h * 31 + sc.itemStack.itemId * 13 + sc.itemStack.itemAmount;
					h = h * 31 + (UseStolen != null && UseStolen.Value ? 1 : 0);
				}
				catch (Exception) { }
				return h;
			}
		}

		// ---- Bank stacks that may be used ----

		internal static IEnumerable<SlotController> BankSlots()
		{
			BankStorage bank = BankStorage.Instance;
			if (bank == null || bank.Slots == null) yield break;
			foreach (SlotController sc in bank.Slots)
			{
				if (sc == null || sc.itemStack == null || sc.itemStack.itemId < 0 || sc.itemStack.itemAmount <= 0) continue;
				if (sc.itemStack.itemId == 14930) continue;   // the Backpack item is never moved
				if (!UseStolen.Value && sc.itemStack.ownerId > 1) continue;
				if (sc.itemStack.itemReference == null) sc.itemStack.SetItemReference();
				if (sc.itemStack.itemReference == null || sc.itemStack.itemReference.Item == null) continue;
				yield return sc;
			}
		}

		// ---- Which stacks can satisfy a requirement ----

		// The bank can hold thousands of stacks. Testing every one of them for every ingredient of every recipe took
		// about 20 ms per recipe, which made cooking stations stutter. A stack can only count if it IS the ingredient
		// or CONTAINS it as a liquid, so we index the stacks by those ids once per frame and test only the matches.
		private sealed class StockIndex
		{
			internal int Frame = -1;
			internal readonly List<SlotController> Slots = new List<SlotController>();
			internal readonly Dictionary<int, List<int>> ById = new Dictionary<int, List<int>>();   // id -> positions in Slots

			internal void Build(IEnumerable<SlotController> source)
			{
				Slots.Clear(); ById.Clear();
				foreach (SlotController sc in source)
				{
					int pos = Slots.Count;
					Slots.Add(sc);
					Add(sc.itemStack.itemId, pos);
					ItemLiquidData liquid = sc.itemStack.GetMetaOfType<ItemLiquidData>();
					if (liquid != null && liquid.liquidItem != null) Add(liquid.liquidItem.ID, pos);
				}
			}

			private void Add(int id, int pos)
			{
				List<int> list;
				if (!ById.TryGetValue(id, out list)) ById[id] = list = new List<int>();
				list.Add(pos);
			}
		}

		private static readonly StockIndex bankIndex = new StockIndex(), allIndex = new StockIndex();

		// The stacks that might count for this requirement, in the same order as a full scan (inventory, then bank).
		private static List<SlotController> Candidates(Recipe.RecipeRequirementData r, bool includeInventory)
		{
			StockIndex index = includeInventory ? allIndex : bankIndex;
			if (index.Frame != Time.frameCount)
			{
				index.Build(includeInventory ? InventoryAndBank() : BankSlots());
				index.Frame = Time.frameCount;
			}
			var positions = new SortedSet<int>();
			List<int> found;
			if (r.requiredItem != null && index.ById.TryGetValue(r.requiredItem.ID, out found)) positions.UnionWith(found);
			if (r.isGroup && r.groupData != null)
				foreach (ItemGroupData.Groupitem g in r.groupData.itemGroup)
					if (g.item != null && index.ById.TryGetValue(g.item.ID, out found)) positions.UnionWith(found);
			var result = new List<SlotController>(positions.Count);
			foreach (int pos in positions) result.Add(index.Slots[pos]);
			return result;
		}

		// Called when stacks are moved, so a plan made later in the same frame doesn't use an old index.
		private static void ForgetStockIndex() { bankIndex.Frame = allIndex.Frame = -1; }

		// ---- Crafting station: plan with the game's own requirement matching ----

		internal struct Move { public SlotController From; public int Amount; }

		private static Recipe.RecipeRequirementData Copy(Recipe.RecipeRequirementData r)
		{
			return new Recipe.RecipeRequirementData
			{
				requiredItem = r.requiredItem, requiredAmount = r.requiredAmount, isGroup = r.isGroup,
				groupAllowMixed = r.groupAllowMixed, groupData = r.groupData, groupActiveItemID = r.groupActiveItemID
			};
		}

		private static bool IsTool(Item item)
		{
			return item != null && item.Categories != null && (item.Categories.Contains("Utility") || item.Categories.Contains("Tableware"));
		}

		// What to move from the bank so the station has everything; missing = requirements the bank can't cover.
		internal static List<Move> PlanStation(CraftingBase station, Recipe recipe, int multiplier, out int stillMissing, out int missingBefore, bool includeInventory = false)
		{
			var moves = new List<Move>();
			stillMissing = 0; missingBefore = 0;
			if (station == null || recipe == null) return moves;
			if (recipe.Input == null) recipe.SetItems();
			if (recipe.Input == null) return moves;
			// Liquid fill recipes (the game's synthetic "fill the container" recipe) have no inputs; the
			// requirement is a usable liquid container, matched the same way the game checks it.
			bool noInputs = true;
			foreach (var _in in recipe.Input) { noInputs = false; break; }
			if (noInputs && recipe.variantItemCategory == VariantCategory.LiquidContainer)
			{
				PlanFillContainer(station, recipe, includeInventory, moves, out stillMissing, out missingBefore);
				return moves;
			}
			Recipe.RecipeRequirementData[] reqs = CraftingBaseHelperFunctions.CreateRequirements(recipe, true);
			int mult = Mathf.Max(1, multiplier);
			// Tools (utility items, tableware) are needed once, not once per craft; everything else is used up
			// each time. The game's "non-executable" requirements can't be used to tell them apart: that list
			// also zeroes water, which made a big batch ask for only one craft's worth of it.
			for (int i = 0; i < reqs.Length; i++)
				if (!IsTool(reqs[i].requiredItem)) reqs[i].requiredAmount *= mult;
			foreach (ItemStack st in station.InputSlots)
			{
				if (st == null || st.itemId < 0 || st.itemAmount <= 0) continue;
				for (int j = 0; j < reqs.Length; j++) reqs[j] = CraftingBaseHelperFunctions.ProcessRequirementWithItemStack(reqs[j], st, recipe);
			}
			var used = new Dictionary<SlotController, int>();
			foreach (var r in reqs)
			{
				if (r.requiredAmount <= 0.0001f) continue;
				missingBefore++;
				foreach (SlotController sc in Candidates(r, includeInventory))
				{
					if (r.requiredAmount <= 0.0001f) break;
					int taken; used.TryGetValue(sc, out taken);
					int left = sc.itemStack.itemAmount - taken;
					if (left <= 0) continue;
					var test = Copy(r);
					float before = test.requiredAmount;
					// How much the whole stack could give. Kept small enough for float precision
					// (1e9 - 1 is still 1e9 as a float, which made every stack look useless).
					const float probe = 100000f;
					test.requiredAmount = probe;
					test = CraftingBaseHelperFunctions.ProcessRequirementWithItemStack(test, sc.itemStack, recipe);
					float give = probe - test.requiredAmount;
					if (give <= 0.0001f) continue;
					float per = give / sc.itemStack.itemAmount;
					int k = Mathf.Min(left, Mathf.CeilToInt(before / per - 0.0001f));
					if (k <= 0) continue;
					if (r.isGroup && !r.groupAllowMixed && r.groupActiveItemID < 0) r.groupActiveItemID = sc.itemStack.itemId;
					moves.Add(new Move { From = sc, Amount = k });
					used[sc] = taken + k;
					r.requiredAmount = Mathf.Max(0f, before - k * per);
				}
				if (r.requiredAmount > 0.0001f) stillMissing++;
			}
			PlanVariant(station, recipe, mult, includeInventory, used, moves, ref stillMissing, ref missingBefore);
			return moves;
		}

		// A recipe's variant item (the "Liquid Container" of Plörö, coffee and similar) is not an ingredient: the game keeps it in
		// recipe.variantItemCategory and checks it with ItemVariantManager.StoragePanelsHasVariant. Ask the same question here.
		private static bool HasVariant(Recipe recipe, ItemStack[] slots, int n, Item liquid)
		{
			return ItemVariantManager.instance.StoragePanelsHasVariant(recipe.variantItemCategory, slots, n, liquid, null, recipe.NoOutputs());
		}

		private static void PlanVariant(CraftingBase station, Recipe recipe, int mult, bool includeInventory, Dictionary<SlotController, int> used, List<Move> moves, ref int stillMissing, ref int missingBefore)
		{
			try
			{
				if (recipe.variantItemCategory == VariantCategory.None || ItemVariantManager.instance == null) return;
				Item liquid;
				CraftingBaseHelperFunctions.StorageHasRequiredItems(recipe, new ItemStack[0], out liquid);
				int need = recipe.variantItemAmount * mult;
				if (need <= 0) need = 1;
				ItemStack[] have = station.InputSlots;
				int present = 0;
				if (HasVariant(recipe, have, 1, liquid))
				{
					int lo = 1, hi = need;
					if (HasVariant(recipe, have, hi, liquid)) lo = hi;
					else while (hi - lo > 1) { int mid = (lo + hi) / 2; if (HasVariant(recipe, have, mid, liquid)) lo = mid; else hi = mid; }
					present = lo;
				}
				if (present >= need) return;
				missingBefore++;
				int left = need - present;
				IEnumerable<SlotController> pool = includeInventory ? InventoryAndBank() : BankSlots();
				if (recipe.variantItemCategory == VariantCategory.LiquidContainer) pool = RankContainers(recipe, pool);
				foreach (SlotController sc in pool)
				{
					if (left <= 0) break;
					int taken; used.TryGetValue(sc, out taken);
					int avail = sc.itemStack.itemAmount - taken;
					if (avail <= 0) continue;
					if (!HasVariant(recipe, new[] { sc.itemStack }, 1, liquid)) continue;
					int k = Mathf.Min(avail, left);
					moves.Add(new Move { From = sc, Amount = k });
					used[sc] = taken + k;
					left -= k;
				}
				if (left > 0) stillMissing++;
			}
			catch (Exception) { }
		}

		// A container the game accepts for filling: a Liquid Container holding this liquid (or empty), not full, with a size.
		private static void PlanFillContainer(CraftingBase station, Recipe recipe, bool includeInventory, List<Move> moves, out int stillMissing, out int missingBefore)
		{
			stillMissing = 0; missingBefore = 0;
			Item liquid = null;
			foreach (KeyValuePair<Item, float> o in recipe.Output)
				if (o.Key != null && o.Key.Categories != null && o.Key.Categories.Contains("Liquid")) { liquid = o.Key; break; }
			if (liquid == null) return;
			foreach (ItemStack st in station.InputSlots)
				if (IsUsableFillContainer(st, liquid)) return;   // the station already has one
			missingBefore = 1;
			// FillContainerBy = LargestSize puts the biggest container first instead.
			// The container with the highest value multiplier (liquidValueFactor: wine and glass bottles multiply the
			// liquid's price) goes in first. Same multiplier: the one that gives the most valuable result, then the larger.
			float available = 0f;
			foreach (KeyValuePair<Item, float> o in recipe.Output)
				if (o.Key != null && o.Key.ID == liquid.ID) { available = o.Value; break; }
			SlotController best = null; float bestScore = -1f, bestSize = -1f, bestFactor = -1f;
			foreach (SlotController sc in (includeInventory ? InventoryAndBank() : BankSlots()))
			{
				if (!IsUsableFillContainer(sc.itemStack, liquid)) continue;
				float size = ItemLiquidData.GetContainerSizeFromItem(sc.itemStack.Meta, liquid);
				float score = FillValue(sc.itemStack, liquid, size, available);
				float factor = FactorOf(sc.itemStack);
				bool bySize = FillContainerBy != null && FillContainerBy.Value == "LargestSize";
				bool better;
				if (best == null) better = true;
				else if (bySize)   // the biggest container first; same size: the higher multiplier, then the more valuable result
					better = size > bestSize + 0.001f
						|| (size >= bestSize - 0.001f && (factor > bestFactor + 0.001f || (factor >= bestFactor - 0.001f && score > bestScore + 0.001f)));
				else
					better = factor > bestFactor + 0.001f
						|| (factor >= bestFactor - 0.001f && (score > bestScore + 0.001f || (score >= bestScore - 0.001f && size > bestSize)));
				if (better)
				{
					best = sc; bestScore = score; bestSize = size; bestFactor = factor;
				}
			}
			if (best != null) moves.Add(new Move { From = best, Amount = 1 });
			else stillMissing = 1;
		}

		// Any recipe whose output goes into a Liquid Container (Purify water, Saline, distilling...): order the
		// candidate containers by the FillContainerBy setting, the same as Fill at a barrel or fermenter.
		private static IEnumerable<SlotController> RankContainers(Recipe recipe, IEnumerable<SlotController> pool)
		{
			Item liquid = null; float available = 0f;
			try
			{
				if (recipe.Output != null)
					foreach (KeyValuePair<Item, float> o in recipe.Output)
						if (o.Key != null && o.Key.Categories != null && o.Key.Categories.Contains("Liquid")) { liquid = o.Key; available = o.Value; break; }
			}
			catch (Exception) { }
			var list = new List<SlotController>(pool);
			if (liquid == null) return list;
			bool bySize = FillContainerBy != null && FillContainerBy.Value == "LargestSize";
			var key = new Dictionary<SlotController, float[]>();
			foreach (SlotController sc in list)
			{
				float size = 0f, factor = 0f, score = 0f;
				try
				{
					if (sc != null && sc.itemStack != null && sc.itemStack.itemReference != null && sc.itemStack.itemReference.Item != null)
					{
						size = ItemLiquidData.GetContainerSizeFromItem(sc.itemStack.Meta, liquid);
						if (float.IsNaN(size) || float.IsInfinity(size)) size = 0f;
						factor = FactorOf(sc.itemStack);
						score = FillValue(sc.itemStack, liquid, size, available);
					}
				}
				catch (Exception) { }
				key[sc] = bySize ? new[] { size, factor, score } : new[] { factor, score, size };
			}
			list.Sort((a, b) =>
			{
				float[] x = key[a], y = key[b];
				for (int i = 0; i < 3; i++) { if (Mathf.Abs(x[i] - y[i]) > 0.001f) return y[i].CompareTo(x[i]); }
				return 0;
			});
			return list;
		}

		// What the filled container would sell for: its own value plus the liquid it takes times the liquid's
		// value and the container's price factor (the same formula the game's item price uses).
		private static float FillValue(ItemStack st, Item liquid, float size, float available)
		{
			float amount = available > 0.0001f ? Mathf.Min(size, available) : size;
			return st.itemReference.Item.Value + amount * liquid.Value * FactorOf(st);
		}

		// The container's price multiplier for the liquid it holds (1 for a plain container).
		private static float FactorOf(ItemStack st)
		{
			ItemLiquidData ld = st.GetMetaOfType<ItemLiquidData>();
			if (ld == null)
			{
				ItemEmptyLiquidContainerData empty = st.GetMetaOfType<ItemEmptyLiquidContainerData>();
				if (empty != null && empty.filledItem != null && empty.filledItem.Item != null)
					ld = empty.filledItem.Item.GetMetaOfType<ItemLiquidData>();
			}
			return ld != null && ld.liquidValueFactor > 0f ? ld.liquidValueFactor : 1f;
		}

		private static bool IsUsableFillContainer(ItemStack st, Item liquid)
		{
			if (st == null || st.itemId < 0 || st.itemAmount <= 0) return false;
			if (st.itemReference == null || st.itemReference.Item == null) return false;
			if (st.itemReference.Item.Categories == null || !st.itemReference.Item.Categories.Contains("Liquid Container")) return false;
			ItemLiquidData liq = st.GetMetaOfType<ItemLiquidData>();
			if (liq != null && liq.liquidItem != null)
			{
				if (liq.liquidItem.ID != liquid.ID || liq.IsMaxAmount(st.itemAmount)) return false;
			}
			float size = ItemLiquidData.GetContainerSizeFromItem(st.Meta, liquid);
			return !float.IsNaN(size) && !float.IsInfinity(size) && size > 0.0001f;
		}

		internal static string FillStation(CraftingBase station, Recipe recipe, int multiplier, bool includeInventory = false)
		{
			int still, before;
			List<Move> moves = PlanStation(station, recipe, multiplier, out still, out before, includeInventory);
			if (before == 0) return "The station already has everything for this recipe.";
			if (moves.Count == 0) return "The bank has none of the missing ingredients.";
			Storage target = station.InputOutputStorage;
			int movedStacks = 0, full = 0;
			foreach (Move m in moves)
			{
				ItemStack st = m.From.itemStack;
				Item item = st.itemReference.Item;
				object[] meta = Item.CloneMeta(st.Meta);
				int remaining = target.AddItemAndReturnRemaining(item, m.Amount, st.ownerId, meta);
				int moved = m.Amount - Mathf.Max(0, remaining);
				if (moved <= 0) { full++; continue; }
				Shrink(m.From, moved);
				movedStacks++;
			}
			Refresh(target);
			try { station.CheckItems(true); } catch (Exception) { }
			if (movedStacks == 0) return "The station has no room for the ingredients.";
			string msg = "Moved " + movedStacks + " stack" + (movedStacks > 1 ? "s" : "") + " from the bank.";
			if (full > 0) msg += " The station ran out of room.";
			else if (still > 0) msg += " The bank didn't have everything (" + still + " ingredient" + (still > 1 ? "s" : "") + " still missing).";
			return msg;
		}

		// ---- Furniture workbench: blueprint materials into the inventory ----

		internal static List<Move> PlanBlueprint(TaskItemBlueprint bp, int count, out int stillMissing, out int missingBefore)
		{
			var moves = new List<Move>();
			stillMissing = 0; missingBefore = 0;
			if (bp == null || bp.resourceItems == null || Inventory.instance == null) return moves;
			var used = new Dictionary<SlotController, int>();
			foreach (var res in bp.resourceItems)
			{
				if (res == null || res.item == null || res.item.Item == null) continue;   // furniture parts aren't items
				int have = Mathf.FloorToInt(Inventory.instance.CountItems(res.item));
				int need = res.amount * Mathf.Max(1, count) - have;
				if (need <= 0) continue;
				missingBefore++;
				foreach (SlotController sc in BankSlots())
				{
					if (need <= 0) break;
					if (sc.itemStack.itemId != res.item.ID) continue;
					int taken; used.TryGetValue(sc, out taken);
					int k = Mathf.Min(need, sc.itemStack.itemAmount - taken);
					if (k <= 0) continue;
					moves.Add(new Move { From = sc, Amount = k });
					used[sc] = taken + k;
					need -= k;
				}
				if (need > 0) stillMissing++;
			}
			return moves;
		}

		internal static string FillBlueprint(TaskItemBlueprint bp, int count)
		{
			int still, before;
			List<Move> moves = PlanBlueprint(bp, count, out still, out before);
			if (before == 0) return "You already carry all the materials.";
			if (moves.Count == 0) return "The bank has none of the missing materials.";
			int movedStacks = 0, full = 0;
			foreach (Move m in moves)
			{
				ItemStack st = m.From.itemStack;
				Item item = st.itemReference.Item;
				if (!Inventory.instance.InventoryIsNotFull(item.ID, st.ownerId, m.Amount, st.Meta)) { full++; continue; }
				int remaining = ItemOperations.AddItemAndReturnRemaining(item, st.ownerId, null, Item.CloneMeta(st.Meta), m.Amount);
				int moved = m.Amount - Mathf.Max(0, remaining);
				if (moved <= 0) { full++; continue; }
				Shrink(m.From, moved);
				movedStacks++;
			}
			try { Inventory.instance.UpdateAllSlots(); } catch (Exception) { }
			RefreshWorkbench();
			if (movedStacks == 0) return "Your inventory has no room for the materials.";
			string msg = "Moved " + movedStacks + " stack" + (movedStacks > 1 ? "s" : "") + " from the bank to your inventory.";
			if (full > 0) msg += " Your inventory ran out of room.";
			else if (still > 0) msg += " The bank didn't have everything.";
			return msg;
		}

		// The workbench only redraws its material counts and Craft button when you select a blueprint,
		// so after moving materials we ask the game to redraw the selected one. Same calls the game makes
		// on selection, minus rebuilding the 3D preview.
		private static void RefreshWorkbench()
		{
			try
			{
				if (!WorkbenchOpen) return;
				var ui = Traverse.Create(ShopController.instance).Property("ShopUI").GetValue<ShopBaseUI>();
				if (ui == null || ui.currentSelection == null || ui.furnitureInfoUI == null) return;
				BuildingSystem.FurnitureInfo info = ui.currentSelection.buildObject;
				ui.furnitureInfoUI.UpdateFurnitureInfo(info, null, ui.currentSelection.shopSlotType);
				// Redrawing resets the time to the full crafting time; put the remaining time back if this one is being made.
				BaseCrafting crafting = ui.CurrentCrafting;
				if (ui.IsCrafting() && crafting != null && info.taskItem == crafting.currentBlueprint)
					ui.furnitureInfoUI.SetCraftingTime(crafting.craftingLength - crafting.currentCraftingTime);
				ui.UpdateButton();
			}
			catch (Exception e) { UnityEngine.Debug.LogWarning("Bank Inventory: couldn't refresh the workbench: " + e.Message); }
		}

		// ---- How many crafts the station + bank can cover ----

		internal const int MaxAmount = 999;
		private const float MaxLiters = 10000f;

		// ---- Liquid recipes: the amount is shown and typed in liters ----

		// How many liters one craft of this recipe makes (its first liquid output); 0 = the recipe makes no liquid.
		// A fermenter makes 0.1 L per craft, a distillery for example 7 L.
		internal static float LitersPerCraft(Recipe recipe)
		{
			try
			{
				if (recipe == null) return 0f;
				if (recipe.Output == null) recipe.SetItems();
				foreach (KeyValuePair<Item, float> o in recipe.Output)
					if (o.Key != null && o.Value > 0f && o.Key.Categories != null && o.Key.Categories.Contains("Liquid")) return o.Value;
			}
			catch (Exception) { }
			return 0f;
		}

		// The most crafts that can be asked for. 999 crafts is only 99.9 L in a fermenter, so liquid recipes
		// are limited by liters instead.
		internal static int AmountCap(Recipe recipe)
		{
			float liters = LitersPerCraft(recipe);
			int cap = liters > 0f ? Mathf.Max(MaxAmount, Mathf.RoundToInt(MaxLiters / liters)) : MaxAmount;
			return Mathf.Min(cap, StationCap(recipe));
		}

		// A kettle, fermenter, still... only holds so much. Same limit the game applies to one batch:
		// capacity (in deciliters) against the recipe's liquid input or output, whichever is larger.
		private static int StationCap(Recipe recipe)
		{
			try
			{
				var mp = Station as manufacturingProcess;
				if (mp == null || recipe == null) return int.MaxValue;
				float perCraft = Mathf.Max(mp.GetRecipeInputLiquidAmount(recipe), mp.GetRecipeOutputLiquidAmount(recipe));
				if (perCraft <= 0f) return int.MaxValue;   // no liquid in the recipe: the tank doesn't limit it
				return Mathf.Max(1, Mathf.FloorToInt(mp.capacity / 10f / perCraft + 0.001f));
			}
			catch (Exception) { return int.MaxValue; }
		}

		// "24" for ordinary recipes, "2.4L" for liquid ones.
		internal static string AmountText(int crafts, float litersPerCraft)
		{
			if (litersPerCraft <= 0f) return crafts.ToString();
			return ((float)Math.Round(crafts * (double)litersPerCraft, 1)).ToString("0.#") + "L";
		}

		internal static int MaxStation(CraftingBase station, Recipe recipe)
		{
			int still, before;
			Func<int, bool> ok = n => { PlanStation(station, recipe, n, out still, out before); return still == 0; };
			if (!ok(1)) return 0;
			int lo = 1, hi = 2, cap = AmountCap(recipe);
			while (hi <= cap && ok(hi)) { lo = hi; hi *= 2; }
			if (hi > cap) { if (ok(cap)) return cap; hi = cap; }
			while (hi - lo > 1) { int mid = (lo + hi) / 2; if (ok(mid)) lo = mid; else hi = mid; }
			return lo;
		}

		internal static int MaxBlueprint(TaskItemBlueprint bp)
		{
			if (bp == null || bp.resourceItems == null || Inventory.instance == null) return 0;
			int max = MaxAmount; bool any = false;
			foreach (var res in bp.resourceItems)
			{
				if (res == null || res.item == null || res.item.Item == null || res.amount <= 0) continue;
				any = true;
				int have = Mathf.FloorToInt(Inventory.instance.CountItems(res.item)) + TenementFromBank.BankCount(res.item.ID);
				max = Mathf.Min(max, have / res.amount);
			}
			return any ? max : 0;
		}

		// ---- Back to the bank ----

		// Puts a stack into the bank, growing it by a page if it's full. Returns how many went in.
		private static int ToBank(Item item, int amount, int owner, object[] meta)
		{
			BankStorage bank = BankStorage.Instance;
			if (bank == null || amount <= 0) return 0;
			int remaining = bank.AddItemAndReturnRemaining(item, amount, owner, Item.CloneMeta(meta));
			for (int tries = 0; remaining > 0 && tries < 3; tries++)
			{
				bank.ExpandByPage(Mathf.Max(1, bank.PageSize));
				remaining = bank.AddItemAndReturnRemaining(item, remaining, owner, Item.CloneMeta(meta));
			}
			bank.ClearNotUsableOwners();
			return amount - Mathf.Max(0, remaining);
		}

		private static IEnumerable<SlotController> Movable(SlotController[] slots)
		{
			if (slots == null) yield break;
			foreach (SlotController sc in slots)
			{
				if (sc == null || sc.itemStack == null || sc.itemStack.itemId < 0 || sc.itemStack.itemAmount <= 0) continue;
				if (sc.itemStack.itemId == 14930) continue;   // the Backpack item stays where it is
				if (sc.itemStack.itemReference == null) sc.itemStack.SetItemReference();
				if (sc.itemStack.itemReference == null || sc.itemStack.itemReference.Item == null) continue;
				yield return sc;
			}
		}

		internal static int StationReturnCount(CraftingBase station)
		{
			int n = 0;
			try { foreach (SlotController sc in Movable(station.InputOutputStorage.Slots)) n++; } catch (Exception) { }
			return n;
		}

		internal static string ReturnStation(CraftingBase station)
		{
			var list = new List<SlotController>(Movable(station.InputOutputStorage.Slots));
			int moved = 0;
			foreach (SlotController sc in list)
			{
				ItemStack st = sc.itemStack;
				int k = ToBank(st.itemReference.Item, st.itemAmount, st.ownerId, st.Meta);
				if (k <= 0) continue;
				Shrink(sc, k);
				moved++;
			}
			Refresh(station.InputOutputStorage);
			try { station.CheckItems(true); } catch (Exception) { }
			return moved == 0 ? "Nothing could be moved to the bank." : "Moved " + moved + " stack" + (moved > 1 ? "s" : "") + " from the station to the bank.";
		}

		private static List<SlotController> InventoryMaterials(TaskItemBlueprint bp)
		{
			var list = new List<SlotController>();
			if (bp == null || bp.resourceItems == null || Inventory.instance == null) return list;
			var ids = new HashSet<int>();
			foreach (var res in bp.resourceItems) if (res != null && res.item != null && res.item.Item != null) ids.Add(res.item.ID);
			foreach (SlotController sc in Movable(Inventory.instance.Slots))
				if (ids.Contains(sc.itemStack.itemId) && (UseStolen.Value || sc.itemStack.ownerId <= 1)) list.Add(sc);
			return list;
		}

		internal static int BlueprintReturnCount(TaskItemBlueprint bp) { return InventoryMaterials(bp).Count; }

		internal static string ReturnBlueprint(TaskItemBlueprint bp)
		{
			int moved = 0;
			foreach (SlotController sc in InventoryMaterials(bp))
			{
				ItemStack st = sc.itemStack;
				int k = ToBank(st.itemReference.Item, st.itemAmount, st.ownerId, st.Meta);
				if (k <= 0) continue;
				Shrink(sc, k);
				moved++;
			}
			try { Inventory.instance.UpdateAllSlots(); } catch (Exception) { }
			RefreshWorkbench();
			return moved == 0 ? "You carry none of this blueprint's materials." : "Moved " + moved + " stack" + (moved > 1 ? "s" : "") + " of materials to the bank.";
		}

		// Inventory first (only items you may use), then the bank. Used by auto-fill.
		private static IEnumerable<SlotController> InventoryAndBank()
		{
			if (Inventory.instance != null)
				foreach (SlotController sc in Movable(Inventory.instance.Slots))
					if (UseStolen.Value || sc.itemStack.ownerId <= 1) yield return sc;
			foreach (SlotController sc in BankSlots()) yield return sc;
		}

		// ---- Helpers ----

		internal static void Shrink(SlotController from, int moved)
		{
			ForgetStockIndex();
			ItemStack st = from.itemStack;
			st.itemAmount -= moved;
			if (st.itemAmount <= 0) from.RemoveItem();
			else if (from.slot != null) from.slot.UpdateSlot();
		}

		private static void Refresh(Storage target)
		{
			try
			{
				if (Inventory.instance != null)
				{
					if (Inventory.instance.storagePanelUI != null) Inventory.instance.storagePanelUI.UpdateStoragePanelUI(target);
					Inventory.instance.UpdateAllSlots();
				}
			}
			catch (Exception e) { if (log != null) log.LogWarning("Craft from bank refresh: " + e.Message); }
		}

		internal static void Notify(string text)
		{
			if (Notifications.instance != null) Notifications.instance.CreateNotification("Bank", text);
		}

		internal static void TickAuto()
		{
			if (!AutoPending) return;
			AutoPending = false;
			CraftingBase st = Station;
			if (st == null || ShownRecipe == null) return;
			int still, before;
			if (PlanStation(st, ShownRecipe, Amount, out still, out before).Count == 0) return;
			Notify(FillStation(st, ShownRecipe, Amount));
		}

		// ---- Station assist: sort the station before each craft, power it on and off with its crafts ----

		internal static class Assist
		{
			private static readonly HashSet<CraftingBase> poweredByUs = new HashSet<CraftingBase>();
			private static bool busy;

			[HarmonyPatch(typeof(manufacturing), "Craft")]
			[HarmonyPrefix]
			private static void CraftPrefix(manufacturing __instance)
			{
				if (busy || __instance == null) return;
				busy = true;
				try
				{
					if (AutoPower != null && AutoPower.Value) PowerUp(__instance);
					if (SortOnCraft != null && SortOnCraft.Value) Sort(__instance);
				}
				catch (Exception e) { if (log != null) log.LogWarning("Station assist: " + e.Message); }
				finally { busy = false; }
			}

			[HarmonyPatch(typeof(manufacturing), "OnCraftDone")]
			[HarmonyPostfix]
			private static void DonePostfix(manufacturing __instance)
			{
				try
				{
					if (__instance == null || !poweredByUs.Contains(__instance)) return;
					var list = Traverse.Create(__instance).Field("craftsInProgresses").GetValue<System.Collections.IList>();
					if (list != null && list.Count > 0) return;
					if (__instance.Autocraft) return;
					poweredByUs.Remove(__instance);
					if (__instance.On) __instance.Toggle(false);
				}
				catch (Exception e) { if (log != null) log.LogWarning("Station auto power off: " + e.Message); }
			}

			private static void PowerUp(manufacturing m)
			{
				if (m.AlwaysOn || m.On) return;
				m.Toggle(true);
				if (m.On) poweredByUs.Add(m);
			}

			// ---- Skip repeated list rebuilds ----

			// Each rebuild of a station's recipe list destroys and recreates a button per recipe (about 150 ms with ~290),
			// and one craft can ask for it several times in a row with nothing changed in between. When the request comes
			// within two frames of the last rebuild and everything that shapes the list is the same, keep the list.
			private static manufacturing builtFor;
			private static int builtSig, builtFrame = -10, builtCount;

			[HarmonyPatch(typeof(manufacturing), "CheckItems")]
			[HarmonyPrefix]
			private static bool CheckItemsPrefix(manufacturing __instance)
			{
				try
				{
					if (!IsShown(__instance)) return true;
					return !(ReferenceEquals(__instance, builtFor) && Time.frameCount - builtFrame <= 2
						&& builtCount > 0 && ListCount() == builtCount && ListSignature(__instance) == builtSig);
				}
				catch (Exception) { return true; }
			}

			[HarmonyPatch(typeof(manufacturing), "CheckItems")]
			[HarmonyPostfix]
			private static void CheckItemsPostfix(manufacturing __instance, bool __runOriginal)
			{
				try
				{
					if (!__runOriginal || !IsShown(__instance)) return;
					builtFor = __instance; builtFrame = Time.frameCount; builtCount = ListCount(); builtSig = ListSignature(__instance);
				}
				catch (Exception) { builtFor = null; }
			}

			// Learning a recipe changes what is listed.
			[HarmonyPatch(typeof(RecipeController), "AddRecipe", new Type[] { typeof(Recipe), typeof(bool), typeof(bool) })]
			[HarmonyPostfix]
			private static void AddRecipePostfix() { builtFor = null; }

			private static bool IsShown(manufacturing m)
			{
				return m != null && !m.Autocraft && ReferenceEquals(CraftingBase.currentCraftingBase, m);
			}

			private static int ListCount()
			{
				return ManufacturingPanel.instance.manufacturingPanelUI.recipeListUI.currentRecipes.Count;
			}

			private static int ListSignature(manufacturing m)
			{
				unchecked
				{
					int h = m.PoweredAndActive ? 17 : 31;
					h = h * 31 + Traverse.Create(m).Field("CraftingInProgress").GetValue<int>();
					h = h * 31 + m.EquipmentQualityWithUpgrades.GetHashCode();
					ItemStack[] slots = m.InputSlots;
					if (slots == null) return Time.frameCount;   // can't tell what is in the station: never skip
					foreach (ItemStack st in slots)
					{
						if (st == null) { h = h * 31; continue; }
						h = h * 31 + RuntimeHelpers.GetHashCode(st);
						h = h * 31 + st.itemId;
						h = h * 31 + st.itemAmount;
						ItemLiquidData liquid = st.GetMetaOfType<ItemLiquidData>();
						if (liquid != null && liquid.liquidItem != null) h = h * 31 + liquid.liquidItem.ID;
					}
					return h;
				}
			}

			// Take out every stack this recipe has no use for, then refill what's missing.
			private static void Sort(manufacturing m)
			{
				Recipe recipe = Traverse.Create(m).Field("selectedRecipe").GetValue<Recipe>();
				if (recipe == null || m.InputOutputStorage == null) return;
				if (recipe.Input == null) recipe.SetItems();
				Recipe.RecipeRequirementData[] reqs = CraftingBaseHelperFunctions.CreateRequirements(recipe, true);
				Item liquid = null;
				try { CraftingBaseHelperFunctions.StorageHasRequiredItems(recipe, new ItemStack[0], out liquid); } catch (Exception) { }
				bool variant = recipe.variantItemCategory != VariantCategory.None && ItemVariantManager.instance != null;
				int moved = 0;
				var slots = new List<SlotController>(Movable(m.InputOutputStorage.Slots));
				if (SortOutputsTo != null && SortOutputsTo.Value == "Bank")
				{
					foreach (SlotController sc in slots)
					{
						ItemStack st = sc.itemStack;
						if (Useful(recipe, reqs, st, variant, liquid)) continue;
						int k = ToBank(st.itemReference.Item, st.itemAmount, st.ownerId, st.Meta);
						if (k > 0) { Shrink(sc, k); moved++; }
					}
				}
				else moved = SortInPlace(m.InputOutputStorage, slots, recipe, reqs, variant, liquid);
				if (moved > 0) Refresh(m.InputOutputStorage);
				int still, before;
				if (PlanStation(m, recipe, 1, out still, out before, true).Count > 0) FillStation(m, recipe, 1, true);
				else if (moved > 0) { try { m.CheckItems(true); } catch (Exception) { } }
			}

			// Ingredients and usable containers first, then the outputs, each group with the same items together.
			// Takes every stack out and adds it back in that order (the game merges equal stacks as it adds).
			private static int SortInPlace(Storage storage, List<SlotController> slots, Recipe recipe, Recipe.RecipeRequirementData[] reqs, bool variant, Item liquid)
			{
				var keep = new List<KeyValuePair<ItemStack, bool>>();
				foreach (SlotController sc in slots) keep.Add(new KeyValuePair<ItemStack, bool>(sc.itemStack, Useful(recipe, reqs, sc.itemStack, variant, liquid)));
				bool anyOut = false; foreach (var kv in keep) if (!kv.Value) { anyOut = true; break; }
				if (!anyOut) return 0;
				var order = keep.OrderBy(kv => kv.Value ? 0 : 1).ThenBy(kv => kv.Key.itemReference.Item.Title).ToList();
				var saved = order.Select(kv => new { Item = kv.Key.itemReference.Item, Amount = kv.Key.itemAmount, Owner = kv.Key.ownerId, Meta = Item.CloneMeta(kv.Key.Meta, true) }).ToList();
				foreach (SlotController sc in slots) sc.RemoveItem();
				int lost = 0;
				foreach (var x in saved)
				{
					int rem = storage.AddItemAndReturnRemaining(x.Item, x.Amount, x.Owner, x.Meta);
					if (rem > 0) { int k = ToBank(x.Item, rem, x.Owner, x.Meta); lost += rem - k; }
				}
				if (lost > 0 && log != null) log.LogWarning("Station sort: " + lost + " item(s) did not fit back.");
				return saved.Count;
			}

			private static bool Useful(Recipe recipe, Recipe.RecipeRequirementData[] reqs, ItemStack st, bool variant, Item liquid)
			{
				for (int j = 0; j < reqs.Length; j++)
				{
					var t = Copy(reqs[j]);
					float before = t.requiredAmount = 100000f;
					t = CraftingBaseHelperFunctions.ProcessRequirementWithItemStack(t, st, recipe);
					if (before - t.requiredAmount > 0.0001f) return true;
				}
				if (variant)
				{
					try { if (HasVariant(recipe, new[] { st }, 1, liquid)) return true; } catch (Exception) { return true; }
				}
				return false;
			}
		}

		internal static class Hooks
		{
			[HarmonyPatch(typeof(RecipeInfoUI), "ShowRecipe", new Type[] { typeof(Recipe), typeof(int), typeof(float), typeof(float), typeof(bool), typeof(bool) })]
			[HarmonyPostfix]
			private static void ShowRecipe_Postfix(RecipeInfoUI __instance, Recipe recipe, int multiplier)
			{
				if (recipe == null || CraftingBase.currentCraftingBase == null) return;
				recipePanel = __instance;
				lastRecipe = recipe;
				lastStation = CraftingBase.currentCraftingBase;
				ShownMultiplier = Mathf.Max(1, multiplier);
				if (Enabled.Value && AutoFill.Value && recipe != null && CraftingBase.currentCraftingBase != null && (recipe != autoRecipe || ShownMultiplier != autoMultiplier))
				{
					autoRecipe = recipe;
					autoMultiplier = ShownMultiplier;
					AutoPending = true;   // done next frame, not while the game builds its panel
				}
			}

			private static System.Reflection.FieldInfo listButtons;
			private static readonly Color Green = new Color(0.6f, 1f, 0.6f, 1f);
			private static readonly Color Red = new Color(1f, 0.72f, 0.66f, 1f);

			/// <summary>Colours each recipe name in the station's list: green = inventory + bank cover one craft, red = something is missing.</summary>
			[HarmonyPatch(typeof(RecipeListUI), "CreateButton")]
			[HarmonyPostfix]
			private static void CreateButton_Postfix(RecipeListUI __instance, Recipe recipe, CraftingBase activeCraftingBase, bool disabled)
			{
				if (ColourRecipes == null || !ColourRecipes.Value || recipe == null || activeCraftingBase == null) return;   // the game lists recipes whose ingredients are only in the bank as disabled/missing too: colour those as well
				try
				{
					if (listButtons == null) listButtons = typeof(RecipeListUI).GetField("recipeButtons", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
					var list = listButtons != null ? listButtons.GetValue(__instance) as List<GameObject> : null;
					if (list == null || list.Count == 0) return;
					GameObject go = list[list.Count - 1];
					if (go == null) return;
					// Never compute here: the game rebuilds this list on every item move and craft click, and planning
					// every recipe at once froze the game for most of a second. Show the last known colour now and
					// refresh it a few recipes per frame (PumpTints).
					TintCheck(activeCraftingBase);
					bool known, ok;
					known = tintCache.TryGetValue(recipe, out ok);
					if (known) Paint(go, recipe, ok);
					int doneEpoch;
					if (!known || !tintEpochOf.TryGetValue(recipe, out doneEpoch) || doneEpoch != tintEpoch)
					{
						tintPendingGo[recipe] = go;
						if (tintQueued.Add(recipe)) tintQueue.Enqueue(recipe);
					}
				}
				catch (Exception e) { if (!loggedTint) { loggedTint = true; if (log != null) log.LogWarning("Recipe colouring: " + e.Message); } }
			}
			private static bool loggedTint;

			// The list is rebuilt often and every recipe would scan inventory and bank again. The answer only changes when
			// the stock does, so it is cached per recipe until the stock fingerprint (checked 4 times a second) changes.
			private static int tintSig;
			private static int tintEpoch;
			private static float tintSigAt = -10f;
			private static CraftingBase tintStation;
			private static readonly Dictionary<Recipe, bool> tintCache = new Dictionary<Recipe, bool>(ById.Instance);       // last known answer
			private static readonly Dictionary<Recipe, int> tintEpochOf = new Dictionary<Recipe, int>(ById.Instance);      // stock epoch it was computed in
			private static readonly Dictionary<Recipe, GameObject> tintPendingGo = new Dictionary<Recipe, GameObject>(ById.Instance);
			private static readonly HashSet<Recipe> tintQueued = new HashSet<Recipe>(ById.Instance);

			// The game lists a new copy of each recipe on every rebuild, so remember colours by recipe id, not by object.
			private sealed class ById : IEqualityComparer<Recipe>
			{
				internal static readonly ById Instance = new ById();
				public bool Equals(Recipe a, Recipe b) { return ReferenceEquals(a, b) || (a != null && b != null && a.ID == b.ID); }
				public int GetHashCode(Recipe r) { return r.ID.GetHashCode(); }
			}
			private static readonly Queue<Recipe> tintQueue = new Queue<Recipe>();

			// Notices a change of station or stock (fingerprint checked 4 times a second). Old answers stay on screen
			// until they are recomputed; they are only marked stale by the new epoch.
			private static void TintCheck(CraftingBase station)
			{
				float now = Time.unscaledTime;
				if (now - tintSigAt <= 0.25f && ReferenceEquals(station, tintStation)) return;
				tintSigAt = now;
				if (!ReferenceEquals(station, tintStation))
				{
					tintStation = station; tintCache.Clear(); tintEpochOf.Clear(); tintPendingGo.Clear(); tintQueued.Clear(); tintQueue.Clear();
					tintSig = StockSignature(station); tintEpoch++;
					return;
				}
				int sig = StockSignature(station);
				if (sig != tintSig) { tintSig = sig; tintEpoch++; }
			}

			private static void Paint(GameObject go, Recipe recipe, bool ok)
			{
				if (go == null) return;
				Color col = ok ? Green : Red;
				RecipeTint tint = go.GetComponent<RecipeTint>();
				if (tint == null) tint = go.AddComponent<RecipeTint>();
				tint.Setup(col);
				if (!loggedTint) { loggedTint = true; if (log != null) log.LogInfo("Recipe colouring is active (first recipe: " + recipe.Name + ", " + (ok ? "green" : "red") + ")."); }
			}

			private static float slowTintLogAt;

			/// <summary>Recomputes stale recipe colours, a few milliseconds of work per frame at most.</summary>
			internal static void PumpTints()
			{
				if (tintQueue.Count == 0) return;
				CraftingBase st = CraftingBase.currentCraftingBase;
				if (st == null || !ReferenceEquals(st, tintStation))
				{
					tintQueue.Clear(); tintQueued.Clear(); tintPendingGo.Clear();
					return;
				}
				TintCheck(st);
				var sw = System.Diagnostics.Stopwatch.StartNew();
				int done = 0;
				try
				{
					while (tintQueue.Count > 0 && sw.ElapsedMilliseconds < 3)
					{
						Recipe r = tintQueue.Dequeue();
						tintQueued.Remove(r);
						GameObject go; tintPendingGo.TryGetValue(r, out go); tintPendingGo.Remove(r);
						int e; bool ok;
						if (tintEpochOf.TryGetValue(r, out e) && e == tintEpoch && tintCache.TryGetValue(r, out ok)) { Paint(go, r, ok); continue; }
						int still, before;
						PlanStation(st, r, 1, out still, out before, true);
						ok = still == 0;
						tintCache[r] = ok; tintEpochOf[r] = tintEpoch;
						Paint(go, r, ok);
						done++;
					}
				}
				catch (Exception ex) { if (log != null && Time.unscaledTime > slowTintLogAt) { slowTintLogAt = Time.unscaledTime + 30f; log.LogWarning("Recipe colouring: " + ex.Message); } }
				if (sw.ElapsedMilliseconds >= 20 && log != null && Time.unscaledTime > slowTintLogAt)
				{
					slowTintLogAt = Time.unscaledTime + 30f;
					log.LogWarning("Recipe colouring: one frame took " + sw.ElapsedMilliseconds + " ms for " + done + " recipe(s).");
				}
			}

			[HarmonyPatch(typeof(FurnitureInfoUI), "UpdateFurnitureInfo")]
			[HarmonyPostfix]
			private static void FurnitureInfo_Postfix(BuildingSystem.FurnitureInfo furnitureInfo)
			{
				ShownFurniture = furnitureInfo;
			}
		}
	}

	/// <summary>The bank bar at the top of the screen while a station or workbench is open:
	/// amount (- / + / Max), "Take ingredients" and "Return to bank".</summary>
	internal class CraftFromBankUI : MonoBehaviour
	{
		private GUIStyle style, hint, box;
		private bool paperBuilt;
		private float nextCheck;
		private string takeLabel, returnLabel;
		private bool takeUsable, returnUsable;
		private int kind;   // 1 = station, 2 = workbench
		private int max;
		private float liters;   // liters one craft makes, for liquid recipes (0 = count crafts)
		private int cap = CraftFromBank.MaxAmount;
		private object lastTarget;

		// Typing an amount: click the "x24" box, type, Enter (or click away) to set it, Esc to cancel.
		private const string AmountControl = "BankInventoryCraftAmount";
		internal static bool EditingAmount;
		private bool editing, focusPending;
		private string typed = "";
		private string amountNote;
		private float amountNoteUntil;
		private bool amountNoteBad;
		private GUIStyle field, note;

		private static Texture2D Tex(Color fill, Color edge, int rule = 1)
		{
			var t = new Texture2D(8, 8) { hideFlags = HideFlags.HideAndDontSave };
			for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) t.SetPixel(x, y, x < rule || y < rule || x >= 8 - rule || y >= 8 - rule ? edge : fill);
			t.Apply();
			return t;
		}

		private void Update()
		{
			try { CraftFromBank.TickAuto(); } catch (Exception) { }
			try { CraftFromBank.Hooks.PumpTints(); } catch (Exception) { }
			try { SyncBatchAmount(); } catch (Exception) { }
			if (Time.unscaledTime < nextCheck) return;
			nextCheck = Time.unscaledTime + 0.3f;
			try { var mp = CraftFromBank.Station as manufacturingProcess; Recipe sr = CraftFromBank.ShownRecipe; fillShown = (mp != null && mp.SelectedFillRecipe != null) || (sr != null && sr.variantItemCategory == VariantCategory.LiquidContainer); } catch (Exception) { fillShown = false; }
			// The plans (and the "Max" binary search) scan the whole bank: only redo them when the recipe, the amount or
			// the stock changed, and every few seconds anyway.
			int sig = 0;
			try
			{
				unchecked
				{
					sig = CraftFromBank.StockSignature(CraftFromBank.Station);
					Recipe r = CraftFromBank.ShownRecipe;
					sig = sig * 31 + (r != null ? r.GetHashCode() : 0);
					sig = sig * 31 + (CraftFromBank.ShownBlueprint != null ? CraftFromBank.ShownBlueprint.GetHashCode() : 0);
					sig = sig * 31 + CraftFromBank.Amount;
					sig = sig * 31 + (CraftFromBank.WorkbenchOpen ? 1 : 0);
				}
			}
			catch (Exception) { }
			if (sig == lastSig && Time.unscaledTime < nextForced) return;
			lastSig = sig; nextForced = Time.unscaledTime + 3f;
			Recalc();
		}

		// Batch Furniture Craft (a separate mod) has its own "how many" for the workbench. If it is installed, keep the two
		// numbers equal: whichever one the player changed last wins. Found by name, so neither mod needs the other.
		private static System.Reflection.FieldInfo batchAmount;
		private static bool batchLooked;
		private int lastBatch = 1, lastOwn = 1;

		// The other mod has its own upper limit (99 unless changed); never hand it more than that.
		private static int BatchMax(Type batch)
		{
			var field = batch.GetField("MaxAmount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
			var entry = field != null ? field.GetValue(null) as ConfigEntry<int> : null;
			return entry != null ? entry.Value : 99;
		}

		private void SyncBatchAmount()
		{
			if (!batchLooked)
			{
				batchLooked = true;
				Type batch = AccessTools.TypeByName("BatchFurnitureCraftMod.BatchCraftPlugin");
				if (batch != null) batchAmount = batch.GetField("Amount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
			}
			if (batchAmount == null || !CraftFromBank.WorkbenchOpen) return;
			int theirs = (int)batchAmount.GetValue(null);
			if (theirs != lastBatch) CraftFromBank.Amount = theirs;
			else if (CraftFromBank.Amount != lastOwn) batchAmount.SetValue(null, Mathf.Min(CraftFromBank.Amount, BatchMax(batchAmount.DeclaringType)));
			lastBatch = (int)batchAmount.GetValue(null);
			lastOwn = CraftFromBank.Amount;
		}

		private bool fillShown;   // a Fill recipe or any recipe that outputs into a Liquid Container: show the container choice
		private int lastSig;
		private float nextForced;

		private void Recalc()
		{
			kind = 0; takeLabel = returnLabel = null; takeUsable = returnUsable = false;
			if (!CraftFromBank.Enabled.Value || BankStorage.Instance == null) return;
			try
			{
				int still, before;
				CraftingBase st = CraftFromBank.Station;
				if (st != null && CraftFromBank.ShownRecipe != null)
				{
					kind = 1;
					Recipe r = CraftFromBank.ShownRecipe;
					if (!ReferenceEquals(r, lastTarget)) { lastTarget = r; CraftFromBank.Amount = 1; editing = false; EditingAmount = false; }
					liters = CraftFromBank.LitersPerCraft(r);
					cap = CraftFromBank.AmountCap(r);
					max = CraftFromBank.MaxStation(st, r);
					int n = CraftFromBank.Amount;
					var plan = CraftFromBank.PlanStation(st, r, n, out still, out before);
					takeUsable = plan.Count > 0;
					string what = (liters > 0f ? CraftFromBank.AmountText(n, liters) + " " : n > 1 ? n + "x " : "") + r.Name;
					takeLabel = before == 0 ? "Station has everything for " + what : takeUsable ? "Take ingredients for " + what + " (" + plan.Count + ")" : what + ": bank has none of the missing ingredients";
					int back = CraftFromBank.StationReturnCount(st);
					returnUsable = back > 0;
					returnLabel = "Station items to bank" + (back > 0 ? " (" + back + ")" : "");
				}
				else if (CraftFromBank.WorkbenchOpen && CraftFromBank.ShownBlueprint != null)
				{
					kind = 2;
					TaskItemBlueprint bp = CraftFromBank.ShownBlueprint;
					if (!ReferenceEquals(bp, lastTarget)) { lastTarget = bp; CraftFromBank.Amount = 1; editing = false; EditingAmount = false; }
					liters = 0f;
					cap = CraftFromBank.MaxAmount;
					max = CraftFromBank.MaxBlueprint(bp);
					int n = CraftFromBank.Amount;
					var plan = CraftFromBank.PlanBlueprint(bp, n, out still, out before);
					takeUsable = plan.Count > 0;
					string what = n > 1 ? " for " + n + "x" : "";
					takeLabel = before == 0 ? "You carry the materials" + what : takeUsable ? "Take materials" + what + " from bank (" + plan.Count + ")" : "Bank has none of the missing materials";
					int back = CraftFromBank.BlueprintReturnCount(bp);
					returnUsable = back > 0;
					returnLabel = "Materials to bank" + (back > 0 ? " (" + back + ")" : "");
				}
			}
			catch (Exception) { kind = 0; }
		}

		private void Styles()
		{
			bool paper = BankSearch.PaperLook;
			if (style != null && style.normal.background != null && paper == paperBuilt) return;
			paperBuilt = paper;
			style = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold, padding = new RectOffset(12, 12, 7, 7), border = new RectOffset(2, 2, 2, 2) };
			style.normal.background = Tex(new Color(0.42f, 0.29f, 0.08f, 0.95f), new Color(0.79f, 0.6f, 0.23f));
			style.hover.background = Tex(new Color(0.6f, 0.42f, 0.12f, 0.95f), new Color(0.95f, 0.75f, 0.35f));
			style.active.background = Tex(new Color(0.79f, 0.6f, 0.23f, 0.95f), new Color(0.95f, 0.75f, 0.35f));
			style.normal.textColor = style.hover.textColor = new Color(0.98f, 0.93f, 0.8f);
			style.active.textColor = new Color(0.14f, 0.11f, 0.08f);
			hint = new GUIStyle(style);
			hint.normal.background = hint.hover.background = hint.active.background = Tex(new Color(0.1f, 0.09f, 0.08f, 0.85f), new Color(0.35f, 0.32f, 0.27f));
			hint.normal.textColor = hint.hover.textColor = hint.active.textColor = new Color(0.66f, 0.62f, 0.53f);
			box = new GUIStyle(hint) { alignment = TextAnchor.MiddleCenter };
			box.hover.background = Tex(new Color(0.16f, 0.14f, 0.12f, 0.9f), new Color(0.79f, 0.6f, 0.23f));
			box.normal.textColor = box.hover.textColor = box.active.textColor = new Color(0.98f, 0.93f, 0.8f);
			if (paper)
			{
				// Diegetic UI's drawing-sheet grey: paper buttons ruled in ink, amber when pressed, ink text
				Color32 paperGrey = new Color32(176, 174, 165, 255), paperLight = new Color32(198, 196, 188, 255), slip = new Color32(206, 204, 196, 255);
				Color32 rule = new Color32(69, 68, 63, 255), amber = new Color32(140, 94, 20, 255), ink = new Color32(22, 22, 20, 255), cream = new Color32(248, 247, 242, 255);
				style.normal.background = Tex(paperGrey, rule, 2);
				style.hover.background = Tex(paperLight, amber, 2);
				style.active.background = Tex(amber, rule, 2);
				style.normal.textColor = style.hover.textColor = ink;
				style.active.textColor = cream;
				hint.normal.background = hint.hover.background = hint.active.background = Tex(new Color32(160, 158, 150, 255), new Color32(98, 97, 92, 255), 2);
				hint.normal.textColor = hint.hover.textColor = hint.active.textColor = new Color32(70, 69, 65, 255);
				box.normal.background = box.active.background = Tex(slip, rule, 2);
				box.hover.background = Tex(new Color32(218, 216, 209, 255), amber, 2);
				box.normal.textColor = box.hover.textColor = box.active.textColor = ink;
			}
			field = new GUIStyle(box);
			field.focused.background = field.normal.background = box.hover.background;
			field.focused.textColor = field.normal.textColor = box.normal.textColor;
			note = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(10, 10, 5, 5), wordWrap = false, clipping = TextClipping.Overflow, border = new RectOffset(2, 2, 2, 2) };
			note.normal.background = paper ? Tex(new Color32(206, 204, 196, 255), new Color32(69, 68, 63, 255), 2) : Tex(new Color(0.1f, 0.09f, 0.08f, 0.92f), new Color(0.35f, 0.32f, 0.27f));
		}

		private bool Btn(ref float x, float y, string text, bool usable, GUIStyle forced = null)
		{
			GUIStyle s = forced ?? (usable ? style : hint);
			Vector2 size = s.CalcSize(new GUIContent(text));
			bool hit = GUI.Button(new Rect(x, y, size.x, size.y), text, s) && usable;
			x += size.x + 6f;
			return hit;
		}

		private float Width(string text, GUIStyle s) { return s.CalcSize(new GUIContent(text)).x + 6f; }

		// A button that switches which container Fill puts in first (the FillContainerBy setting), so it can be changed without leaving the game.
		private string FillText() { return "Fill: " + (CraftFromBank.FillContainerBy.Value == "LargestSize" ? "largest container" : "highest multiplier"); }

		// Drawn in the top row (after the ingredient buttons), or alone when only a Fill recipe is open.
		private void DrawFillToggle(ref float x, float y)
		{
			bool bySize = CraftFromBank.FillContainerBy.Value == "LargestSize";
			if (Btn(ref x, y, FillText(), true))
			{
				CraftFromBank.FillContainerBy.Value = bySize ? "HighestMultiplier" : "LargestSize";
				CraftFromBank.Notify(bySize ? "Fill now puts in the container with the highest price multiplier first." : "Fill now puts in the largest container first.");
			}
		}

		private void OnGUI()
		{
			bool showFill = fillShown && Cursor.visible && CraftFromBank.FillContainerBy != null;
			bool rowShown = !(kind == 0 || takeLabel == null || !Cursor.visible);
			if (showFill && !rowShown)
			{
				Styles();
				float fx = Mathf.Max(8f, (Screen.width - Width(FillText(), style)) / 2f);
				DrawFillToggle(ref fx, 12f);
			}
			if (kind == 0 || takeLabel == null || !Cursor.visible) { StopEditing(); return; }
			Styles();
			int n = CraftFromBank.Amount;
			string amountText = liters > 0f ? CraftFromBank.AmountText(n, liters) : "x" + n;
			string maxText = "Max " + CraftFromBank.AmountText(max, liters);
			Vector2 asz = box.CalcSize(new GUIContent("x999"));
			asz.x = Mathf.Max(asz.x, box.CalcSize(new GUIContent(amountText)).x);
			float total = Width("-", style) + asz.x + 6f + Width("+", style) + Width(maxText, style)
			            + Width(takeLabel, takeUsable ? style : hint) + 10f + Width(returnLabel, returnUsable ? style : hint)
			            + (showFill ? 10f + Width(FillText(), style) : 0f);
			float x = Mathf.Max(8f, (Screen.width - total) / 2f), y = 12f;
			// - and + move by one craft, or by about 1 L for liquid recipes; Shift = ten times that.
			int step = (liters > 0f ? Mathf.Max(1, Mathf.RoundToInt(1f / liters)) : 1) * (Event.current.shift ? 10 : 1);
			bool changed = false;
			if (Btn(ref x, y, "-", n > 1)) { CraftFromBank.Amount = Mathf.Max(1, n - step); changed = true; StopEditing(); }
			Rect amountRect = new Rect(x, y, asz.x, asz.y);
			if (AmountBox(amountRect, amountText)) changed = true;
			x += asz.x + 6f;
			if (Btn(ref x, y, "+", n < cap)) { CraftFromBank.Amount = Mathf.Min(cap, n + step); changed = true; }
			if (Btn(ref x, y, maxText, max > 0 && max != n)) { CraftFromBank.Amount = max; changed = true; }
			bool take = Btn(ref x, y, takeLabel, takeUsable);
			x += 10f;
			bool back = Btn(ref x, y, returnLabel, returnUsable);
			if (showFill) { x += 10f; DrawFillToggle(ref x, y); }
			if (take || back)
			{
				try
				{
					string msg;
					if (take) msg = kind == 1 ? CraftFromBank.FillStation(CraftFromBank.Station, CraftFromBank.ShownRecipe, CraftFromBank.Amount)
					                          : CraftFromBank.FillBlueprint(CraftFromBank.ShownBlueprint, CraftFromBank.Amount);
					else msg = kind == 1 ? CraftFromBank.ReturnStation(CraftFromBank.Station) : CraftFromBank.ReturnBlueprint(CraftFromBank.ShownBlueprint);
					CraftFromBank.Notify(msg);
				}
				catch (Exception e) { CraftFromBank.Notify("Couldn't move the items: " + e.Message); }
				changed = true;
			}
			if (amountNote != null && Time.unscaledTime < amountNoteUntil)
			{
				Vector2 ns = note.CalcSize(new GUIContent(amountNote));
				Color old = note.normal.textColor;
				note.normal.textColor = amountNoteBad ? new Color(0.85f, 0.25f, 0.2f) : (BankSearch.PaperLook ? (Color)new Color32(22, 22, 20, 255) : new Color(0.98f, 0.93f, 0.8f));
				GUI.Label(new Rect(Mathf.Max(8f, amountRect.x - 50f), amountRect.yMax + 6f, ns.x + 4f, Mathf.Max(ns.y, 28f)), amountNote, note);
				note.normal.textColor = old;
			}
			if (changed) Recalc();
		}

		// The amount box: shows "x24"; click it to type a number.
		private bool AmountBox(Rect r, string shown)
		{
			Event e = Event.current;
			if (!editing)
			{
				if (GUI.Button(r, new GUIContent(shown, "Click to type an amount"), box))
				{
					editing = true; focusPending = true;
					typed = CraftFromBank.AmountText(CraftFromBank.Amount, liters).TrimEnd('L');
				}
				EditingAmount = false;
				return false;
			}
			bool focused = GUI.GetNameOfFocusedControl() == AmountControl;
			bool commit = false, cancel = false;
			if (e.type == EventType.KeyDown && (focused || focusPending))
			{
				if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) { commit = true; e.Use(); }
				else if (e.keyCode == KeyCode.Escape) { cancel = true; e.Use(); }
			}
			if (e.type == EventType.MouseDown && !r.Contains(e.mousePosition)) commit = true;
			if (!commit && !cancel)
			{
				GUI.SetNextControlName(AmountControl);
				typed = GUI.TextField(r, typed ?? "", 6, field);
				if (focusPending) { GUI.FocusControl(AmountControl); focusPending = false; }
				EditingAmount = true;
				return false;
			}
			StopEditing();
			return !cancel && Apply(typed);
		}

		private void StopEditing()
		{
			if (editing && GUI.GetNameOfFocusedControl() == AmountControl) GUI.FocusControl(null);
			editing = false; focusPending = false; EditingAmount = false;
		}

		// Checks the typed amount and sets it. Returns true when the amount changed.
		private bool Apply(string text)
		{
			string t = (text ?? "").Trim().TrimStart('x', 'X').TrimEnd('l', 'L').Trim();
			int v;
			if (t.Length == 0) return false;
			if (liters > 0f)
			{
				// Typed in liters (comma or point): rounded up to whole crafts.
				float wanted;
				if (!float.TryParse(t.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out wanted) || float.IsNaN(wanted))
				{ Note("\"" + t + "\" isn't a number. Type the liters, like 50.", true); return false; }
				if (wanted <= 0f) { Note("The amount must be more than 0 L.", true); return false; }
				v = Mathf.Max(1, Mathf.CeilToInt(Mathf.Min(wanted / liters, cap + 1f) - 0.001f));
				if (v <= cap && Mathf.Abs(v * liters - wanted) > 0.05f)
					Note("This recipe makes " + CraftFromBank.AmountText(1, liters) + " at a time. Set to " + CraftFromBank.AmountText(v, liters) + ".", false);
			}
			else
			{
				if (!int.TryParse(t, out v)) { Note("\"" + t + "\" isn't a number. Type a whole number, like 10.", true); return false; }
				if (v < 1) { Note("The amount must be at least 1.", true); return false; }
			}
			if (v > cap) { Note("The most is " + CraftFromBank.AmountText(cap, liters) + ". Set to " + CraftFromBank.AmountText(cap, liters) + ".", true); v = cap; }
			if (max > 0 && v > max)
			{
				Note("You only have enough for " + CraftFromBank.AmountText(max, liters) + ". Set to " + CraftFromBank.AmountText(max, liters) + ".", true);
				v = max;
			}
			else if (max == 0 && v > 1)
				Note("Not enough for even one yet: the bank and you are missing ingredients.", true);
			bool changed = v != CraftFromBank.Amount;
			CraftFromBank.Amount = v;
			return changed;
		}

		private void Note(string text, bool bad)
		{
			amountNote = text; amountNoteBad = bad; amountNoteUntil = Time.unscaledTime + 4f;
		}
	}

	/// <summary>
	/// Tenement upgrades and renovations can use materials kept in the bank. The game looks in the tenement's
	/// resource storages and your inventory; the bank fills whatever those don't have, and is only taken from
	/// for that shortfall when the upgrade is paid.
	/// </summary>
	internal static class TenementFromBank
	{
		internal static ConfigEntry<bool> Enabled;
		private static ManualLogSource log;

		internal static void Init(ConfigFile cfg, ManualLogSource logger)
		{
			log = logger;
			Enabled = cfg.Bind("Tenement", "UseBankForUpgrades", true,
				"Tenement upgrades and renovations can use materials from the bank (after the tenement storages and your inventory).");
			try { new Harmony("com.juanberta.obenseuer.bankinventory.tenement").PatchAll(typeof(TenementFromBank.Hooks)); }
			catch (Exception e) { logger.LogWarning("Tenement from bank patches: " + e.Message); }
		}

		internal static int BankCount(int id)
		{
			int n = 0;
			foreach (SlotController sc in CraftFromBank.BankSlots())
				if (sc.itemStack.itemId == id) n += sc.itemStack.itemAmount;
			return n;
		}

		private static int TakeFromBank(int id, int amount)
		{
			int taken = 0;
			var stacks = new List<SlotController>();
			foreach (SlotController sc in CraftFromBank.BankSlots()) if (sc.itemStack.itemId == id) stacks.Add(sc);
			foreach (SlotController sc in stacks)
			{
				if (taken >= amount) break;
				int k = Mathf.Min(amount - taken, sc.itemStack.itemAmount);
				if (k <= 0) continue;
				CraftFromBank.Shrink(sc, k);
				taken += k;
			}
			return taken;
		}

		// What the game itself will find: the tenement resource storages plus the inventory.
		private static float VanillaHave(TenementController tc, int id)
		{
			float n = 0f;
			var storages = Traverse.Create(tc).Field("tenementResourceStorages").GetValue<List<Storage>>();
			if (storages != null) foreach (Storage s in storages) if (s != null) n += s.GetItemAmount(id);
			if (Inventory.instance != null) n += Inventory.instance.GetItemAmountInInventory(id);
			return n;
		}

		internal static class Hooks
		{
			[HarmonyPatch(typeof(TenementController), "GetItemAmount")]
			[HarmonyPostfix]
			[HarmonyPriority(Priority.Low)]
			private static void GetItemAmount_Postfix(int id, ref float __result)
			{
				if (!Enabled.Value) return;
				try { __result += BankCount(id); } catch (Exception) { }
			}

			[HarmonyPatch(typeof(TenementController), "CheckForItem")]
			[HarmonyPostfix]
			[HarmonyPriority(Priority.Low)]
			private static void CheckForItem_Postfix(TenementController __instance, int id, float amount, TenementContractor contractor, ref bool __result)
			{
				if (__result || !Enabled.Value) return;
				try
				{
					int bank = BankCount(id);
					if (bank <= 0) return;
					// The game said no: see whether the bank covers the rest.
					float have = contractor == null || contractor == Traverse.Create(__instance).Field("currentSceneContractor").GetValue<TenementContractor>()
						? VanillaHave(__instance, id)
						: __instance.GetItemAmount(id, contractor) - bank;   // remote tenement: the game's snapshot
					if (have + bank >= amount) __result = true;
				}
				catch (Exception) { }
			}

			// Runs after other mods' prefixes (Craft From Storage pays from nearby chests itself when they
			// have enough); here only the part the tenement storages + inventory can't cover comes from the bank.
			[HarmonyPatch(typeof(TenementController), "RemoveRequiredItems")]
			[HarmonyPrefix]
			[HarmonyPriority(Priority.Low)]
			private static void RemoveRequiredItems_Prefix(TenementController __instance, int id, ref int amount, bool __runOriginal)
			{
				if (!__runOriginal || !Enabled.Value || amount <= 0) return;
				try
				{
					int shortfall = amount - Mathf.FloorToInt(VanillaHave(__instance, id) + 0.0001f);
					if (shortfall <= 0) return;
					int taken = TakeFromBank(id, shortfall);
					if (taken <= 0) return;
					amount -= taken;
					if (log != null) log.LogInfo("Tenement upgrade: took " + taken + " x item " + id + " from the bank.");
				}
				catch (Exception e) { if (log != null) log.LogWarning("Tenement from bank: " + e.Message); }
			}
		}
	}

	/// <summary>Keeps a recipe list entry's text in the green/red colour, every frame, so a UI mod that restyles text cannot undo it.</summary>
	internal sealed class RecipeTint : MonoBehaviour
	{
		private Color color;
		private Component text;
		private System.Reflection.PropertyInfo prop;

		internal void Setup(Color c)
		{
			color = c;
			foreach (Component t in GetComponentsInChildren<Component>(true))
			{
				if (t == null || t.GetType().Name != "TextMeshProUGUI") continue;
				text = t; prop = t.GetType().GetProperty("color");
				break;
			}
			Apply();
		}

		private void Apply()
		{
			if (text == null || prop == null) return;
			try { prop.SetValue(text, color, null); } catch (Exception) { }
		}

		private void OnEnable() { Apply(); }
		private void LateUpdate() { Apply(); }
	}
}
