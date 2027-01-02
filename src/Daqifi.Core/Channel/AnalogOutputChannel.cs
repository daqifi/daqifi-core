using Daqifi.Core.Internal;

namespace Daqifi.Core.Channel;

/// <summary>
/// An analog-output (DAC) channel on a DAQiFi device. Populated from the device's capability
/// document, which is the only place the firmware describes its DAC channels — the protobuf status
/// message declares the fields but never fills them in.
/// </summary>
/// <remarks>
/// A write has two steps: staging a voltage records it here without changing the pin, and a latch
/// sends every staged voltage to the device. This class models both, so
/// <see cref="OutputVoltage"/> only ever reports a voltage the hardware is actually driving and
/// <see cref="PendingVoltage"/> reports one that is waiting.
/// <para>
/// Instance members are thread-safe: bookkeeping is serialized on a private lock.
/// </para>
/// </remarks>
public sealed class AnalogOutputChannel : IAnalogOutputChannel, Internal.IBoardNamedChannel
{
    /// <summary>
    /// The DAC resolution assumed when the device states none: 12 bits, the DAC7718 fitted to NQ3.
    /// </summary>
    public const int DefaultResolutionBits = 12;

    /// <summary>The lowest voltage assumed when the device states no range.</summary>
    public const double DefaultMinimumVoltage = 0.0;

    /// <summary>
    /// The highest voltage assumed when the device states no range — 10 V, the DAC7718's hardware
    /// full scale on NQ3.
    /// </summary>
    public const double DefaultMaximumVoltage = 10.0;

    /// <summary>Smallest resolution accepted as physically plausible, in bits.</summary>
    public const int MinimumResolutionBits = 1;

    /// <summary>Largest resolution accepted as physically plausible, in bits.</summary>
    public const int MaximumResolutionBits = 32;

    /// <summary>
    /// Largest absolute voltage accepted as a range endpoint. DAQiFi analog output tops out at
    /// 10 V; 50 leaves headroom for future hardware while still rejecting a corrupt value.
    /// </summary>
    public const double MaximumRangeMagnitudeVolts = 50.0;

    private readonly Lock _lock = new();
    private IDataSample? _activeSample;
    private string _name;
    private string? _boardName;
    private int _resolutionBits;
    private double _minimumVoltage;
    private double _maximumVoltage;
    private bool _rangeIsAssumed;
    private StagedVoltage? _staged;

    /// <inheritdoc />
    public int ChannelNumber { get; }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">The assigned value is <see langword="null"/>.</exception>
    public string Name
    {
        get { lock (_lock) { return _name; } }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_lock) { _name = value; }
        }
    }

    /// <inheritdoc />
    void Internal.IBoardNamedChannel.ApplyBoardName(string? name)
    {
        lock (_lock)
        {
            _name = Internal.ChannelNaming.AfterBoardName(_name, DefaultName, _boardName, name);
            _boardName = name;
        }
    }

    private string DefaultName => $"Analog Output {ChannelNumber}";

    /// <inheritdoc cref="IChannel.PhysicalName" />
    public string PhysicalName => Internal.ChannelNaming.PhysicalName(ChannelType.AnalogOutput, ChannelNumber);

    /// <summary>
    /// Gets whether the channel is enabled for acquisition. Always <c>false</c>: an analog output
    /// is driven by writing a voltage to it, and is never acquired.
    /// </summary>
    public bool IsEnabled => false;

    /// <summary>Gets the channel type (always <see cref="ChannelType.AnalogOutput"/>).</summary>
    public ChannelType Type => ChannelType.AnalogOutput;

    /// <summary>
    /// Gets the channel direction (always <see cref="ChannelDirection.Output"/> for this class).
    /// </summary>
    public ChannelDirection Direction => ChannelDirection.Output;

    /// <inheritdoc />
    public IDataSample? ActiveSample
    {
        get { lock (_lock) { return _activeSample; } }
    }

    /// <inheritdoc />
    public int ResolutionBits
    {
        get { lock (_lock) { return _resolutionBits; } }
    }

    /// <inheritdoc />
    public double MinimumVoltage
    {
        get { lock (_lock) { return _minimumVoltage; } }
    }

    /// <inheritdoc />
    public double MaximumVoltage
    {
        get { lock (_lock) { return _maximumVoltage; } }
    }

    /// <inheritdoc />
    public bool RangeIsAssumed
    {
        get { lock (_lock) { return _rangeIsAssumed; } }
    }

    /// <inheritdoc />
    public double? OutputVoltage
    {
        get { lock (_lock) { return _activeSample?.Value; } }
    }

    /// <inheritdoc />
    public double? PendingVoltage
    {
        get { lock (_lock) { return _staged?.Voltage; } }
    }

    /// <inheritdoc />
    public event EventHandler<SampleReceivedEventArgs>? SampleReceived;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnalogOutputChannel"/> class.
    /// </summary>
    /// <param name="channelNumber">The device-facing channel number.</param>
    /// <param name="resolutionBits">The DAC resolution in bits.</param>
    /// <param name="minimumVoltage">The lowest voltage the channel accepts.</param>
    /// <param name="maximumVoltage">The highest voltage the channel accepts.</param>
    /// <param name="rangeIsAssumed">
    /// Whether the range is a Core fallback rather than a device-stated one.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The channel number is negative, the resolution is outside
    /// [<see cref="MinimumResolutionBits"/>, <see cref="MaximumResolutionBits"/>], or a range endpoint is
    /// non-finite or beyond <see cref="MaximumRangeMagnitudeVolts"/>.
    /// </exception>
    /// <exception cref="ArgumentException">The range is empty or inverted.</exception>
    public AnalogOutputChannel(
        int channelNumber,
        int resolutionBits = DefaultResolutionBits,
        double minimumVoltage = DefaultMinimumVoltage,
        double maximumVoltage = DefaultMaximumVoltage,
        bool rangeIsAssumed = false)
    {
        if (channelNumber < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(channelNumber), channelNumber, "Channel number must be non-negative.");
        }

        ValidateResolutionBits(resolutionBits, nameof(resolutionBits));
        ValidateRangeEndpoint(minimumVoltage, nameof(minimumVoltage));
        ValidateRangeEndpoint(maximumVoltage, nameof(maximumVoltage));

        if (minimumVoltage >= maximumVoltage)
        {
            throw new ArgumentException(
                $"The output range is empty: minimum ({minimumVoltage}) must be below maximum ({maximumVoltage}).",
                nameof(minimumVoltage));
        }

        ChannelNumber = channelNumber;
        _resolutionBits = resolutionBits;
        _minimumVoltage = minimumVoltage;
        _maximumVoltage = maximumVoltage;
        _rangeIsAssumed = rangeIsAssumed;
        _name = DefaultName;
    }

    /// <inheritdoc />
    public bool IsInRange(double voltage)
    {
        if (!double.IsFinite(voltage))
        {
            return false;
        }

        lock (_lock)
        {
            return voltage >= _minimumVoltage && voltage <= _maximumVoltage;
        }
    }

    /// <summary>
    /// Atomically refreshes the resolution and range from a newly-read capability document, so a
    /// consumer holding this instance keeps it across a re-read rather than losing its identity.
    /// </summary>
    internal void UpdateFromCapabilities(
        int resolutionBits, double minimumVoltage, double maximumVoltage, bool rangeIsAssumed)
    {
        lock (_lock)
        {
            _resolutionBits = resolutionBits;
            _minimumVoltage = minimumVoltage;
            _maximumVoltage = maximumVoltage;
            _rangeIsAssumed = rangeIsAssumed;
        }
    }

    /// <summary>
    /// Records a voltage as staged but not yet driven on the pin. The device is not told: it would
    /// drive the pin at once.
    /// </summary>
    internal void Stage(double voltage)
    {
        lock (_lock)
        {
            _staged = new StagedVoltage(voltage);
        }
    }

    /// <summary>Forgets the staged voltage, if there is one.</summary>
    internal void Unstage()
    {
        lock (_lock)
        {
            _staged = null;
        }
    }

    /// <summary>
    /// Takes the staged voltage for an operation that sends or replaces it, so that no other one
    /// sends it too. It stays in <see cref="PendingVoltage"/> until <see cref="Latch"/>, because the
    /// operation can be held back.
    /// </summary>
    /// <param name="operation">What takes it.</param>
    /// <param name="replaces">
    /// Whether the operation writes another voltage in its place. It then takes the staged voltage
    /// from an earlier operation too, which must not give it back after that.
    /// </param>
    /// <returns><c>null</c> when nothing is staged that the operation can take.</returns>
    internal StagedVoltage? TakeStaged(object operation, bool replaces)
    {
        lock (_lock)
        {
            if (_staged is null || (_staged.TakenBy is not null && !replaces))
            {
                return null;
            }

            _staged.TakenBy = operation;
            return _staged;
        }
    }

    /// <summary>
    /// Gives back a staged voltage that <paramref name="operation"/> took and did not latch, for the
    /// next latch to send. Does nothing if another operation has taken it since, or if another
    /// voltage has been staged since.
    /// </summary>
    internal void GiveBack(StagedVoltage staged, object operation)
    {
        lock (_lock)
        {
            if (ReferenceEquals(staged.TakenBy, operation))
            {
                staged.TakenBy = null;
            }
        }
    }

    /// <summary>
    /// Records a voltage that was sent to the device and latched as the driven value. Returns what
    /// the caller has to pass to <see cref="RaiseSampleReceived"/>.
    /// </summary>
    /// <param name="voltage">The voltage that was sent.</param>
    /// <param name="staged">
    /// What <see cref="TakeStaged"/> gave for it. It is no longer pending; a voltage staged since then
    /// still is, also when it is the same one.
    /// </param>
    /// <param name="timestamp">When it was latched.</param>
    /// <remarks>
    /// Raising is left to the caller because one latch changes every staged output, and the
    /// subscribers must not run until all of them have been updated (#1314).
    /// </remarks>
    internal SampleReceivedEventArgs Latch(double voltage, StagedVoltage? staged, DateTime timestamp)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_staged, staged))
            {
                _staged = null;
            }
        }

        return SetActiveSample(new DataSample(timestamp, voltage));
    }

    /// <summary>
    /// Records a voltage as the value now driven on this channel, bypassing the staging step.
    /// Used by the device readback, which reports what the hardware currently holds. Returns what
    /// the caller has to pass to <see cref="RaiseSampleReceived"/>.
    /// </summary>
    internal SampleReceivedEventArgs SetOutputVoltage(double voltage, DateTime timestamp)
        => SetActiveSample(new DataSample(timestamp, voltage));

    /// <summary>
    /// Reports a recorded voltage through <see cref="SampleReceived"/>, so a consumer sees the change
    /// the same way it sees an input sample. A subscriber that throws is traced and the others still
    /// run: the voltage is on the pin either way, so the command that put it there has not failed.
    /// </summary>
    internal void RaiseSampleReceived(SampleReceivedEventArgs args)
        => EventRaiser.Raise(
            SampleReceived,
            this,
            args,
            nameof(SampleReceived),
            static (channel, eventName, error) =>
                DiagnosticGuard.SafeTrace(() => $"[{channel.Name}] {eventName} subscriber threw: {error}"));

    /// <summary>
    /// Sets the value driven on this channel. This is a record of what the host commanded, not a
    /// hardware measurement; the device has no DAC readback path.
    /// </summary>
    /// <param name="sample">The sample to record.</param>
    /// <exception cref="ArgumentNullException"><paramref name="sample"/> is <see langword="null"/>.</exception>
    private SampleReceivedEventArgs SetActiveSample(IDataSample sample)
    {
        Internal.ActiveSampleAssignment.StoreUnderLock(_lock, sample, ref _activeSample);
        return new SampleReceivedEventArgs(this, sample);
    }

    /// <summary>Returns the channel name.</summary>
    public override string ToString() => Name;

    /// <summary>One staging of a voltage. Two stagings of the same voltage are two of these.</summary>
    internal sealed class StagedVoltage(double voltage)
    {
        /// <summary>Gets the voltage.</summary>
        internal double Voltage { get; } = voltage;

        /// <summary>
        /// Gets or sets the operation that sends or replaces it, or <c>null</c> when none does yet.
        /// Guarded by the lock of the channel.
        /// </summary>
        internal object? TakenBy { get; set; }
    }

    private static void ValidateResolutionBits(int resolutionBits, string parameterName)
    {
        if (resolutionBits is < MinimumResolutionBits or > MaximumResolutionBits)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                resolutionBits,
                $"DAC resolution must be between {MinimumResolutionBits} and {MaximumResolutionBits} bits.");
        }
    }

    private static void ValidateRangeEndpoint(double volts, string parameterName)
    {
        if (!double.IsFinite(volts) || Math.Abs(volts) > MaximumRangeMagnitudeVolts)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                volts,
                $"An output range endpoint must be finite and within +/-{MaximumRangeMagnitudeVolts} V.");
        }
    }
}
