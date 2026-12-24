namespace Daqifi.Core.Channel;

/// <summary>
/// Represents a single data sample from a channel with timestamp and value.
/// </summary>
public class DataSample : IDataSample
{
    /// <summary>
    /// Gets the timestamp when the sample was taken.
    /// </summary>
    public DateTime Timestamp { get; init; }

    /// <summary>
    /// Gets the value of the sample.
    /// </summary>
    public double Value { get; init; }

    /// <summary>
    /// Gets the raw device value this sample was decoded from — the raw ADC count for a streamed
    /// analog sample, or the 0/1 bit for a digital one. <c>null</c> when the sample was not
    /// produced by the decode pipeline, or when its frame carried an already-scaled value instead
    /// of a count, which no supported firmware sends.
    /// </summary>
    public int? RawValue { get; init; }

    /// <summary>
    /// Gets the raw device timestamp (clock ticks) of the stream frame this sample was decoded
    /// from, or <c>null</c> when the sample was not produced from a stream frame.
    /// </summary>
    public uint? DeviceTimestamp { get; init; }

    /// <summary>
    /// The local time that <see cref="Timestamp"/> was reconstructed from: the first frame of its
    /// stream session. Its UTC offset is the one of every timestamp of that session. The default
    /// value when the sample was not decoded from a stream frame.
    /// </summary>
    internal DateTime SessionStart { get; init; }

    /// <summary>
    /// Gets the engineering-unit conversion that was in force on the channel when this sample was
    /// decoded, or <c>null</c> when the channel had none.
    /// </summary>
    public ChannelScaling? Scaling { get; init; }

    /// <summary>
    /// Gets <see cref="Value"/> converted into engineering units by <see cref="Scaling"/>, or
    /// <see cref="Value"/> itself when there is no scaling.
    /// </summary>
    public double ScaledValue => Scaling is { } scaling ? scaling.Apply(Value) : Value;

    /// <summary>
    /// Gets the unit <see cref="ScaledValue"/> is expressed in, or <c>null</c> when no unit is known.
    /// </summary>
    public string? Unit => Scaling?.Unit;

    /// <summary>
    /// Initializes a new instance of the <see cref="DataSample"/> class.
    /// </summary>
    public DataSample()
    {
        Timestamp = DateTime.UtcNow;
        Value = 0.0;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DataSample"/> class with specified values.
    /// </summary>
    /// <param name="timestamp">The timestamp when the sample was taken.</param>
    /// <param name="value">The value of the sample.</param>
    public DataSample(DateTime timestamp, double value)
    {
        Timestamp = timestamp;
        Value = value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DataSample"/> class with decode metadata.
    /// </summary>
    /// <param name="timestamp">The host timestamp when the sample was taken.</param>
    /// <param name="value">The scaled value of the sample.</param>
    /// <param name="rawValue">The raw device value the sample was decoded from, or <c>null</c> if none.</param>
    /// <param name="deviceTimestamp">The raw device timestamp (clock ticks) of the source stream frame, or <c>null</c> if none.</param>
    public DataSample(DateTime timestamp, double value, int? rawValue, uint? deviceTimestamp)
    {
        Timestamp = timestamp;
        Value = value;
        RawValue = rawValue;
        DeviceTimestamp = deviceTimestamp;
    }

    /// <summary>
    /// Returns a string representation of the data sample.
    /// </summary>
    /// <returns>A string containing the timestamp and value.</returns>
    public override string ToString()
    {
        return $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff} - {Value}";
    }
}
