using Newtonsoft.Json;
using Skua.Core.Interfaces;
using Skua.Core.Models.Items;

namespace Skua.Core.Scripts;

/// <summary>
/// Finds items in one of the game's item arrays without fetching the whole array.
/// </summary>
/// <remarks>
/// Fetching a whole inventory or bank makes the game serialize every field of every item, which freezes it for most
/// of a second. A lookup asks for one field of each item to find where the item is, then for the item at each place
/// that field matched.
/// <para>
/// These replace the <see cref="ICheckInventory{T}"/> defaults and must answer as they do. That includes names
/// matching whatever their case: string == ignores case in this assembly and in the interfaces (Caseless.Fody).
/// </para>
/// </remarks>
internal sealed class ItemLookup<T> where T : ItemBase
{
    // The game's names for ItemBase.Name and ItemBase.ID.
    private const string NameField = "sName";
    private const string IdField = "ItemID";

    private readonly Lazy<IFlashUtil> _flash;
    private readonly string _path;
    private readonly Func<List<T>?> _all;
    private readonly Func<bool> _ready;

    /// <param name="flash">The game bridge.</param>
    /// <param name="path">Path of the item array in the game.</param>
    /// <param name="all">Fetches the whole array, for when the short way cannot answer.</param>
    /// <param name="ready">Whether the array is expected to exist. While it is not, every lookup fetches the whole (empty) array.</param>
    public ItemLookup(Lazy<IFlashUtil> flash, string path, Func<List<T>?> all, Func<bool>? ready = null)
    {
        _flash = flash;
        _path = path;
        _all = all;
        _ready = ready ?? (() => true);
    }

    public T? Get(string name)
    {
        return FindByName(name).FirstOrDefault();
    }

    public T? Get(int id)
    {
        return FindById(id).FirstOrDefault();
    }

    /// <summary>The first item with this name that is <paramref name="preferred"/>, else the first one with this name.</summary>
    public T? Get(string name, Predicate<T> preferred)
    {
        List<T> found = FindByName(name);
        return found.Find(preferred) ?? found.FirstOrDefault();
    }

    /// <inheritdoc cref="Get(string, Predicate{T})"/>
    public T? Get(int id, Predicate<T> preferred)
    {
        List<T> found = FindById(id);
        return found.Find(preferred) ?? found.FirstOrDefault();
    }

    public bool Contains(string name, int quantity)
    {
        return quantity == 0 || FindByName(name).Exists(item => IsEnough(item, quantity));
    }

    public bool Contains(int id, int quantity)
    {
        return quantity == 0 || FindById(id).Exists(item => IsEnough(item, quantity));
    }

    // The game's name is trimmed here because an item's Name is trimmed when the item is read (TrimConverter), so
    // both ways compare the same text. The name asked for is compared as given, as it always was: a padded one
    // finds nothing either way.
    private List<T> FindByName(string name)
    {
        return Find<string?>(NameField, key => key?.Trim() == name, item => item.Name == name);
    }

    private List<T> FindById(int id)
    {
        return Find<int?>(IdField, key => key == id, item => item.ID == id);
    }

    // A class is a single item whose quantity holds its class points.
    private static bool IsEnough(T item, int quantity)
    {
        return item.Quantity >= quantity || item.Category == ItemCategory.Class;
    }

    private List<T> Find<TKey>(string field, Func<TKey, bool> isKey, Func<T, bool> isItem)
    {
        return FindByField(field, isKey, isItem) ?? FindInAll(isItem);
    }

    /// <summary>
    /// The matching items in the order the game holds them, or <see langword="null"/> when the short way cannot answer.
    /// </summary>
    private List<T>? FindByField<TKey>(string field, Func<TKey, bool> isKey, Func<T, bool> isItem)
    {
        if (!_ready())
            return null;

        try
        {
            // Empty when the game has no array at the path, or did not answer.
            string? json = _flash.Value.Call("selectArrayObjects", _path, field);
            if (string.IsNullOrEmpty(json))
                return null;

            List<TKey>? keys = JsonConvert.DeserializeObject<List<TKey>>(json);
            if (keys is null)
                return null;

            List<T> found = new();
            for (int i = 0; i < keys.Count; i++)
            {
                if (!isKey(keys[i]))
                    continue;

                // The array can change between the calls. If this is no longer the item, only the whole array can say.
                // Every place that matched is asked for, even by a caller that wants the first item only: when two
                // items match and one added or removed ahead of them has moved them along, the first place may now
                // hold the second item, and it is the last place, holding neither, that shows the move.
                T? item = _flash.Value.GetArrayObject<T>(_path, i);
                if (item is null || !isItem(item))
                    return null;

                found.Add(item);
            }
            return found;
        }
        catch
        {
            // As reading the whole array does: whatever goes wrong, the answer comes from what the game returns next.
            return null;
        }
    }

    private List<T> FindInAll(Func<T, bool> isItem)
    {
        List<T> found = new();
        foreach (T item in _all() ?? new())
        {
            if (item is not null && isItem(item))
                found.Add(item);
        }
        return found;
    }
}
