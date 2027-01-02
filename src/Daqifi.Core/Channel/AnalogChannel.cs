namespace Daqifi.Core.Channel;

/// <summary>
/// Represents an analog input channel with scaling and calibration capabilities.
/// </summary>
/// <remarks>
/// Instance members are thread-safe. Mutable state is guarded by a private lock, except
/// <see cref="Scaling"/> which is published with <see cref="Volatile"/> because a
/// <see cref="ChannelScaling"/> instance is immutable.
/// </remarks>
public class AnalogChannel : IAnalogChannel, IScaledChannel, IChannelEnablementNotifier, Internal.IBoardNamedChannel
{
    /// <summary>
    /// Smallest <see cref="FullScaleCount"/> (maximum raw count) accepted as a physically plausible ADC
    /// resolution — 255, i.e. 2^8 - 1 for an 8-bit converter. <see cref="FullScaleCount"/> is stored as
    /// the maximum raw count (2^bits - 1), not the bit depth, so this is the max-count for 8 bits.
    /// </summary>
    public const uint MinimumFullScaleCount = 255;

    /// <summary>
    /// Largest <see cref="FullScaleCount"/> (maximum raw count) accepted as a physically plausible ADC
    /// resolution — 16,777,216, covering 24-bit converters whether reported as 2^24 or 2^24 - 1.
    /// </summary>
    public const uint MaximumFullScaleCount = 16_777_216;

    /// <summary>
    /// Largest absolute <see cref="PortRange"/>, in volts, accepted as physically reasonable. DAQiFi
    /// hardware tops out at ±10V differential ranges; 50 leaves generous headroom while still
    /// rejecting nonsensical values.
    /// </summary>
    public const double MaximumPortRangeVolts = 50.0;

    /// <summary>
    /// Largest absolute magnitude accepted for the multiplicative/offset calibration coefficients
    /// (<see cref="CalibrationSlope"/>, <see cref="CalibrationOffset"/>, <see cref="InternalScaleM"/>). Values
    /// beyond this indicate a corrupted coefficient rather than a real calibration.
    /// </summary>
    public const double MaximumCalibrationMagnitude = 1_000_000.0;

    private readonly Lock _lock = new();
    private IDataSample? _activeSample;
    private string _name;
    private string? _boardName;
    private bool _isEnabled;
    private Action? _enablementChanged;
    private double _minValue;
    private double _maxValue;
    private double _calibrationSlope;
    private double _calibrationOffset;
    private double _internalScaleM;
    private double _portRange;
    private uint _fullScaleCount;
    private bool _fullScaleCountIsAssumed;
    private ChannelScaling? _scaling;
    private ChannelScaling? _boardScaling;

    /// <summary>
    /// Gets the channel number/index.
    /// </summary>
    public int ChannelNumber { get; }

    /// <summary>
    /// Gets or sets the channel name.
    /// </summary>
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
            _name = Internal.ChannelNaming.AfterBoardName(_name, PhysicalName, _boardName, name);
            _boardName = name;
        }
    }

    /// <inheritdoc cref="IChannel.PhysicalName" />
    public string PhysicalName => Internal.ChannelNaming.PhysicalName(ChannelType.Analog, ChannelNumber);

    /// <inheritdoc />
    event Action? IChannelEnablementNotifier.EnablementChanged
    {
        add => Internal.ChannelEnablementNotification.AddHandler(_lock, ref _enablementChanged, value);
        remove => Internal.ChannelEnablementNotification.RemoveHandler(_lock, ref _enablementChanged, value);
    }

    /// <inheritdoc />
    void IChannelEnablementNotifier.SetEnabled(bool enabled) => IsEnabled = enabled;

    /// <summary>
    /// Gets whether the channel is enabled. Use <c>IStreamingDevice.EnableChannel</c> and its
    /// siblings to change it.
    /// </summary>
    public bool IsEnabled
    {
        get { lock (_lock) { return _isEnabled; } }
        internal set => Internal.ChannelEnablementNotification.SetAndNotify(_lock, value, ref _isEnabled, ref _enablementChanged);
    }

    /// <summary>
    /// Gets the channel type (always Analog for this class).
    /// </summary>
    public ChannelType Type => ChannelType.Analog;

    /// <summary>
    /// Gets the channel direction (always <see cref="ChannelDirection.Input"/> for this class).
    /// </summary>
    public ChannelDirection Direction => ChannelDirection.Input;

    /// <summary>
    /// Gets the most recent data sample received on this channel.
    /// </summary>
    public IDataSample? ActiveSample
    {
        get
        {
            lock (_lock)
            {
                return _activeSample;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The one piece of channel state read without taking <c>_lock</c>, and the reason is specific:
    /// a <see cref="ChannelScaling"/> is immutable and stands alone, so a reader either sees the
    /// whole old instance or the whole new one — there is no torn state to protect and no invariant
    /// shared with the calibration fields. That matters because the decode path reads this once per
    /// sample while decoding a stream frame, a path that otherwise takes no lock at all;
    /// <see cref="Volatile"/> keeps the publication safe without putting a lock back into the hot
    /// path.
    /// </remarks>
    public ChannelScaling? Scaling
    {
        get => Volatile.Read(ref _scaling);
        set => Volatile.Write(ref _scaling, value);
    }

    /// <summary>
    /// Takes the scaling the board states for this input, unless the current one was set by a caller.
    /// </summary>
    /// <param name="scaling">The board's scaling, or <c>null</c> when it states none.</param>
    /// <returns>Whether the input has a new scaling now.</returns>
    internal bool ApplyBoardScaling(ChannelScaling? scaling)
    {
        lock (_lock)
        {
            var current = Volatile.Read(ref _scaling);
            var isFree = current == null || ReferenceEquals(current, _boardScaling);
            if (!isFree || Equals(current, scaling))
            {
                return false;
            }

            _boardScaling = scaling;

            // Not a plain write: a caller sets its own scaling without the lock, and that one wins.
            return ReferenceEquals(Interlocked.CompareExchange(ref _scaling, scaling, current), current)
                && scaling != null;
        }
    }

    /// <summary>
    /// Gets or sets the minimum value for the channel range.
    /// </summary>
    public double MinimumValue
    {
        get { lock (_lock) { return _minValue; } }
        set
        {
            RequireFinite(value, nameof(MinimumValue));
            lock (_lock) { _minValue = value; }
        }
    }

    /// <summary>
    /// Gets or sets the maximum value for the channel range.
    /// </summary>
    public double MaximumValue
    {
        get { lock (_lock) { return _maxValue; } }
        set
        {
            RequireFinite(value, nameof(MaximumValue));
            lock (_lock) { _maxValue = value; }
        }
    }

    /// <summary>
    /// Gets whether the configured display range (<see cref="MinimumValue"/>..<see cref="MaximumValue"/>) is
    /// bipolar — i.e. spans negative voltages, as the ±1V/±5V/±10V differential ranges do — rather
    /// than unipolar (0V-and-up). Derived purely from <see cref="MinimumValue"/>, which a consumer sets
    /// when selecting a range; lets range-selection UI branch on polarity without hardcoding
    /// per-device assumptions.
    /// </summary>
    /// <remarks>
    /// Whether the device actually emits signed two's-complement raw counts and per-range calibration
    /// for a given bipolar range is firmware-dependent and tracked separately (daqifi-core#297); this
    /// property reflects the configured range only.
    /// </remarks>
    public bool IsBipolar
    {
        get { lock (_lock) { return _minValue < 0.0; } }
    }

    /// <summary>
    /// Gets the resolution of the ADC, expressed as the maximum raw count (e.g., 65535 for 16-bit,
    /// 262143 for 18-bit) — i.e. 2^bits - 1, not 2^bits. This value is a direct divisor in
    /// <see cref="GetScaledValue"/>.
    /// </summary>
    /// <remarks>
    /// Updated only via <see cref="UpdateScalingFromStatus"/>, which
    /// <see cref="Device.DaqifiDevice.PopulateChannelsFromStatus"/> uses to refresh this value in
    /// place on a status re-population without recreating the channel instance, keeping
    /// <see cref="IChannel"/> references stable for consumers.
    /// </remarks>
    public uint FullScaleCount
    {
        get { lock (_lock) { return _fullScaleCount; } }
    }

    /// <summary>
    /// Gets whether <see cref="FullScaleCount"/> is a fallback guess rather than a value the device
    /// actually reported.
    /// </summary>
    public bool FullScaleCountIsAssumed
    {
        get { lock (_lock) { return _fullScaleCountIsAssumed; } }
    }

    /// <summary>
    /// Gets or sets the calibration slope (M in the scaling formula).
    /// </summary>
    public double CalibrationSlope
    {
        get { lock (_lock) { return _calibrationSlope; } }
        set
        {
            ValidateScaleFactor(value, nameof(CalibrationSlope));
            lock (_lock) { _calibrationSlope = value; }
        }
    }

    /// <summary>
    /// Gets or sets the calibration offset (B in the scaling formula).
    /// </summary>
    public double CalibrationOffset
    {
        get { lock (_lock) { return _calibrationOffset; } }
        set
        {
            ValidateOffset(value, nameof(CalibrationOffset));
            lock (_lock) { _calibrationOffset = value; }
        }
    }

    /// <summary>
    /// Gets or sets the internal scale factor.
    /// </summary>
    public double InternalScaleM
    {
        get { lock (_lock) { return _internalScaleM; } }
        set
        {
            ValidateScaleFactor(value, nameof(InternalScaleM));
            lock (_lock) { _internalScaleM = value; }
        }
    }

    /// <summary>
    /// Gets or sets the port range (voltage range).
    /// </summary>
    public double PortRange
    {
        get { lock (_lock) { return _portRange; } }
        set
        {
            ValidatePortRange(value, nameof(PortRange));
            lock (_lock) { _portRange = value; }
        }
    }

    /// <summary>
    /// Event raised when a new sample is received on this channel.
    /// </summary>
    public event EventHandler<SampleReceivedEventArgs>? SampleReceived;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnalogChannel"/> class.
    /// </summary>
    /// <param name="channelNumber">The channel number/index.</param>
    /// <param name="fullScaleCount">The ADC resolution (e.g., 65535 for 16-bit).</param>
    /// <param name="fullScaleCountIsAssumed">
    /// Whether <paramref name="fullScaleCount"/> is a fallback guess rather than a device-reported value.
    /// </param>
    public AnalogChannel(int channelNumber, uint fullScaleCount = 65535, bool fullScaleCountIsAssumed = false)
    {
        if (channelNumber < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(channelNumber), channelNumber, "Channel number must be non-negative.");
        }

        ValidateFullScaleCount(fullScaleCount, nameof(fullScaleCount));

        ChannelNumber = channelNumber;
        _fullScaleCount = fullScaleCount;
        _fullScaleCountIsAssumed = fullScaleCountIsAssumed;
        _name = $"Analog Channel {channelNumber}";
        _isEnabled = false;
        _minValue = -10.0;
        _maxValue = 10.0;
        _calibrationSlope = 1.0;
        _calibrationOffset = 0.0;
        _internalScaleM = 1.0;
        _portRange = 1.0;
    }

    /// <summary>
    /// Atomically updates the resolution and calibration/scaling metadata under a single lock.
    /// </summary>
    /// <remarks>
    /// Used by <see cref="Device.DaqifiDevice.PopulateChannelsFromStatus"/> when refreshing a
    /// reused channel instance in place, so a concurrent reader (e.g. via
    /// <see cref="Device.DaqifiDevice.GetChannelsSnapshot"/> on another thread) can never observe
    /// a torn mix of old and new scaling values from <see cref="GetScaledValue"/>.
    /// </remarks>
    internal void UpdateScalingFromStatus(uint fullScaleCount, double calibrationOffset, double calibrationSlope, double internalScaleM, double portRange, bool fullScaleCountIsAssumed = false)
    {
        lock (_lock)
        {
            _fullScaleCount = fullScaleCount;
            _fullScaleCountIsAssumed = fullScaleCountIsAssumed;
            _calibrationOffset = calibrationOffset;
            _calibrationSlope = calibrationSlope;
            _internalScaleM = internalScaleM;
            _portRange = portRange;
        }
    }

    /// <summary>
    /// Converts a raw ADC value to a scaled value using the calibration parameters.
    /// Formula: ScaledValue = RawValue / FullScaleCount * PortRange * CalibrationSlope * InternalScaleM + CalibrationOffset
    /// </summary>
    /// <remarks>
    /// <see cref="CalibrationOffset"/> is an offset in volts and is added after <see cref="InternalScaleM"/>
    /// is applied — it is not scaled by it. This matches the firmware's own on-device conversion, so a
    /// value scaled here agrees with what the device reports for <c>MEASure:VOLTage:DC?</c>.
    /// </remarks>
    /// <param name="rawValue">The raw ADC value from the device.</param>
    /// <returns>The scaled value.</returns>
    public double GetScaledValue(int rawValue)
    {
        lock (_lock)
        {
            return AnalogScaling.Scale(rawValue, _fullScaleCount, _portRange, _calibrationSlope, _internalScaleM, _calibrationOffset);
        }
    }

    /// <summary>
    /// Sets the active sample for this channel to a fully-formed sample and triggers the
    /// SampleReceived event.
    /// </summary>
    /// <param name="sample">The sample to set as active.</param>
    /// <returns>The first exception a subscriber threw, or <see langword="null"/>. None escapes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sample"/> is <see langword="null"/>.</exception>
    internal Exception? SetActiveSample(IDataSample sample)
    {
        Internal.ActiveSampleAssignment.StoreUnderLock(_lock, sample, ref _activeSample);
        return SampleReceived is { } handler ? Internal.SampleReceivedEvent.Raise(handler, this, sample) : null;
    }

    /// <summary>
    /// Returns a string representation of the channel.
    /// </summary>
    /// <returns>The channel name.</returns>
    public override string ToString()
    {
        return Name;
    }

    /// <summary>
    /// Validates that <paramref name="fullScaleCount"/> is a physically plausible ADC max-count, in
    /// <see cref="MinimumFullScaleCount"/>..<see cref="MaximumFullScaleCount"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="fullScaleCount"/> is outside the valid range.</exception>
    internal static void ValidateFullScaleCount(uint fullScaleCount, string paramName)
    {
        if (fullScaleCount is < MinimumFullScaleCount or > MaximumFullScaleCount)
        {
            throw new ArgumentOutOfRangeException(
                paramName, fullScaleCount,
                $"Resolution must be a plausible ADC max-count between {MinimumFullScaleCount} and {MaximumFullScaleCount}.");
        }
    }

    /// <summary>
    /// Validates that <paramref name="value"/> is a physically reasonable port (voltage) range:
    /// finite, positive, and no larger than <see cref="MaximumPortRangeVolts"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="value"/> is not a valid range.</exception>
    internal static void ValidatePortRange(double value, string paramName)
    {
        if (!double.IsFinite(value) || value <= 0.0 || value > MaximumPortRangeVolts)
        {
            throw new ArgumentOutOfRangeException(
                paramName, value,
                $"Port range must be a finite value in (0, {MaximumPortRangeVolts}] volts.");
        }
    }

    /// <summary>
    /// Validates a multiplicative scale factor (<see cref="CalibrationSlope"/>/<see cref="InternalScaleM"/>):
    /// finite, non-zero, and within ±<see cref="MaximumCalibrationMagnitude"/>. Negative factors are allowed
    /// (they invert the signal); zero is not (it discards the measurement entirely).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="value"/> is not a valid scale factor.</exception>
    internal static void ValidateScaleFactor(double value, string paramName)
    {
        if (!double.IsFinite(value) || value == 0.0 || Math.Abs(value) > MaximumCalibrationMagnitude)
        {
            throw new ArgumentOutOfRangeException(
                paramName, value,
                $"Scale factor must be a finite, non-zero value within ±{MaximumCalibrationMagnitude}.");
        }
    }

    /// <summary>
    /// Validates a calibration offset (<see cref="CalibrationOffset"/>): finite and within
    /// ±<see cref="MaximumCalibrationMagnitude"/>. Zero is a valid offset.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="value"/> is not a valid offset.</exception>
    internal static void ValidateOffset(double value, string paramName)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > MaximumCalibrationMagnitude)
        {
            throw new ArgumentOutOfRangeException(
                paramName, value,
                $"Calibration offset must be a finite value within ±{MaximumCalibrationMagnitude}.");
        }
    }

    /// <summary>
    /// Validates that <paramref name="value"/> is finite (rejects NaN/Infinity).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="value"/> is not finite.</exception>
    internal static void RequireFinite(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be a finite number.");
        }
    }
}
