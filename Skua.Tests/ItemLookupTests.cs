using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Models.Items;
using Skua.Core.Scripts;
using System.Xml.Linq;
using Xunit;

namespace Skua.Tests;

/// <summary>
/// The inventory, bank, house and temporary inventory find one item by asking the game for one field of each item and
/// then for the item itself. These hold that to what fetching the whole array answered, and to the calls it should cost.
/// </summary>
public class ItemLookupTests
{
    private const string InventoryPath = "world.myAvatar.items";
    private const string BankPath = "world.bankinfo.items";
    private const string HousePath = "world.myAvatar.houseitems";
    private const string TempPath = "world.myAvatar.tempitems";

    /// <summary>Stands in for the game: item arrays by path, answering the calls as skua.swf does.</summary>
    private sealed class FakeGame : IFlashUtil
    {
        public Dictionary<string, JArray> Arrays { get; } = new();
        public List<string> Calls { get; } = new();

        /// <summary>Runs once, after the next answer to selectArrayObjects: the game changing between two calls.</summary>
        public Action? AfterSelect { get; set; }

        /// <summary>Returned for selectArrayObjects in place of the real answer.</summary>
        public string? SelectAnswer { get; set; }

        public event FlashCallHandler? FlashCall { add { } remove { } }

        public string? Call(string function, params object[] args)
        {
            Calls.Add(function);
            Arrays.TryGetValue((string)args[0], out JArray? array);
            switch (function)
            {
                case "getGameObject":
                    return array is null ? "null" : array.ToString(Formatting.None);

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

    /// <summary>The lookups as they were: the interface defaults over the whole array.</summary>
    private sealed class WholeArray<T>(IFlashUtil game, string path) : ICheckInventory<T> where T : ItemBase
    {
        public List<T> Items => game.GetGameObject<List<T>>(path) ?? new();
    }

    private static Lazy<TService> None<TService>() => new(() => throw new InvalidOperationException($"{typeof(TService).Name} is not part of a lookup."));

    private static ScriptInventory Inventory(FakeGame game) =>
        new(new Lazy<IFlashUtil>(game), None<IScriptSend>(), None<IScriptOption>(), None<IScriptWait>(), None<IScriptMap>(), None<IScriptManager>(), None<IScriptPlayer>());

    private static ScriptBank Bank(FakeGame game, bool loaded = true) =>
        new(new Lazy<IFlashUtil>(game), None<IScriptSend>(), None<IScriptMap>(), None<IScriptWait>(), None<IScriptInventory>(), None<IScriptOption>(), None<IScriptManager>(), None<IScriptPlayer>()) { Loaded = loaded };

    private static ScriptHouseInv House(FakeGame game) =>
        new(new Lazy<IFlashUtil>(game), None<IScriptSend>(), None<IScriptOption>(), None<IScriptWait>(), None<IScriptMap>(), None<IScriptManager>(), None<IScriptPlayer>(), None<IScriptInventory>());

    private static ScriptTempInv Temp(FakeGame game) => new(new Lazy<IFlashUtil>(game));

    private static JObject Item(int id, string name, int quantity, string type = "Item", int stack = 1000, bool equipped = false) => new()
    {
        ["ItemID"] = id,
        ["sName"] = name,
        ["iQty"] = quantity,
        ["iStk"] = stack,
        ["sType"] = type,
        ["CharItemID"] = id * 10,
        ["bEquip"] = equipped ? 1 : 0,
        ["sDesc"] = "A description the lookup should not have to read for every item."
    };

    private static JArray Items() => new()
    {
        Item(1, "Gem", 5),
        Item(2, "Shard", 10, stack: 10),
        Item(3, "Legion Revenant", 1, type: "Class", equipped: true),
        Item(4, "Twin", 2),
        Item(5, "Twin", 9),
        Item(6, "  Padded Name ", 3),
        Item(7, "Empty Stack", 0),
        new JObject(Item(8, "Id As Text", 4)) { ["ItemID"] = "8" },
        Item(9, "Blade", 1, type: "Sword", equipped: true),
    };

    private static readonly string[] Names =
    {
        "Gem", "gem", "GEM", "Shard", "Legion Revenant", "legion revenant", "Twin", "Padded Name", "  Padded Name ", " Gem",
        "Empty Stack", "Id As Text", "Blade", "Missing", ""
    };

    private static readonly int[] Ids = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, -1 };
    private static readonly int[] Quantities = { 0, 1, 2, 3, 5, 9, 10, 11, 1000 };

    private static string? Json(object? item) => item is null ? null : JsonConvert.SerializeObject(item);

    private static void AnswersAsTheWholeArrayDid<T>(ICheckInventory<T> lookups, ICheckInventory<T> whole) where T : ItemBase
    {
        foreach (string name in Names)
        {
            Assert.True(Json(whole.GetItem(name)) == Json(lookups.GetItem(name)), $"GetItem(\"{name}\")");
            Assert.True(whole.TryGetItem(name, out T? expected) == lookups.TryGetItem(name, out T? actual) && Json(expected) == Json(actual), $"TryGetItem(\"{name}\")");
            Assert.True(whole.GetQuantity(name) == lookups.GetQuantity(name), $"GetQuantity(\"{name}\")");
            Assert.True(whole.IsMaxStack(name) == lookups.IsMaxStack(name), $"IsMaxStack(\"{name}\")");
            foreach (int quantity in Quantities)
                Assert.True(whole.Contains(name, quantity) == lookups.Contains(name, quantity), $"Contains(\"{name}\", {quantity})");
        }

        foreach (int id in Ids)
        {
            Assert.True(Json(whole.GetItem(id)) == Json(lookups.GetItem(id)), $"GetItem({id})");
            Assert.True(whole.TryGetItem(id, out T? expected) == lookups.TryGetItem(id, out T? actual) && Json(expected) == Json(actual), $"TryGetItem({id})");
            Assert.True(whole.GetQuantity(id) == lookups.GetQuantity(id), $"GetQuantity({id})");
            Assert.True(whole.IsMaxStack(id) == lookups.IsMaxStack(id), $"IsMaxStack({id})");
            foreach (int quantity in Quantities)
                Assert.True(whole.Contains(id, quantity) == lookups.Contains(id, quantity), $"Contains({id}, {quantity})");
        }

        foreach (int quantity in Quantities)
        {
            foreach (bool needAll in new[] { true, false })
            {
                Assert.Equal(whole.Contains(needAll, quantity, "Gem", "Shard"), lookups.Contains(needAll, quantity, "Gem", "Shard"));
                Assert.Equal(whole.Contains(needAll, quantity, "Gem", "Missing"), lookups.Contains(needAll, quantity, "Gem", "Missing"));
                Assert.Equal(whole.Contains(needAll, quantity, 1, 2), lookups.Contains(needAll, quantity, 1, 2));
                Assert.Equal(whole.Contains(needAll, quantity, 10, 2), lookups.Contains(needAll, quantity, 10, 2));
            }
        }
    }

    [Fact]
    public void Inventory_lookups_answer_as_the_whole_inventory_did()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items() } };
        AnswersAsTheWholeArrayDid(Inventory(game), new WholeArray<InventoryItem>(game, InventoryPath));
    }

    [Fact]
    public void Bank_lookups_answer_as_the_whole_bank_did()
    {
        FakeGame game = new() { Arrays = { [BankPath] = Items() } };
        AnswersAsTheWholeArrayDid(Bank(game), new WholeArray<InventoryItem>(game, BankPath));
    }

    [Fact]
    public void House_lookups_answer_as_the_whole_house_inventory_did()
    {
        FakeGame game = new() { Arrays = { [HousePath] = Items() } };
        AnswersAsTheWholeArrayDid(House(game), new WholeArray<InventoryItem>(game, HousePath));
    }

    [Fact]
    public void Temporary_lookups_answer_as_every_temporary_item_did()
    {
        FakeGame game = new() { Arrays = { [TempPath] = Items() } };
        AnswersAsTheWholeArrayDid(Temp(game), new WholeArray<ItemBase>(game, TempPath));
    }

    [Fact]
    public void Lookups_on_an_empty_array_answer_as_the_whole_array_did()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = new JArray() } };
        AnswersAsTheWholeArrayDid(Inventory(game), new WholeArray<InventoryItem>(game, InventoryPath));
    }

    [Fact]
    public void The_whole_array_is_never_fetched_while_the_game_answers()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items(), [BankPath] = Items(), [HousePath] = Items(), [TempPath] = Items() } };
        IScriptInventory inventory = Inventory(game);
        IScriptBank bank = Bank(game);
        IScriptHouseInv house = House(game);
        IScriptTempInv temp = Temp(game);

        foreach (string name in Names)
        {
            inventory.Contains(name, 2);
            inventory.GetQuantity(name);
            inventory.IsEquipped(name);
            bank.TryGetItem(name, out _);
            house.IsMaxStack(name);
            temp.Contains(name);
        }
        foreach (int id in Ids)
        {
            inventory.IsEquipped(id);
            bank.Contains(id, 3);
            house.GetItem(id);
            temp.GetQuantity(id);
        }

        Assert.Equal(0, game.Count("getGameObject"));
    }

    [Fact]
    public void An_item_that_is_not_held_costs_one_call()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items() } };
        IScriptInventory inventory = Inventory(game);

        Assert.False(inventory.Contains("Missing"));
        Assert.Null(inventory.GetItem(10));

        Assert.Equal(new[] { "selectArrayObjects", "selectArrayObjects" }, game.Calls);
    }

    [Fact]
    public void An_item_that_is_held_costs_two_calls()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items() } };
        IScriptInventory inventory = Inventory(game);

        Assert.Equal(5, inventory.GetQuantity("Gem"));

        Assert.Equal(new[] { "selectArrayObjects", "getArrayObject" }, game.Calls);
    }

    [Fact]
    public void Asking_for_none_of_an_item_costs_no_call()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items() } };
        IScriptInventory inventory = Inventory(game);

        Assert.True(inventory.Contains("Missing", 0));
        Assert.True(inventory.Contains(10, 0));

        Assert.Empty(game.Calls);
    }

    [Fact]
    public void Two_items_of_one_name_are_both_weighed_but_only_the_first_is_returned()
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items() } };
        IScriptInventory inventory = Inventory(game);

        // The first Twin holds 2 and the second 9.
        Assert.True(inventory.Contains("Twin", 9));
        Assert.Equal(new[] { "selectArrayObjects", "getArrayObject", "getArrayObject" }, game.Calls);

        game.Calls.Clear();
        Assert.Equal(4, inventory.GetItem("Twin")!.ID);
        Assert.Equal(new[] { "selectArrayObjects", "getArrayObject" }, game.Calls);
    }

    [Fact]
    public void An_item_that_moved_between_the_two_calls_is_still_found()
    {
        JArray items = Items();
        FakeGame game = new() { Arrays = { [InventoryPath] = items } };
        IScriptInventory inventory = Inventory(game);

        // Gem is sold while the lookup is under way, so every later item is one place earlier than the game just said.
        game.AfterSelect = () => items.RemoveAt(0);

        Assert.Equal(10, inventory.GetQuantity("Shard"));
        Assert.Equal(new[] { "selectArrayObjects", "getArrayObject", "getGameObject" }, game.Calls);
    }

    [Fact]
    public void An_item_that_went_between_the_two_calls_is_not_found()
    {
        JArray items = Items();
        FakeGame game = new() { Arrays = { [InventoryPath] = items } };
        IScriptInventory inventory = Inventory(game);

        // The last item goes, so the place the game just gave is past the end.
        game.AfterSelect = () => items.RemoveAt(items.Count - 1);
        Assert.False(inventory.Contains("Blade"));

        // An earlier item goes, so the place now holds a different item.
        game.AfterSelect = () => items.RemoveAt(0);
        Assert.Null(inventory.GetItem("Gem"));
        Assert.Equal(2, inventory.GetItem("Shard")!.ID);
    }

    [Fact]
    public void An_item_added_between_the_two_calls_does_not_stand_in_for_the_one_asked_for()
    {
        JArray items = Items();
        FakeGame game = new() { Arrays = { [InventoryPath] = items } };
        IScriptInventory inventory = Inventory(game);

        game.AfterSelect = () => items.Insert(0, Item(50, "Newcomer", 1));
        Assert.Equal(1, inventory.GetItem("Gem")!.ID);

        game.AfterSelect = () => items.Insert(0, Item(51, "Another", 1));
        Assert.Equal(1, inventory.GetItem(1)!.ID);

        Assert.Equal(2, game.Count("getGameObject"));
    }

    [Fact]
    public void A_missing_array_is_an_empty_one()
    {
        // Logged out, or the house and bank not sent yet: the game has nothing at the path.
        FakeGame game = new();
        IScriptInventory inventory = Inventory(game);
        IScriptHouseInv house = House(game);
        IScriptTempInv temp = Temp(game);

        Assert.False(inventory.Contains("Gem"));
        Assert.Null(inventory.GetItem(1));
        Assert.Equal(0, house.GetQuantity("Gem"));
        Assert.False(temp.Contains(1));
        Assert.True(inventory.Contains("Gem", 0));
    }

    [Fact]
    public void A_bank_that_is_not_loaded_is_read_as_before()
    {
        FakeGame game = new();
        IScriptBank bank = Bank(game, loaded: false);

        Assert.False(bank.Contains("Gem"));
        Assert.Null(bank.GetItem(1));

        // Not tried the short way: asked to look through an array it does not have, the game writes to its log.
        Assert.Equal(new[] { "getGameObject", "getGameObject" }, game.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[1,")]
    public void An_answer_that_is_not_a_list_falls_back_to_the_whole_array(string answer)
    {
        FakeGame game = new() { Arrays = { [InventoryPath] = Items() }, SelectAnswer = answer };
        IScriptInventory inventory = Inventory(game);

        Assert.Equal(5, inventory.GetQuantity("Gem"));
        Assert.True(inventory.Contains(2, 10));
        Assert.Equal(2, game.Count("getGameObject"));
    }

    [Fact]
    public void Entries_that_are_not_items_are_passed_over()
    {
        JArray items = Items();
        items.Insert(0, JValue.CreateNull());
        items.Insert(3, new JObject { ["unrelated"] = true });
        FakeGame game = new() { Arrays = { [InventoryPath] = items } };
        IScriptInventory inventory = Inventory(game);

        Assert.Equal(1, inventory.GetItem("Gem")!.ID);
        Assert.Equal(3, inventory.GetItem(3)!.ID);
        Assert.True(inventory.Contains("Twin", 9));
        Assert.False(inventory.Contains("Missing"));
        Assert.Equal(0, game.Count("getGameObject"));
    }
}
