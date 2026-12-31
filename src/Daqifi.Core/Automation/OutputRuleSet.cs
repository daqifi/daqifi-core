using System;
using System.Collections.Generic;
using System.Linq;

namespace Daqifi.Core.Automation;

/// <summary>
/// Decides the level of one digital output from the values that its rules look at. It sends nothing: the caller
/// gives it the values, calls <see cref="TakeLevel"/> regularly, and drives the pin with what that returns.
/// </summary>
/// <remarks>
/// <para>
/// A rule acts when its value goes past the limit, and for a rule with <see cref="OutputRule.SwitchesBack"/> also
/// when it comes back. The first value counts too, so the output matches the signal from the start of a run,
/// whatever level an earlier run left on the pin. Between these moments the set returns nothing, so a level that
/// a person sets by hand stays until a rule acts again.
/// </para>
/// <para>
/// With several rules, the last one that went past its limit has the output. When it comes back, a rule that is
/// still past its limit gets the output, and only without one does the output switch back.
/// </para>
/// <para>
/// A rule that has had no finite value for <c>silence</c> is blind, and so is each rule after
/// <see cref="End"/>. The output then gets <see cref="OutputRule.LevelWhenBlind"/>, unless a rule that still sees
/// its signal is past its limit. When rules that go blind together ask for different levels, low wins.
/// </para>
/// <para>
/// This cannot protect anything when the link to the board or the program itself fails: the board keeps the last
/// level that it was given. Do not use it where a failure can hurt a person or break equipment.
/// </para>
/// <para>Not safe for use from several threads at the same time.</para>
/// </remarks>
public sealed class OutputRuleSet
{
    private readonly RuleState[] _rules;
    private readonly TimeSpan _silence;
    private readonly TimeProvider _clock;

    /// <summary>Counts what the rules did, to know which one was last.</summary>
    private long _events;

    /// <summary>A level that does not wait for <see cref="MinimumSwitchInterval"/>.</summary>
    private bool? _pendingBlind;

    private long? _lastTaken;
    private bool _hasEnded;

    /// <summary>
    /// The shortest time between two levels, so a noisy signal cannot wear out a relay or fill the link with
    /// commands. The first change after a quiet time, and the level of a rule that went blind, do not wait.
    /// </summary>
    public static readonly TimeSpan MinimumSwitchInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Starts a run of the rules. Make a new set for each run.</summary>
    /// <param name="rules">The rules of the output.</param>
    /// <param name="silence">
    /// How long a rule waits for a finite value before it is blind. Use several times the interval between two
    /// values, and longer than the usual pauses of the link.
    /// </param>
    /// <param name="timeProvider">The clock, or null for the one of the system.</param>
    /// <exception cref="ArgumentNullException"><paramref name="rules"/> is null, or has a null in it.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="silence"/> is not positive.</exception>
    public OutputRuleSet(IEnumerable<OutputRule> rules, TimeSpan silence, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(silence, TimeSpan.Zero);
        _clock = timeProvider ?? TimeProvider.System;
        _silence = silence;
        var now = _clock.GetTimestamp();
        _rules = rules
            .Select(rule => new RuleState(rule ?? throw new ArgumentNullException(nameof(rules))) { LastValueAt = now })
            .ToArray();
    }

    /// <summary>
    /// Gives the next value of the signal of a rule. A value that is not finite says nothing about the signal, so
    /// it is ignored and does not keep the rule from going blind. After <see cref="End"/> nothing happens.
    /// </summary>
    /// <param name="ruleIndex">The place of the rule in the list that the set was made with.</param>
    /// <param name="value">The value, in the unit of <see cref="OutputRule.Level"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">There is no rule at <paramref name="ruleIndex"/>.</exception>
    public void AddValue(int ruleIndex, double value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ruleIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ruleIndex, _rules.Length);
        if (_hasEnded || !double.IsFinite(value))
        {
            return;
        }

        var state = _rules[ruleIndex];
        var isFirst = !state.HasValue;
        var wasPast = state.IsPast;
        state.HasValue = true;
        state.IsBlind = false;
        state.LastValueAt = _clock.GetTimestamp();
        state.IsPast = state.Rule.IsPast(value, wasPast);

        if (state.IsPast && !wasPast)
        {
            state.RaisedAs = ++_events;
            state.PendingRaise = new Switch(state.Rule.OutputLevel, _events);
        }
        else if (!state.IsPast && (wasPast || isFirst) && state.Rule.SwitchesBack)
        {
            var other = LastRaised();
            if (other is null)
            {
                state.PendingReturn = new Switch(!state.Rule.OutputLevel, ++_events);
            }
            else if (wasPast && other.RaisedAs < state.RaisedAs)
            {
                state.PendingReturn = new Switch(other.Rule.OutputLevel, ++_events);
            }
        }
    }

    /// <summary>
    /// Returns the level that the output must get now, one time for each change, or null when there is nothing to
    /// do. Call it after new values, and also regularly without them: only then can a rule go blind and a level
    /// that was held back come out.
    /// </summary>
    public bool? TakeLevel()
    {
        var now = _clock.GetTimestamp();
        if (!_hasEnded)
        {
            GoBlind(_rules.Where(state => !state.IsBlind && _clock.GetElapsedTime(state.LastValueAt, now) >= _silence));
        }

        if (_pendingBlind is { } blind)
        {
            _pendingBlind = null;
            _lastTaken = now;
            return blind;
        }

        if (_lastTaken is { } last && _clock.GetElapsedTime(last, now) < MinimumSwitchInterval)
        {
            return null;
        }

        // A rise comes first, also when it is over by now, so that a short pulse reaches the output.
        var raise = Newest(state => state.PendingRaise);
        var next = raise ?? Newest(state => state.PendingReturn);
        if (next is not { } taken)
        {
            return null;
        }

        foreach (var state in _rules)
        {
            state.PendingRaise = null;
            if (state.PendingReturn is { } back && back.Order <= taken.Order)
            {
                state.PendingReturn = null;
            }
        }

        _lastTaken = now;
        return taken.Level;
    }

    /// <summary>
    /// Ends the run, because the stream stops or the rules change. Each rule is then blind, and the next
    /// <see cref="TakeLevel"/> returns the level for that at once. Call this while the board can still take a
    /// command.
    /// </summary>
    public void End()
    {
        if (_hasEnded)
        {
            return;
        }

        _hasEnded = true;

        // Those that were blind before have had their level, but another rule can have changed the output since.
        GoBlind(_rules);
    }

    private void GoBlind(IEnumerable<RuleState> rules)
    {
        var blind = rules.ToList();
        if (blind.Count == 0)
        {
            return;
        }

        var owner = LastRaised();
        foreach (var state in blind)
        {
            state.IsBlind = true;
            state.IsPast = false;
            state.PendingRaise = state.PendingReturn = null;

            // The next value starts it again, as at the start of a run.
            state.HasValue = false;
        }

        var levels = blind.Select(state => state.Rule.LevelWhenBlind).OfType<bool>().ToList();
        if (LastRaised() is { } other)
        {
            // Another rule still sees its signal past the limit, and that is a fact. The output is for it.
            if (other != owner)
            {
                other.PendingRaise = new Switch(other.Rule.OutputLevel, ++_events);
            }
        }
        else if (levels.Count > 0)
        {
            _pendingBlind = levels.TrueForAll(level => level);
            foreach (var state in _rules)
            {
                state.PendingRaise = state.PendingReturn = null;
            }
        }
    }

    private Switch? Newest(Func<RuleState, Switch?> pending) =>
        _rules.Select(pending).Where(change => change is not null).MaxBy(change => change!.Value.Order);

    /// <summary>The rule that is past its limit and went there last, or null.</summary>
    private RuleState? LastRaised() => _rules.Where(state => state.IsPast).MaxBy(state => state.RaisedAs);

    /// <summary>A level that waits for <see cref="MinimumSwitchInterval"/>. The one with the highest order is the newest.</summary>
    private readonly record struct Switch(bool Level, long Order);

    private sealed class RuleState(OutputRule rule)
    {
        internal OutputRule Rule { get; } = rule;

        internal bool HasValue { get; set; }

        internal bool IsPast { get; set; }

        internal bool IsBlind { get; set; }

        internal long LastValueAt { get; set; }

        internal long RaisedAs { get; set; }

        /// <summary>What this rule still wants. It is the rule's own, so it goes when the rule is blind, and only then.</summary>
        internal Switch? PendingRaise { get; set; }

        /// <summary>Apart from <see cref="PendingRaise"/>, so a short pulse still reaches the output, and then ends.</summary>
        internal Switch? PendingReturn { get; set; }
    }
}
