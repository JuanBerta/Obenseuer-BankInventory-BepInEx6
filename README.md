---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: 89238829fb97168b9c4195c03c152aef_a93f32dbd09111f1a443525400393706
    ReservedCode1: nYMvb3mpsfup51QatdwQ+60p019HWq2Zy48SrV3RwSC/hvxbPBPGnW/XpylzlhbRTe/oICCl924FV2lZzgCD1lM8C6zotu29JPsRl/8zZqsHEb7GZYJnK5ZnTD2/pxDp8i+DgeF+kK2WJZZ1dPhfYRzhb6iC8yZIsJ6X5IUD8IMy4bH2V1J8Ord1t44=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: 89238829fb97168b9c4195c03c152aef_a93f32dbd09111f1a443525400393706
    ReservedCode2: nYMvb3mpsfup51QatdwQ+60p019HWq2Zy48SrV3RwSC/hvxbPBPGnW/XpylzlhbRTe/oICCl924FV2lZzgCD1lM8C6zotu29JPsRl/8zZqsHEb7GZYJnK5ZnTD2/pxDp8i+DgeF+kK2WJZZ1dPhfYRzhb6iC8yZIsJ6X5IUD8IMy4bH2V1J8Ord1t44=
---

# Obenseuer-BankInventory (BepInEx 6)

**Version 1.11.0** (BepInEx 6 edition)

## Installation (BepInEx 6)

- Requires **BepInEx 6** (x64). Copy `bin/Release/Obenseuer-BankInventory.dll` into `BepInEx/plugins/Obenseuer-BankInventory/` under your Obenseuer install.
- This is the **BepInEx 6** port of the original BepInEx 5 mod. The original BepInEx 5 edition remains in the `Obenseuer-BankInventory` repository.


A BepInEx 6 mod for [Obenseuer](https://store.steampowered.com/app/1554640/Obenseuer/) that adds a **bank inventory**: press a key to open a storage UI where you can deposit and take items, with **infinite storage** (base capacity, auto-expanding, multi-page) and **full save support**.

## Features

- Open/close the bank with a hotkey (default `O`).
- Deposit items from your inventory by dragging them into the bank (or use the game's "take all" button to withdraw everything).
- **Scrollable bank** (optional, off by default): the whole bank as one long page you scroll with the mouse wheel, instead of pages. Setting `Storage > ScrollableBank`.
- **Alt + hover** (optional, off by default): hold Alt and point at an item to move its whole stack to the other open inventory. Setting `Hover > AltHoverMove`. It also works while a crafting station is open; turn `Hover > AltHoverAtStations` off to stop that.
- **Alt + hover to buy and sell** (on by default): in a shop, hold Alt and point at an item to sell (your side) or buy (the shop's side) the whole stack, with no amount slider. The game's money, stolen item and space checks still apply. Setting `Hover > AltHoverTrade`.
- **Stack button**: moves matching items from your main inventory into the bank in two passes (top up existing stacks, then place the rest into free slots), inspired by LOMS' Inventory Tweaks. It only uses the player main inventory as the source and never touches the Backpack item (14930).
- **Infinite storage**: starts with 30 slots; whenever the storage becomes full it automatically grows by one page. You can never lose items to the floor because there is always at least one free slot.
- **Search**: a search box at the top of the screen filters the bank to matching stacks from every page (name, liquid inside or category).
- **Search any storage**: the backpack and every container get the same box; matching slots are outlined and the rest dimmed.
- **Multiple pages**: the UI shows 88 slots per page; navigate with `Shift + [` / `Shift + ]` (previous / next page).
- **Take ingredients from the bank**: at a crafting station, a button moves only the missing ingredients for the shown recipe from the bank into the station (the game's own matching: item groups, liquids, amounts). At a furniture workbench it moves the missing materials into your inventory. Choose the amount with - / + / Max (Max = what the station and bank can cover; recipes that make a liquid show the amount in liters). A second button sends the station's items (or the blueprint's materials you carry) back to the bank. Optional auto-fill when you pick a recipe. Works alongside Craft From Storage.
- **Ctrl + click on Fill**: at a barrel or fermenter, holding Ctrl while you click Fill fills as many containers as it can in one go (from the station, your inventory and the bank). A plain click fills one. Setting `CtrlClickFillsAll`.
- **Tenement upgrades from the bank**: upgrades and renovations count the materials in the bank and take from it only what the tenement storages and your inventory are missing (`[Tenement] UseBankForUpgrades`).
- **Save support**: the bank is a global savable object (`Storage.global = true`), serialized into `Globals.tnmt` by the game's save system. It survives scene changes and save/load cycles.
- **Backup copy**: after every save the mod also writes `bankinventory.json` into the save folder (the bank in the game's own format). After every load the bank is set from it, so it always matches the save you loaded (saves made before 1.9.2 have no copy yet).
- Everything is configurable in the BepInEx config file.

## Requirements

- [BepInEx 6](https://github.com/BepInEx/BepInEx) (x64) installed in the game folder (tested with 6.0.0-pre.2)
- Obenseuer (Windows, x64, .NET Framework 4.7.2 / net472 runtime)

## Installation

1. Build the mod (see below) or grab the release DLL.
2. Copy `Obenseuer-BankInventory.dll` into `BepInEx/plugins/` inside your Obenseuer folder.
3. Launch the game. Press `O` to open/close the bank.

## Configuration

The config file `BepInEx/config/com.juanberta.obenseuer.bankinventory.cfg` is generated on first run:

| Section | Key | Default | Description |
| --- | --- | --- | --- |
| General | `OpenBankKey` | `O` | Key that opens/closes the bank inventory (default `O`; `B` is used by the game's Head Lamp Use) |
| General | `NextPageKey` | `Shift + ]` (RightBracket) | Key to go to the next bank page |
| General | `PreviousPageKey` | `Shift + [` (LeftBracket) | Key to go to the previous bank page |
| General | `StackButton` | `true` | Show the mod's STACK button next to Sort / Take All in the bank panel. Set to `false` if you use Inventory Tweaks and don't want a second STACK button |
| Hover | `AltHoverMove` | `false` | Hold Alt and hover an item to move its whole stack to the other open inventory |
| Hover | `AltHoverAtStations` | `true` | Also do this while a crafting station, stove or farm is open |
| Hover | `AltHoverTrade` | `true` | In a shop, hold Alt and hover an item to buy or sell the whole stack |
| Storage | `BaseCapacity` | `30` | Initial number of slots. The bank expands automatically when it becomes full |
| Storage | `ScrollableBank` | `false` | Show the whole bank as one page you scroll with the mouse wheel (`[` / `]` scroll one screen); applies the next time you open the bank |
| Storage | `PageSize` | `88` | Slots shown per page (the game UI grid supports 88 slots) |

## Building

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" Obenseuer-BankInventory.csproj /p:Configuration=Release /p:Platform=x64
```

Output: `bin\Release\Obenseuer-BankInventory.dll`

The project targets **net472 / x64 / LangVersion 7.3** (BepInEx 6 style) and references the game assemblies from the Steam install `C:\Program Files (x86)\Steam\steamapps\common\Obenseuer\Obenseuer_Data\Managed\` and BepInEx core from `C:\Program Files (x86)\Steam\steamapps\common\Obenseuer\BepInEx\core\` (BepInEx.Core.dll / BepInEx.Unity.Mono.dll). Adjust the HintPaths if your game is installed elsewhere.

## How it works (design notes)

- `BankStorage` extends the game's `Storage` component. It reuses the game's own slot/storage machinery (`StorageSlot`, `SlotController`, stacking, dragging), so all vanilla behaviors (stack merging, item meta, perishables...) work out of the box.
- **Infinite growth**: `Update()` checks `Storage.IsStorageFull()` while the bank is open. When the storage is full, `ExpandByPage()` appends one page of fresh slots and refreshes every controller's `Siblings` array so new stacks can spread into the new slots. Because the storage is never actually full during play, the game's "drop to floor" overflow path is never hit when dragging items in.
- **Paging**: all slots get a slot UI created once when the bank opens; the current page's slots are `SetActive(true)` and the others are hidden. Hidden slots still keep their UI objects, which keeps vanilla code that iterates all slots (e.g. the "Take All" button) null-safe. Pages are switched with `[` / `]`, and the panel title shows `Page X/Y`.
- **Saving**: the bank GameObject is `DontDestroyOnLoad` and registered into `SaveController.DontDestroyOnLoadObjects`. It overrides `OnSavingGameSpecial()` / `OnLoadingGameSpecial()` to serialize via `SaveController.SerializeData/DeSerializeData(this, global=true)`, so its contents live in the global save (`Globals.tnmt`) and survive scene changes and save/load cycles.

## Credits

- **LOMS' [obenseuer-inventory-tweaks](https://github.com/LOMS/obenseuer-inventory-tweaks)**: the Stack button implementation in this mod (source selection, two-pass stacking, liquid-aware item kind matching) was inspired by LOMS' Inventory Tweaks. Thanks for sharing the approach!

## License

MIT
*ï¼ˆå†…å®¹ç”±AIç”Ÿæˆï¼Œä»…ä¾›å‚è€ƒï¼‰*
