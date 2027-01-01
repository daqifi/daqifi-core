namespace Daqifi.Core.Device;

/// <summary>
/// Represents the result of processing a device timestamp.
/// Contains the calculated system timestamp and metadata about the processing.
/// </summary>
public sealed class TimestampResult
{
    /// <summary>
    /// Gets the calculated system timestamp based on the device timestamp
    /// and the elapsed time since the last message.
    /// </summary>
    public DateTime Timestamp { get; }

    /// <summary>
    /// Gets a value indicating whether a uint32 rollover was detected.
    /// Rollover occurs when the device timestamp counter wraps from uint.MaxValue back to 0.
    /// </summary>
    public bool WasRollover { get; }

    /// <summary>
    /// Gets the number of clock cycles between this message and the previous message.
    /// This value accounts for rollover if one was detected.
    /// </summary>
    public uint ClockCyclesBetweenMessages { get; }

    /// <summary>
    /// Gets the calculated time in seconds between this message and the previous message.
    /// This is <see cref="ClockCyclesBetweenMessages"/> multiplied by the tick period.
    /// </summary>
    /// <remarks>
    /// The counter does not show whole periods of a longer pause. <see cref="Timestamp"/> gets them some seconds after the
    /// pause, at a frame that itself follows the one before it at the usual distance. This value stays that distance.
    /// </remarks>
    public double SecondsBetweenMessages { get; }

    /// <summary>
    /// Gets a value indicating whether this is the first message for this device
    /// in the current session. When true, the timestamp is the current system time.
    /// </summary>
    public bool IsFirstMessage { get; }

    /// <summary>
    /// Gets a value indicating whether this result was calculated with the processor-wide
    /// fallback tick period because the device had no frequency configured via
    /// <see cref="ITimestampProcessor.SetTimestampFrequency"/>. Makes the otherwise-silent
    /// fallback observable: a device whose real clock differs from the fallback produces
    /// timestamps that are wrong by a constant factor with no error, log, or warning.
    /// </summary>
    public bool UsedFallbackTickPeriod { get; }

    /// <summary>
    /// Whether the frame follows a pause for which whole counter periods can be missing. True up to the frame at which
    /// that is decided.
    /// </summary>
    internal bool IsAfterLongPause { get; init; }

    /// <summary>
    /// Whether the step to this frame can be the pause of <see cref="IsAfterLongPause"/>, or a part of it. False for frames
    /// that are lost while the delivery is live again.
    /// </summary>
    internal bool CanBeTheLongPause { get; init; }

    /// <summary>
    /// The whole counter periods, in seconds, that <see cref="Timestamp"/> got at this frame for a pause before it.
    /// </summary>
    internal double CorrectionSeconds { get; init; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TimestampResult"/> class.
    /// </summary>
    /// <param name="timestamp">The calculated system timestamp.</param>
    /// <param name="wasRollover">Whether a rollover was detected.</param>
    /// <param name="clockCyclesBetweenMessages">The number of clock cycles between messages.</param>
    /// <param name="secondsBetweenMessages">The time in seconds between messages.</param>
    /// <param name="isFirstMessage">Whether this is the first message in the session.</param>
    /// <param name="usedFallbackTickPeriod">
    /// Whether the fallback tick period was used because the device had no configured frequency.
    /// </param>
    public TimestampResult(
        DateTime timestamp,
        bool wasRollover,
        uint clockCyclesBetweenMessages,
        double secondsBetweenMessages,
        bool isFirstMessage,
        bool usedFallbackTickPeriod = false)
    {
        Timestamp = timestamp;
        WasRollover = wasRollover;
        ClockCyclesBetweenMessages = clockCyclesBetweenMessages;
        SecondsBetweenMessages = secondsBetweenMessages;
        IsFirstMessage = isFirstMessage;
        UsedFallbackTickPeriod = usedFallbackTickPeriod;
    }

    /// <summary>
    /// Creates a result for the first message in a session.
    /// </summary>
    /// <param name="timestamp">The current system timestamp.</param>
    /// <param name="usedFallbackTickPeriod">
    /// Whether the fallback tick period was used because the device had no configured frequency.
    /// </param>
    /// <returns>A new <see cref="TimestampResult"/> for the first message.</returns>
    internal static TimestampResult CreateFirstMessage(
        DateTime timestamp,
        bool usedFallbackTickPeriod = false)
    {
        return new TimestampResult(
            timestamp: timestamp,
            wasRollover: false,
            clockCyclesBetweenMessages: 0,
            secondsBetweenMessages: 0,
            isFirstMessage: true,
            usedFallbackTickPeriod: usedFallbackTickPeriod);
    }
}
