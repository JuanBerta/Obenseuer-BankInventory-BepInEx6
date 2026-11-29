using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using OS.Items;
using UnityEngine;

namespace BankInventoryMod
{
	/// <summary>
	/// A second copy of the bank inside each save folder (bankinventory.json), written with the game's own serializer
	/// right after every save and checked right after every load. The game keeps the bank inside Globals.tnmt; if that
	/// entry is ever missing, empty or shorter than it was (a restart, an older game build, another mod rewriting the
	/// save), the bank is restored from this copy instead of silently coming back empty.
	/// </summary>
	internal static class BankBackup
	{
		private const string FileName = "bankinventory.json";
		private const string Magic = "BANKINV1";

		internal static void Init()
		{
			Hook("SavingDone", nameof(OnSaved));
			Hook("LoadingDone", nameof(OnLoaded));
		}

		// Looked up by name so a game build without one of these events only loses the backup, not the whole mod.
		private static void Hook(string eventName, string handler)
		{
			try
			{
				EventInfo ev = typeof(SaveController).GetEvent(eventName, BindingFlags.Public | BindingFlags.Static);
				if (ev == null) { Log("Bank backup: SaveController." + eventName + " not found in this game version, no backup for it."); return; }
				ev.AddEventHandler(null, Delegate.CreateDelegate(ev.EventHandlerType, typeof(BankBackup).GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Static)));
			}
			catch (Exception e) { Log("Bank backup: could not hook " + eventName + ": " + e.Message); }
		}

		private static void Log(string msg)
		{
			if (BankInventoryPlugin.Instance != null) BankInventoryPlugin.Instance.BankLog(msg);
		}

		private static int CountItems(StorageSlot[] slots)
		{
			int n = 0;
			if (slots == null) return 0;
			foreach (StorageSlot s in slots)
				if (s != null && s.itemId != -1 && s.itemAmount > 0) n++;
			return n;
		}

		private static string StaticString(string field)
		{
			FieldInfo f = typeof(SaveController).GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			return f == null ? null : f.GetValue(null) as string;
		}

		private static void OnSaved()
		{
			try
			{
				BankStorage bank = BankStorage.Instance;
				if (bank == null || bank.storageSlots == null) return;
				string character = StaticString("CharacterName"), save = StaticString("SaveName");
				if (string.IsNullOrEmpty(character) || string.IsNullOrEmpty(save)) { Log("Bank backup: save folder unknown, nothing written."); return; }
				string folder = Path.Combine(Path.Combine(Path.Combine(Application.persistentDataPath, "Saves"), character), save);
				if (!Directory.Exists(folder)) return;
				string json = SaveController.Serialize(typeof(StorageSlot[]), bank.storageSlots);
				string path = Path.Combine(folder, FileName), tmp = path + ".tmp";
				File.WriteAllText(tmp, Magic + " " + bank.storageSlots.Length + " " + CountItems(bank.storageSlots) + "\n" + json);
				if (File.Exists(path)) File.Delete(path);
				File.Move(tmp, path);
				Log("Bank backup written: " + bank.storageSlots.Length + " slots, " + CountItems(bank.storageSlots) + " stacks (" + folder + ").");
			}
			catch (Exception e) { Log("Bank backup could not be written: " + e.Message); }
		}

		private static void OnLoaded()
		{
			try
			{
				BankStorage bank = BankStorage.Instance;
				if (bank == null) return;
				string folder = SaveController.LastSaveFolderPath;
				if (string.IsNullOrEmpty(folder)) return;
				string path = Path.Combine(folder, FileName);
				int curSlots = bank.storageSlots == null ? 0 : bank.storageSlots.Length, curItems = CountItems(bank.storageSlots);
				if (!File.Exists(path)) { Log("Bank after load: " + curSlots + " slots, " + curItems + " stacks (no backup file in this save yet)."); return; }

				string text = File.ReadAllText(path);
				int nl = text.IndexOf('\n');
				if (nl < 0) return;
				string[] head = text.Substring(0, nl).Split(' ');
				if (head.Length < 3 || head[0] != Magic) return;
				int bakSlots = int.Parse(head[1]), bakItems = int.Parse(head[2]);

				// Only step in when the game's copy is clearly worse: fewer slots, or empty while the backup holds items.
				if (curSlots >= bakSlots && !(curItems == 0 && bakItems > 0))
				{
					Log("Bank after load: " + curSlots + " slots, " + curItems + " stacks; backup (" + bakSlots + " / " + bakItems + ") not needed.");
					return;
				}
				Exception ex;
				StorageSlot[] slots = SaveController.Deserialize("bank", typeof(StorageSlot[]), text.Substring(nl + 1), out ex) as StorageSlot[];
				if (slots == null || slots.Length == 0) { Log("Bank backup could not be read: " + (ex != null ? ex.Message : "empty")); return; }
				for (int i = 0; i < slots.Length; i++)
					if (slots[i] == null) slots[i] = new StorageSlot();
				bank.storageSlots = slots;
				bank.CurrentPage = 0;
				bank.RebuildSlots();
				Log("Bank restored from the backup in the save folder: " + slots.Length + " slots, " + CountItems(slots) + " stacks (the game's own copy had " + curSlots + " slots, " + curItems + " stacks).");
			}
			catch (Exception e) { Log("Bank backup could not be restored: " + e.Message); }
		}
	}
}
