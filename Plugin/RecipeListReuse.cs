using System;
using System.Collections.Generic;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace BankInventoryMod
{
	// The game rebuilds a station's recipe list by destroying every button and creating them all again (hundreds of them,
	// several times per craft), which freezes the game for a moment. Here the buttons are kept and handed out again.
	// Other mods' CreateButton postfixes still run; they find the button last in the list, as they expect.
	internal class RecipeListReuse : MonoBehaviour
	{
		internal static bool Enabled = true;

		// Kept buttons, by recipe and by which of the game's three button prefabs they were made from.
		private static readonly Dictionary<long, Stack<GameObject>> spare = new Dictionary<long, Stack<GameObject>>();
		private static readonly Dictionary<GameObject, long> keyOf = new Dictionary<GameObject, long>();
		private static RecipeListUI owner;
		private static bool dirty;

		private static readonly AccessTools.FieldRef<RecipeListUI, UIListManager> Manager = AccessTools.FieldRefAccess<RecipeListUI, UIListManager>("buttonListContainerManager");
		private static readonly AccessTools.FieldRef<RecipeListUI, List<GameObject>> Buttons = AccessTools.FieldRefAccess<RecipeListUI, List<GameObject>>("recipeButtons");
		private static readonly AccessTools.FieldRef<UIListManager, GameObject> ListRoot = AccessTools.FieldRefAccess<UIListManager, GameObject>("list");
		private static readonly AccessTools.FieldRef<UIListManager, GameObject> EmptyRoot = AccessTools.FieldRefAccess<UIListManager, GameObject>("emptyList");
		private static readonly AccessTools.FieldRef<UIListManager, bool> EmptyBackground = AccessTools.FieldRefAccess<UIListManager, bool>("useEmptyBackground");
		private static readonly System.Reflection.MethodInfo UpdatePlaceholders = AccessTools.Method(typeof(UIListManager), "UpdateList");

		// Only the crafting station's list; gardens and other lists are left as the game does them.
		private static bool IsStationList(RecipeListUI list)
		{
			return Enabled && list != null && ManufacturingPanel.instance != null && ManufacturingPanel.instance.manufacturingPanelUI != null
				&& ManufacturingPanel.instance.manufacturingPanelUI.recipeListUI == list && Manager(list) != null;
		}

		private static long Key(Recipe recipe, bool disabled, bool missing)
		{
			return ((long)recipe.ID << 2) | (disabled ? 0L : (missing ? 1L : 2L));
		}

		private static void Forget()
		{
			spare.Clear(); keyOf.Clear(); dirty = false;
		}

		// Instead of destroying the buttons, set them aside. They stay visible until we know which are not needed again.
		[HarmonyPatch(typeof(RecipeListUI), "DestroyButtons")]
		[HarmonyPrefix]
		private static bool DestroyPrefix(RecipeListUI __instance)
		{
			if (!IsStationList(__instance)) return true;
			if (!ReferenceEquals(owner, __instance)) { Forget(); owner = __instance; }
			var items = Manager(__instance).CurrentItems;
			foreach (GameObject go in items)
			{
				long key;
				if (go == null) continue;
				if (!keyOf.TryGetValue(go, out key)) { UnityEngine.Object.Destroy(go); continue; }
				Stack<GameObject> stack;
				if (!spare.TryGetValue(key, out stack)) spare[key] = stack = new Stack<GameObject>();
				stack.Push(go);
			}
			items.Clear();
			Buttons(__instance).Clear();
			__instance.currentRecipes.Clear();
			dirty = true;
			return false;
		}

		[HarmonyPatch(typeof(RecipeListUI), "CreateButton")]
		[HarmonyPrefix]
		private static bool CreatePrefix(RecipeListUI __instance, string ButtonText, Recipe recipe, CraftingBase activeCraftingBase, float equipmentQuality, float qualityFactor, bool disabled, bool missingIngredients)
		{
			if (!IsStationList(__instance) || !ReferenceEquals(owner, __instance) || recipe == null) return true;
			Stack<GameObject> stack;
			if (!spare.TryGetValue(Key(recipe, disabled, missingIngredients), out stack)) return true;
			GameObject go = null;
			while (go == null && stack.Count > 0) go = stack.Pop();
			if (go == null) return true;
			RecipeButton button = go.GetComponent<RecipeButton>();
			if (button == null) { UnityEngine.Object.Destroy(go); return true; }

			UIListManager manager = Manager(__instance);
			ListRoot(manager).SetActive(true);
			if (!EmptyBackground(manager)) EmptyRoot(manager).SetActive(false);
			go.SetActive(true);
			go.transform.SetSiblingIndex(manager.CurrentItems.Count);
			manager.CurrentItems.Add(go);
			if (!EmptyBackground(manager)) UpdatePlaceholders.Invoke(manager, null);

			TextMeshProUGUI label = go.GetComponentInChildren<TextMeshProUGUI>();
			if (label != null && label.text != ButtonText) label.text = ButtonText;
			__instance.currentRecipes.Add(recipe);
			Buttons(__instance).Add(go);
			button.recipe = recipe;   // the game hands out a fresh copy of the recipe on every rebuild
			button.activeCraftingBase = activeCraftingBase;
			button.equipmentQuality = equipmentQuality;
			button.qualityFactor = qualityFactor;
			button.disabledButton = missingIngredients || disabled;
			button.ChangePressed(false);   // the game presses the selected one again afterwards
			manager.ButtonCreated?.Invoke();
			return false;
		}

		// A button the game had to create: remember what it is, and put it right after the ones already listed.
		[HarmonyPatch(typeof(RecipeListUI), "CreateButton")]
		[HarmonyPostfix]
		[HarmonyPriority(Priority.First)]
		private static void CreatePostfix(RecipeListUI __instance, Recipe recipe, bool disabled, bool missingIngredients, bool __runOriginal)
		{
			if (!__runOriginal || !IsStationList(__instance) || recipe == null) return;
			if (!ReferenceEquals(owner, __instance)) { Forget(); owner = __instance; }
			var items = Manager(__instance).CurrentItems;
			if (items.Count == 0) return;
			GameObject go = items[items.Count - 1];
			keyOf[go] = Key(recipe, disabled, missingIngredients);
			go.transform.SetSiblingIndex(items.Count - 1);
		}

		[HarmonyPatch(typeof(RecipeListUI), "UpdateRecipes")]
		[HarmonyPostfix]
		private static void UpdatePostfix(RecipeListUI __instance)
		{
			if (ReferenceEquals(owner, __instance)) Tidy();
		}

		// Hide whatever was not asked for again.
		private static void Tidy()
		{
			if (!dirty) return;
			dirty = false;
			foreach (Stack<GameObject> stack in spare.Values)
				foreach (GameObject go in stack)
					if (go != null) go.SetActive(false);
			if (owner == null || Manager(owner) == null) return;
			if (Manager(owner).CurrentItems.Count == 0)
			{
				EmptyRoot(Manager(owner)).SetActive(true);
				ListRoot(Manager(owner)).SetActive(false);
			}
		}

		// The list can also be emptied without being refilled (station closed or switched).
		private void LateUpdate()
		{
			try { Tidy(); } catch (Exception) { Forget(); }
		}
	}
}
