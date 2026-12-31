using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using STS2Mobile.Patches;
using Xunit;

public class CodeWarmupTests
{
    private abstract class Card
    {
        public abstract void Draw();

        public void Discard() { }

        public T Find<T>() => default;

        public async Task<int> Play()
        {
            await Task.Delay(1);
            return await Task.FromResult(2);
        }

        public Func<int, int> Double() => n => n * 2;

        public static void GetGodotMethodList() { }
    }

    private static string[] Names() =>
        CodeWarmup.MethodsOf(typeof(Card)).Select(m => m.Name).ToArray();

    [Fact]
    public void LeavesOutWhatCannotOrNeedNotBeCompiled()
    {
        var names = Names();
        Assert.Contains("Discard", names);
        Assert.DoesNotContain("Draw", names);
        Assert.DoesNotContain("Find", names);
        Assert.DoesNotContain("GetGodotMethodList", names);
        Assert.DoesNotContain(".cctor", names);
    }

    [Fact]
    public void IncludesLambdas() => Assert.Contains(Names(), n => n.Contains("<Double>b__"));

    [Fact]
    public void EveryMethodIsReadyToCompile() =>
        Assert.All(CodeWarmup.MethodsOf(typeof(Card)), m => Assert.False(m.ContainsGenericParameters));

    // The compiler only makes state machines structs in release builds, and only
    // those get their own copy of the runtime's async methods.
    [Fact]
    public void IncludesTheAsyncSupportOfTheGamesOwnCode()
    {
        var type = typeof(CombatManager);
        var machines = type.GetNestedTypes(BindingFlags.NonPublic)
            .Count(t =>
                t.IsValueType
                && !t.ContainsGenericParameters
                && typeof(IAsyncStateMachine).IsAssignableFrom(t)
            );
        var methods = CodeWarmup.MethodsOf(type).ToList();

        Assert.NotEqual(0, machines);
        Assert.Equal(machines, methods.Count(m => m.Name == "Start" && m.IsGenericMethod));
        Assert.Contains(methods, m => m.Name == "AwaitUnsafeOnCompleted");
    }

    [Theory]
    [InlineData(typeof(CombatManager), true)]
    [InlineData(typeof(CardModel), true)]
    [InlineData(typeof(NMainMenu), false)]
    [InlineData(typeof(StrikeIronclad), false)]
    [InlineData(typeof(string), false)]
    public void PicksCodeEveryRunNeeds(Type type, bool expected) =>
        Assert.Equal(expected, CodeWarmup.CoreRank(type) >= 0);
}
