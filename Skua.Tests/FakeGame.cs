using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Skua.Core.Interfaces;
using System.Xml.Linq;

namespace Skua.Tests;

/// <summary>
/// Stands in for the game: values and item arrays by path, answering the calls as skua.swf does, and keeping count.
/// </summary>
internal sealed class FakeGame : IFlashUtil
{
    public Dictionary<string, JToken> Objects { get; } = new();
    public List<string> Calls { get; } = new();

    /// <summary>Runs once, after the next answer to selectArrayObjects: the game changing between two calls.</summary>
    public Action? AfterSelect { get; set; }

    /// <summary>Returned for selectArrayObjects in place of the real answer.</summary>
    public string? SelectAnswer { get; set; }

    public event FlashCallHandler? FlashCall { add { } remove { } }

    public string? Call(string function, params object[] args)
    {
        // No stamp, which skua.swf answers too when it can't make one: the list is then read with getGameObject, so the
        // tests count one call per whole read. FlashListReaderTests covers the stamps.
        if (function == "getListIfChanged")
            return string.Empty;

        Calls.Add(function);
        if (function == "equippedItems")
            return new JArray(((JArray)Objects["world.myAvatar.items"]).Where(item => (int?)(item as JObject)?["bEquip"] == 1)).ToString(Formatting.None);

        Objects.TryGetValue((string)args[0], out JToken? value);
        JArray? array = value as JArray;
        switch (function)
        {
            // A path through something that is not there is null to the game, not an error.
            case "getGameObject":
                return value is null ? "null" : value.ToString(Formatting.None);

            case "selectArrayObjects":
                if (array is null)
                    return string.Empty;
                string field = (string)args[1];
                string keys = SelectAnswer ?? new JArray(array.Select(item => item is JObject o ? o[field] ?? JValue.CreateNull() : JValue.CreateNull())).ToString(Formatting.None);
                Action? change = AfterSelect;
                AfterSelect = null;
                change?.Invoke();
                return keys;

            case "getArrayObject":
                int index = (int)args[1];
                return array is not null && index < array.Count ? array[index].ToString(Formatting.None) : "null";

            default:
                throw new NotSupportedException(function);
        }
    }

    public int Count(string function) => Calls.Count(call => call == function);

    public T? Call<T>(string function, params object[] args) => throw new NotSupportedException(function);

    public object? Call(string function, Type type, params object[] args) => throw new NotSupportedException(function);

    public object FromFlashXml(XElement el) => throw new NotSupportedException();

    public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();

    public void InitializeFlash() { }

    public void Dispose() { }
}
