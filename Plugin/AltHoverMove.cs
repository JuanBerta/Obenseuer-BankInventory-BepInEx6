using System;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace BankInventoryMod
{
	/// <summary>
	/// Alt + hover: with the setting on, hold Alt and point at an item to send its whole stack to the other open
	/// inventory (your inventory to the open storage or the bank, and the other way round). It does what the
	/// game's own double-click does, by calling the same ItemData.QuickMove, so every normal check still applies.
	///
	/// While trading, the same gesture sells the hovered stack (from your side) or buys it (from the shop's side),
	/// without the amount slider. It has its own setting, AltHoverTrade.
	///
	/// It reacts in two cases:
	///   1) Alt is already down when the pointer enters an item (a Harmony postfix on ItemData.OnPointerEnter).
	///   2) the pointer is already on an item and Alt is pressed (the Update below).
	/// </summary>
	internal class AltHoverMove : MonoBehaviour
	{
		private static ConfigEntry<bool> altHoverOn;      // between inventories and storages
		private static ConfigEntry<bool> altTradeOn;      // buying and selling in a shop
		private static ConfigEntry<bool> altStationOn;    // moving while a crafting station is open
		private static ManualLogSource log;

		// Two items can't be moved in the same frame (one hover must never move twice).
		private static int lastMoveFrame = -1;

		internal static void Init(ConfigFile config, ManualLogSource logger, GameObject host, Harmony harmony)
		{
			log = logger;
			altHoverOn = config.Bind("Hover", "AltHoverMove", false,
				"Hold Alt and hover an item to move its whole stack to the other open inventory (the bank, a storage, or your inventory). Off by default.");

			altTradeOn = config.Bind("Hover", "AltHoverTrade", true,
				"In a shop, hold Alt and hover an item to sell (your items) or buy (the shop's items) the whole stack at once. On by default.");

			altStationOn = config.Bind("Hover", "AltHoverAtStations", false,
				"Also use Alt hover while a crafting station, stove or farm is open. Off by default, because Alt is often held there for other things (such as Alt + Click on the Craft button) and items would move by accident.");

			host.AddComponent<AltHoverMove>();

			// Installed on its own, so if it does not fit a game build the other patches still work.
			try
			{
				harmony.Patch(AccessTools.Method(typeof(ItemData), "OnPointerEnter"),
					postfix: new HarmonyMethod(typeof(AltHoverMove), nameof(OnPointerEnterPostfix)));
			}
			catch (Exception ex) { logger.LogError("Patch skipped (Alt hover): " + ex.Message); }
		}

		private static bool AltHeld()
		{
			return Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
		}

		// Runs right after the game's ItemData.OnPointerEnter (the pointer just moved onto an item).
		private static void OnPointerEnterPostfix(ItemData __instance)
		{
			if (!AltHeld()) return;
			// The game stores the item as "hovered" only when it is not disabled, so use that as the check.
			if (ItemData.currentHoverItemData != __instance) return;
			TryMove(__instance);
		}

		private void Update()
		{
			// Alt pressed while the pointer is already resting on an item.
			if (Input.GetKeyDown(KeyCode.LeftAlt) || Input.GetKeyDown(KeyCode.RightAlt))
				TryMove(ItemData.currentHoverItemData);
		}

		private static void TryMove(ItemData data)
		{
			// "== null" also catches items Unity has already destroyed.
			if (data == null || data.item == null || data.amount <= 0) return;
			if (Time.frameCount == lastMoveFrame) return;

			try
			{
				if (Inventory.instance == null) return;

				// QuickMove has other meanings in some panels, so move only in the plain "two inventories" case:
				//  - no other inventory open: QuickMove would equip the item
				//  - trading: it sells or buys the item (allowed only with AltHoverTrade on)
				//  - bottle recycling: it would destroy the item
				//  - liquid storage: it would pour the liquid
				if (Inventory.instance.ForeignSlots == null) return;
				bool trading = TradePanel.instance != null && TradePanel.instance.activeTrade != null;
				// Each case has its own setting, so one can be on while the other is off.
				if (trading ? !altTradeOn.Value : !altHoverOn.Value) return;
				// The game sets this while a station is open and clears it on exit.
				if (!altStationOn.Value && CraftingBase.currentCraftingBase != null) return;
				if (BottleRecyclingPanel.instance != null && BottleRecyclingPanel.instance.open) return;
				if (LiquidStorage.currentStorage != null) return;

				lastMoveFrame = Time.frameCount;
				// In a shop QuickMove runs the game's own buy/sell, which already plays the item sound.
				if (data.QuickMove(data.amount) && !trading)
					data.item.PlaySound();   // same sound the game plays when you hold-to-move
			}
			catch (Exception ex)
			{
				log.LogWarning("Alt hover move failed: " + ex.Message);
			}
		}
	}
}
