namespace Daqifi.Core.Firmware;

/// <summary>
/// Represents a firmware update failure with the state/operation context.
/// </summary>
public class FirmwareUpdateException : Exception
{
    /// <summary>
    /// Initializes a new firmware update exception.
    /// </summary>
    /// <param name="failedState">The state where the failure occurred.</param>
    /// <param name="operation">The operation that was attempted.</param>
    /// <param name="message">The failure message.</param>
    /// <param name="recoveryGuidance">Optional user-facing recovery guidance.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public FirmwareUpdateException(
        FirmwareUpdateState failedState,
        string operation,
        string message,
        string? recoveryGuidance = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailedState = failedState;
        Operation = operation ?? string.Empty;
        RecoveryGuidance = recoveryGuidance;
    }

    /// <summary>
    /// Gets the state where the failure occurred.
    /// </summary>
    public FirmwareUpdateState FailedState { get; }

    /// <summary>
    /// Gets the operation that was attempted when the failure occurred.
    /// </summary>
    public string Operation { get; }

    /// <summary>
    /// Gets optional guidance that can help recover from this failure.
    /// </summary>
    public string? RecoveryGuidance { get; }

    /// <summary>
    /// Gets the condition the failure left the PIC32 application flash in, so a caller can tell a
    /// device that is safe to retry from one that may be half-flashed without comparing message
    /// text. Set by <see cref="FirmwareUpdateService"/> on every exception it throws;
    /// <see langword="null"/> on an exception constructed elsewhere without it.
    /// </summary>
    public Pic32FlashCondition? FlashCondition { get; init; }

    /// <summary>
    /// Gets whether the new firmware is on the board in spite of this failure: it was written and
    /// verified, and only the board's return to normal operation is not confirmed. A power cycle
    /// and a new connection usually finish such an update, and there is nothing to flash again.
    /// </summary>
    /// <remarks>
    /// The answer for both images, the PIC32 application and the WiFi module, so a caller does not
    /// have to know which <see cref="FailedState"/> of each update comes after the verification.
    /// <see langword="false"/> does not mean that the board has no working firmware: see
    /// <see cref="FlashCondition"/>.
    /// </remarks>
    public bool FirmwareInstalled =>
        FlashCondition == Pic32FlashCondition.ProgrammedNotConfirmed
        || FailedState == FirmwareUpdateState.ReconnectingAfterFlash;
}
