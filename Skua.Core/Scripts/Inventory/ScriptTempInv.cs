using Skua.Core.Flash;
using Skua.Core.Interfaces;
using Skua.Core.Models.Items;

namespace Skua.Core.Scripts;

public partial class ScriptTempInv : IScriptTempInv
{
    private readonly Lazy<IFlashUtil> _lazyFlash;
    private IFlashUtil Flash => _lazyFlash.Value;

    public ScriptTempInv(Lazy<IFlashUtil> flash)
    {
        _lazyFlash = flash;
        _lookup = new(flash, ItemsPath, () => Items);
    }

    private const string ItemsPath = "world.myAvatar.tempitems";
    private readonly ItemLookup<ItemBase> _lookup;

    [ObjectBinding(ItemsPath, Default = "new()")]
    private List<ItemBase> _items;

    // The item lookups ask the game for the one item, not for every temporary item: see ItemLookup.
    public bool Contains(string name, int quantity = 1) => _lookup.Contains(name, quantity);

    public bool Contains(int id, int quantity = 1) => _lookup.Contains(id, quantity);

    public ItemBase? GetItem(string name) => _lookup.Get(name);

    public ItemBase? GetItem(int id) => _lookup.Get(id);
}