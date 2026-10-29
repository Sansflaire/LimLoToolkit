using System;
using System.Linq;

using FFXIVClientStructs.FFXIV.Client.Game;

using Lumina.Excel.Sheets;

namespace LimLoToolkit.Tools;

/// <summary>
/// The Keybound Brawler event currency, MGC ("You obtain 350 MGC." after every match, chat
/// 2026-10-29). It is not in the Currency inventory container — the Brain's currency list,
/// which reads that container, does not have it — so its item ID is looked up by name in the
/// Item sheet, and the count is asked of the game's own item counter.
/// </summary>
internal sealed unsafe class KeyboundTokens
{
    public const string Name = "MGC";
    private const int RefreshMs = 1000;

    private uint _itemId;
    private bool _looked;
    private long _nextAt;

    /// <summary>MGC held, or -1 before the first read / when it can't be found.</summary>
    public int Count { get; private set; } = -1;

    /// <summary>Framework thread only.</summary>
    public void Tick()
    {
        long now = Environment.TickCount64;
        if (now < _nextAt) return;
        _nextAt = now + RefreshMs;
        try
        {
            if (!_looked)
            {
                _looked = true;
                var row = Plugin.DataManager.GetExcelSheet<Item>()
                    .FirstOrDefault(i => string.Equals(i.Name.ExtractText(), Name, StringComparison.OrdinalIgnoreCase));
                _itemId = row.RowId;
                Plugin.Log.Information(_itemId == 0 ? $"[Keybound] no item named {Name}" : $"[Keybound] {Name} is item {_itemId}");
            }
            if (_itemId == 0) return;

            var im = InventoryManager.Instance();
            if (im == null) return;
            int count = im->GetInventoryItemCount(_itemId);
            if (count != Count) Plugin.Log.Debug($"[Keybound] {Name}: {count}");
            Count = count;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"[Keybound] {Name} read failed: {ex.Message}");
        }
    }
}
