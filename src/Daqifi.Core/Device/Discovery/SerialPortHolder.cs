namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// A process that has a serial port open.
/// </summary>
public readonly record struct SerialPortHolder
{
    /// <summary>
    /// Gets the operating-system process ID.
    /// </summary>
    public required int ProcessId { get; init; }

    /// <summary>
    /// Gets the process name as the operating system reports it, for example <c>cat</c> or
    /// <c>screen</c>. Empty when the name could not be read.
    /// </summary>
    public required string ProcessName { get; init; }
}
