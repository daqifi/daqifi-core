using System;
using System.Collections.Generic;
using Daqifi.Core.Automation;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Automation;

public class OutputRuleSetTests
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(5);
    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void SwitchesAtTheLimit_AndBackOnlyAfterTheHysteresis()
    {
        var set = Set(Above(3, hysteresis: 0.5));

        Assert.Equal([false], Run(set, 1.0));
        Assert.Equal([true], Run(set, 3.1));
        Assert.Equal([], Run(set, 2.9, 2.6, 4.0, 2.51));
        Assert.Equal([false], Run(set, 2.5));
    }

    [Fact]
    public void Below_SwitchesUnderTheLimit()
    {
        var set = Set(new OutputRule(LimitSide.Below, 2, 0.5, outputLevel: true, switchesBack: true, levelWhenBlind: false));

        Assert.Equal([false], Run(set, 2.0));
        Assert.Equal([true], Run(set, 1.9));
        Assert.Equal([], Run(set, 2.4));
        Assert.Equal([false], Run(set, 2.5));
    }

    [Fact]
    public void FirstValuePastTheLimit_Switches()
        => Assert.Equal([true], Run(Set(Above(3)), 4.0));

    /// <summary>An earlier run, or a program that crashed, can have left the pin high.</summary>
    [Fact]
    public void FirstValueInsideTheLimit_PutsTheOutputBack_ButNotForARuleThatStays()
    {
        Assert.Equal([false], Run(Set(Above(3)), 1.0));
        Assert.Equal([], Run(Set(Above(3, switchesBack: false)), 1.0));
    }

    [Fact]
    public void RuleThatStays_ActsAtEachTimePastTheLimit_AndNeverBack()
        => Assert.Equal([true, true], Run(Set(Above(3, switchesBack: false)), 1.0, 4.0, 1.0, 1.0, 4.0));

    [Fact]
    public void NoiseAtTheLimit_SwitchesAtMostOnceInTheInterval()
    {
        var set = Set(Above(3));
        var taken = new List<bool>();
        for (var ms = 0; ms < 10_000; ms++)
        {
            set.AddValue(0, ms % 2 == 0 ? 3.1 : 2.9);
            if (set.TakeLevel() is { } level) { taken.Add(level); }
            _clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        Assert.InRange(taken.Count, 2, 20);
        Assert.Contains(true, taken);
    }

    /// <summary>A pulse that comes and goes while the last switch still holds the next one back.</summary>
    [Fact]
    public void ShortPulseSoonAfterASwitch_StillReachesTheOutput()
    {
        var set = Set(Above(3));
        set.AddValue(0, 1);
        Assert.False(set.TakeLevel());
        set.AddValue(0, 4);
        set.AddValue(0, 1);

        Assert.Null(set.TakeLevel());
        _clock.Advance(OutputRuleSet.MinimumSwitchInterval);
        Assert.True(set.TakeLevel());
        Assert.Null(set.TakeLevel());
        _clock.Advance(OutputRuleSet.MinimumSwitchInterval);
        Assert.False(set.TakeLevel());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public void Silence_GivesTheLevelForBlind_OneTime_AndTheNextValueStartsAgain(bool? blind)
    {
        var set = Set(Above(3, blind: blind));
        Run(set, 4.0);

        _clock.Advance(Silence - TimeSpan.FromSeconds(2));
        Assert.Null(set.TakeLevel());
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(blind, set.TakeLevel());
        _clock.Advance(Silence);
        Assert.Null(set.TakeLevel());

        Assert.Equal([true], Run(set, 4.0));
    }

    [Fact]
    public void ValuesThatAreNotFinite_DoNotKeepTheRuleSeeing()
    {
        var set = Set(Above(3));
        Run(set, 4.0);

        var taken = new List<bool>();
        for (var i = 0; i < 6; i++) { taken.AddRange(Run(set, double.NaN, double.PositiveInfinity)); }

        Assert.Equal([false], taken);
    }

    [Fact]
    public void SignalThatNeverCame_IsBlindToo()
    {
        var set = Set(Above(3));
        Assert.Null(set.TakeLevel());
        _clock.Advance(Silence);
        Assert.False(set.TakeLevel());
    }

    [Fact]
    public void End_GivesTheLevelForBlindAtOnce_AndNothingAfterIt()
    {
        var set = Set(Above(3));
        set.AddValue(0, 1);
        Assert.False(set.TakeLevel());
        _clock.Advance(OutputRuleSet.MinimumSwitchInterval);
        set.AddValue(0, 4);
        Assert.True(set.TakeLevel());

        // No time has passed since the switch.
        set.End();
        Assert.False(set.TakeLevel());

        set.AddValue(0, 5);
        set.End();
        _clock.Advance(Silence * 2);
        Assert.Null(set.TakeLevel());
    }

    [Fact]
    public void End_WithoutALevelForBlind_DropsWhatWasHeldBack()
    {
        var set = Set(Above(3, blind: null));
        set.AddValue(0, 1);
        set.TakeLevel();
        set.AddValue(0, 4);
        set.End();

        _clock.Advance(Silence);
        Assert.Null(set.TakeLevel());
    }

    /// <summary>Two sensors for one fan: it runs until both are cool.</summary>
    [Fact]
    public void SilenceWithoutALevelForIt_DropsWhatTheRuleStillWanted()
    {
        var set = new OutputRuleSet([Above(3, blind: null)], TimeSpan.FromMilliseconds(100), _clock);
        set.AddValue(0, 1);
        Assert.False(set.TakeLevel());
        set.AddValue(0, 4);
        Assert.Null(set.TakeLevel());

        Assert.Empty(TakeEachStep(set));
    }

    [Fact]
    public void SilenceOfOneRule_KeepsWhatTheOtherOneStillWants()
    {
        var set = new OutputRuleSet([Above(3, blind: null), Above(3, blind: null)], TimeSpan.FromMilliseconds(100), _clock);
        set.AddValue(1, 4);
        Assert.True(set.TakeLevel());

        // The second rule is over and wants LOW. Then the first one wants HIGH, and goes blind before it gets that.
        set.AddValue(1, 1);
        set.AddValue(0, 4);
        Assert.Null(set.TakeLevel());

        Assert.Equal([false], TakeEachStep(set, () => set.AddValue(1, 1)));
    }

    [Fact]
    public void TwoRules_SwitchBackWhenTheLastOneIsOver()
    {
        var set = Set(Above(3), Above(3));
        Assert.Equal([false], Rows(set, [1, 1]));
        Assert.Equal([true], Rows(set, [4, 1]));
        Rows(set, [4, 4]);
        Assert.Equal([], Rows(set, [1, 4]));
        Assert.Equal([false], Rows(set, [1, 1]));
    }

    [Fact]
    public void RuleThatComesBack_GivesTheOutputToTheOneThatIsStillPast()
    {
        var set = Set(Above(3, output: false), Above(3, output: true));
        Assert.Equal([false], Rows(set, [4, double.NaN]));
        Assert.Equal([true], Rows(set, [4, 4]));
        Assert.Equal([false], Rows(set, [4, 1]));
    }

    /// <summary>A heater with two rules on one sensor: on below 2, off above 3, and as it was in between.</summary>
    [Fact]
    public void TwoRulesThatStay_MakeAThermostat()
    {
        var on = new OutputRule(LimitSide.Below, 2, 0, outputLevel: true, switchesBack: false, levelWhenBlind: false);
        var off = new OutputRule(LimitSide.Above, 3, 0, outputLevel: false, switchesBack: false, levelWhenBlind: false);
        var set = Set(on, off);

        Assert.Equal([true, false, true], Rows(set, [2.5, 2.5], [1.9, 1.9], [2.5, 2.5], [3.1, 3.1], [2.5, 2.5], [1.9, 1.9], [2.5, 2.5]));
        set.End();
        Assert.False(set.TakeLevel());
    }

    [Fact]
    public void BlindRule_DoesNotTakeTheOutputFromARuleThatIsPastItsLimit()
    {
        var set = Set(Above(3), Above(3));
        Rows(set, [4, 4]);

        var taken = new List<bool>();
        for (var i = 0; i < 8; i++) { taken.AddRange(Rows(set, [double.NaN, 4])); }

        Assert.DoesNotContain(false, taken);
        Assert.Equal([false], Rows(set, [double.NaN, 1]));
    }

    [Fact]
    public void BlindRule_GivesTheOutputBackToTheRuleThatIsStillPast()
    {
        var set = Set(Above(3, output: true), Above(3, output: false, blind: null));
        Assert.Equal([true, false], Rows(set, [4, 1], [4, 4]));

        var taken = new List<bool>();
        for (var i = 0; i < 8; i++) { taken.AddRange(Rows(set, [4, double.NaN])); }

        Assert.Equal([true], taken);
    }

    /// <summary>The level for blind is newer than what another rule still waited for.</summary>
    [Fact]
    public void LevelForBlind_IsNotUndoneByASwitchThatWasHeldBack()
    {
        var set = new OutputRuleSet([Above(3, blind: null), Above(3, blind: true)], TimeSpan.FromMilliseconds(100), _clock);
        set.AddValue(1, 1);
        set.AddValue(0, 4);
        Assert.True(set.TakeLevel());

        // The first rule is over and wants LOW, but the switch to HIGH was just now. Then the second one goes blind.
        Assert.Equal([true], TakeEachStep(set, () => set.AddValue(0, 1)));
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(1, 0, true)]
    public void TwoRulesPastBetweenTwoLooks_TheLaterOneWins(int earlier, int later, bool expected)
    {
        var set = Set(Above(3, output: true), Above(3, output: false));
        set.AddValue(earlier, 4);
        set.AddValue(later, 4);

        Assert.Equal(expected, set.TakeLevel());
        Assert.Empty(TakeEachStep(set));
    }

    [Fact]
    public void RuleThatComesBack_GivesTheOutputToTheNewestOfSeveral()
    {
        var set = Set(Above(3, output: true), Above(3, output: false), Above(3, output: true));
        Assert.Equal([true, false, true], Rows(set, [4, 1, 1], [4, 4, 1], [4, 4, 4]));

        Assert.Equal([false], Rows(set, [4, 4, 1]));
    }

    [Fact]
    public void ValueInsideTheLimitAfterSilence_PutsTheOutputBack()
    {
        var set = Set(Above(3, blind: true));
        Assert.Equal([false], Run(set, 1.0));
        _clock.Advance(Silence);
        Assert.True(set.TakeLevel());
        _clock.Advance(OutputRuleSet.MinimumSwitchInterval);

        Assert.Equal([false], Run(set, 1.0));
    }

    [Fact]
    public void RulesThatGoBlindTogether_LowWins()
    {
        var set = Set(Above(3, blind: true), Above(3, blind: false));
        set.End();
        Assert.False(set.TakeLevel());
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(3, -0.1)]
    [InlineData(3, double.NaN)]
    public void Rule_RefusesALimitThatCannotWork(double level, double hysteresis)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Above(level, hysteresis));

    [Fact]
    public void Arguments_AreChecked()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutputRule((LimitSide)7, 3, 0, true, true, false));
        Assert.Throws<ArgumentNullException>(() => new OutputRuleSet(null!, Silence));
        Assert.Throws<ArgumentNullException>(() => new OutputRuleSet([null!], Silence));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutputRuleSet([], TimeSpan.Zero));
        var set = Set(Above(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.AddValue(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.AddValue(-1, 0));
    }

    /// <summary>What comes out in one second, looked at every 50 ms.</summary>
    private List<bool> TakeEachStep(OutputRuleSet set, Action? value = null)
    {
        var taken = new List<bool>();
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(50));
            value?.Invoke();
            if (set.TakeLevel() is { } level) { taken.Add(level); }
        }

        return taken;
    }

    private static OutputRule Above(
        double level, double hysteresis = 0, bool output = true, bool switchesBack = true, bool? blind = false)
        => new(LimitSide.Above, level, hysteresis, output, switchesBack, blind);

    private OutputRuleSet Set(params OutputRule[] rules) => new(rules, Silence, _clock);

    /// <summary>One value of the only rule each second.</summary>
    private List<bool> Run(OutputRuleSet set, params double[] values)
        => Rows(set, Array.ConvertAll(values, value => new[] { value }));

    /// <summary>One value of each rule each second.</summary>
    private List<bool> Rows(OutputRuleSet set, params double[][] rows)
    {
        var taken = new List<bool>();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++) { set.AddValue(i, row[i]); }
            if (set.TakeLevel() is { } level) { taken.Add(level); }
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        return taken;
    }
}
