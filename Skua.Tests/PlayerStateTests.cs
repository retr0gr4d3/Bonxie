using Skua.Core.Interfaces;
using Skua.Core.Scripts;
using Xunit;

namespace Skua.Tests;

/// <summary>
/// Alive, InCombat and Playing are read constantly by the timers and by scripts, and every read is a call to the game.
/// </summary>
public class PlayerStateTests
{
    private const string StatePath = "world.myAvatar.dataLeaf.intState";

    private static Lazy<TService> None<TService>() => new(() => throw new InvalidOperationException($"{typeof(TService).Name} is not part of reading the state."));

    private static IScriptPlayer Player(FakeGame game) =>
        new ScriptPlayer(new Lazy<IFlashUtil>(game), None<IScriptOption>(), None<IScriptWait>(), None<IScriptInventory>());

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, true, true)]
    public void The_state_says_whether_the_player_is_alive_and_fighting(int state, bool alive, bool inCombat)
    {
        FakeGame game = new() { Objects = { [StatePath] = state } };
        IScriptPlayer player = Player(game);

        Assert.Equal(state, player.State);
        Assert.Equal(alive, player.Alive);
        Assert.Equal(inCombat, player.InCombat);
    }

    [Fact]
    public void Reading_the_state_is_one_call()
    {
        FakeGame game = new() { Objects = { [StatePath] = 2 } };
        IScriptPlayer player = Player(game);

        _ = player.State;
        _ = player.Alive;
        _ = player.InCombat;

        Assert.Equal(new[] { "getGameObject", "getGameObject", "getGameObject" }, game.Calls);
    }

    [Fact]
    public void With_no_avatar_the_player_is_not_alive()
    {
        // Logged out, or the avatar not made yet: the game has nothing along the path.
        FakeGame game = new();
        IScriptPlayer player = Player(game);

        Assert.Equal(0, player.State);
        Assert.False(player.Alive);
        Assert.False(player.InCombat);
        Assert.Equal(3, game.Count("getGameObject"));
        Assert.Equal(3, game.Calls.Count);
    }
}
