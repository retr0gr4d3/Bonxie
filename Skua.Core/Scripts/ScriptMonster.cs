using Skua.Core.Flash;
using Skua.Core.Interfaces;
using Skua.Core.Models.Monsters;

namespace Skua.Core.Scripts;

public partial class ScriptMonster : IScriptMonster
{
    private readonly Lazy<IFlashUtil> _lazyFlash;
    private readonly Lazy<IScriptMap> _lazyMap;
    private readonly Lazy<IScriptPlayer> _lazyPlayer;

    private IFlashUtil Flash => _lazyFlash.Value;
    private IScriptMap Map => _lazyMap.Value;
    private IScriptPlayer Player => _lazyPlayer.Value;

    public ScriptMonster(
        Lazy<IFlashUtil> flash,
        Lazy<IScriptMap> map,
        Lazy<IScriptPlayer> player)
    {
        _lazyFlash = flash;
        _lazyMap = map;
        _lazyPlayer = player;
    }

    [JsonCallBinding("getMonsters", Default = "new()")]
    private List<Monster> _mapMonsters = new();

    [JsonCallBinding("availableMonsters", Default = "new()")]
    public List<Monster> _currentAvailableMonsters = new();

    public List<Monster> CurrentMonsters
    {
        get
        {
            List<Monster>? monsters = MapMonsters;
            if (monsters is null || monsters.Count == 0)
                return new();

            // Read once: Player.Cell is a call to the game, and the filter runs for every monster in the map.
            string cell = Player.Cell;
            return monsters.FindAll(m => m.Cell == cell);
        }
    }

    public Dictionary<string, List<Monster>> GetCellMonsters()
    {
        if (Map.Cells is null)
            return new();
        Dictionary<string, List<Monster>> monsters = new();
        foreach (string cell in Map.Cells)
            monsters[cell] = ((IScriptMonster)this).GetMonstersByCell(cell);
        return monsters;
    }
}