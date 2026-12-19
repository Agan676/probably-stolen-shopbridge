using System;
using System.Collections.Generic;
using HarmonyLib;

/// <summary>
/// Harmony 捕获层：在游戏把物品放进/取出仓储时，把（仓储, 物品）配对抄下来，
/// 之后就能用 GameInventory.UncheckedAccept / Expel 直接搬，绕过拖拽。
/// </summary>
public static class ShopBridgeCapture
{
    public struct Slot
    {
        public GameInventory Inv;
        public GameItem Item;
    }

    public static readonly List<GameItem> DoubledItems = new List<GameItem>();
    public static readonly List<Slot> Slots = new List<Slot>();
    public static readonly Dictionary<GameInventory, GameItem> Containers = new Dictionary<GameInventory, GameItem>();
    public static readonly List<string> Log = new List<string>();

    public static void Note(string s)
    {
        if (Log.Count > 300) Log.RemoveAt(0);
        Log.Add(s);
    }

    public static string NameOf(GameItem item)
    {
        try { return item == null ? "null" : item.name; } catch { return "?"; }
    }

    public static void RecordDouble(GameItem item)
    {
        if (item == null) return;
        if (!DoubledItems.Contains(item)) DoubledItems.Add(item);
        Note("double:" + NameOf(item));
    }

    public static void RecordContainer(GameInventory inv, GameItem item)
    {
        if (inv == null) return;
        if (!Containers.ContainsKey(inv)) Containers[inv] = item;
        Note("container:" + NameOf(item));
    }

    public static void RecordSlot(GameInventory inv, GameItem item)
    {
        if (inv == null || item == null) return;
        for (int i = 0; i < Slots.Count; i++)
        {
            if (Slots[i].Item == item)
            {
                Slots[i] = new Slot { Inv = inv, Item = item };
                return;
            }
        }
        Slots.Add(new Slot { Inv = inv, Item = item });
        if (Slots.Count > 600) Slots.RemoveAt(0);
        Note("slot:" + NameOf(item));
    }

    public static void DropSlot(GameItem item)
    {
        if (item == null) return;
        Slots.RemoveAll(s => s.Item == item);
    }

    public static Slot? Find(string nameOrId)
    {
        foreach (var s in Slots)
        {
            if (s.Item == null) continue;
            string nm, id;
            try { nm = s.Item.name; } catch { nm = null; }
            try { id = s.Item.identifier; } catch { id = null; }
            if (nm == nameOrId || id == nameOrId) return s;
        }
        return null;
    }

    public static GameItem FindDouble(string name)
    {
        foreach (var it in DoubledItems)
            if (it != null && NameOf(it) == name) return it;
        return null;
    }
}

[HarmonyPatch(typeof(ContainerHelper), "InitContainerItem")]
public static class PatchInitContainerItem
{
    static void Postfix(GameInventory itemInventory, GameItem item) { ShopBridgeCapture.RecordContainer(itemInventory, item); }
}

[HarmonyPatch(typeof(ItemMouseDoubleClickHandler), "OpenContentAction")]
public static class PatchOpenContent
{
    static void Postfix(GameItem newItem) { ShopBridgeCapture.RecordDouble(newItem); }
}

[HarmonyPatch(typeof(ItemMouseDoubleClickHandler), "OpenExamineAction")]
public static class PatchOpenExamine
{
    static void Postfix(GameItem newItem) { ShopBridgeCapture.RecordDouble(newItem); }
}

[HarmonyPatch(typeof(SaveManager), "DecodeNodes")]
public static class PatchDecodeNodes
{
    static void Postfix(GameItem __result) { ShopBridgeCapture.RecordDouble(__result); }
}

[HarmonyPatch(typeof(MachineHelper), "GetSlot")]
public static class PatchMachineGetSlot
{
    static void Postfix(GameItem machine) { ShopBridgeCapture.RecordDouble(machine); }
}
