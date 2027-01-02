using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Capabilities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>What <see cref="AdcCalibrationBackupOperations"/> needs of the device.</summary>
internal interface IAdcCalibrationBackupHost : IDeviceOperationHost
{
    /// <inheritdoc cref="DaqifiStreamingDevice.AskStreamOwnerAsync"/>
    Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The implementation of <see cref="IAdcCalibrationBackup"/>.
/// </summary>
/// <remarks>
/// <para>
/// The board has three sets of values: the factory bank and the user bank in its flash memory, and the live
/// values in RAM. The queries read only the live values, a load copies a bank to them, and a save copies them
/// to a bank. So to read a bank is to load it, and each operation here ends by putting the live values right.
/// </para>
/// <para>
/// A save writes the live value of <b>every</b> channel. That is why a save is sent only after each channel
/// was written, and why nothing here saves values that did not come from a backup.
/// </para>
/// </remarks>
internal sealed class AdcCalibrationBackupOperations
{
    /// <summary>
    /// The internal monitoring channels of all boards (firmware <c>AInConfig.h</c>), for firmware before
    /// v3.10.0, which does not list the channels it calibrates.
    /// </summary>
    private static readonly int[] MonitoringChannels = [248, 249, 250, 251, 252, 253, 254, 255];

    /// <summary>How many commands go out in one exchange. More could overrun the 512 bytes the board has for input.</summary>
    private const int CommandsPerExchange = 8;

    /// <summary>How often something is sent until the reply is complete.</summary>
    private const int Attempts = 3;

    private const int ErrorQueueDrainCap = 16;

    /// <summary>Time for the first line. A save answers only when the flash memory is written.</summary>
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The quiet time that ends the first attempt. Short, because there are many exchanges, and a reply that
    /// is cut off is noticed and asked for again.
    /// </summary>
    private static readonly TimeSpan QuickCompletionTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>The quiet time that ends the other attempts, as for the other confirmed commands.</summary>
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(1);

    private readonly IAdcCalibrationBackupHost _host;

    /// <summary>
    /// Whether the last exchange left the error queue empty, so that it need not be read first. Used only
    /// while the operation lock is held, and false at the start of each operation.
    /// </summary>
    private bool _errorQueueIsEmpty;

    internal AdcCalibrationBackupOperations(IAdcCalibrationBackupHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <inheritdoc cref="IAdcCalibrationBackup.ReadAdcCalibrationAsync"/>
    internal async Task<AdcCalibrationBackup> ReadAsync(CancellationToken cancellationToken)
    {
        _host.EnsureConnected(cancellationToken);
        AdcCalibrationBackup? backup = null;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                await EnsureNoStreamAsync(ct).ConfigureAwait(false);
                _errorQueueIsEmpty = false;
                var stored = await ReadStoredAsync(ct).ConfigureAwait(false);
                backup = new AdcCalibrationBackup
                {
                    SerialNumber = _host.Metadata.SerialNumber,
                    Factory = stored.Factory,
                    User = stored.User,
                    SelectedBank = stored.SelectedBank,
                };
            },
            cancellationToken).ConfigureAwait(false);
        return backup!.HasCalibration && string.IsNullOrWhiteSpace(backup.SerialNumber)
            ? throw new InvalidOperationException(
                "The device has not said its serial number, so its calibration could not be told from that of another device.")
            : backup;
    }

    /// <inheritdoc cref="IAdcCalibrationBackup.RestoreAdcCalibrationAsync"/>
    internal async Task<AdcCalibrationRestoreResult> RestoreAsync(AdcCalibrationBackup backup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backup);
        CheckBank(backup.Factory, nameof(backup));
        CheckBank(backup.User, nameof(backup));
        _host.EnsureConnected(cancellationToken);
        CheckDevice(backup);
        if (!backup.HasCalibration)
        {
            return new AdcCalibrationRestoreResult
            {
                Factory = AdcCalibrationRestoreOutcome.NotInBackup,
                User = AdcCalibrationRestoreOutcome.NotInBackup,
            };
        }

        AdcCalibrationRestoreResult? result = null;
        await _host.RunExclusiveAsync(
            async ct =>
            {
                await EnsureNoStreamAsync(ct).ConfigureAwait(false);
                _errorQueueIsEmpty = false;
                result = await RestoreMissingAsync(backup, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        return result!;
    }

    private async Task<AdcCalibrationRestoreResult> RestoreMissingAsync(AdcCalibrationBackup backup, CancellationToken cancellationToken)
    {
        var stored = await ReadStoredAsync(cancellationToken).ConfigureAwait(false);
        var factory = Decide(backup.Factory, stored.Factory);
        var user = Decide(backup.User, stored.User);

        // The erase resets the choice to the factory bank. It is changed only together with a user bank
        // that is the one of the backup.
        var selectUser = backup.SelectedBank == AdcCalibrationBank.User
            && stored.SelectedBank != AdcCalibrationBank.User
            && user is AdcCalibrationRestoreOutcome.Restored or AdcCalibrationRestoreOutcome.AlreadyPresent;
        if (factory != AdcCalibrationRestoreOutcome.Restored && user != AdcCalibrationRestoreOutcome.Restored && !selectUser)
        {
            return new AdcCalibrationRestoreResult { Factory = factory, User = user };
        }

        // All checks come before the first write, so that a backup is never restored in part.
        CheckDevice(backup);
        CheckChannels(factory, backup.Factory, stored.Channels, nameof(backup));
        CheckChannels(user, backup.User, stored.Channels, nameof(backup));
        try
        {
            if (user == AdcCalibrationRestoreOutcome.Restored)
            {
                await WriteBankAsync(AdcCalibrationBank.User, backup.User!, cancellationToken).ConfigureAwait(false);
            }

            if (factory == AdcCalibrationRestoreOutcome.Restored)
            {
                await WriteBankAsync(AdcCalibrationBank.Factory, backup.Factory!, cancellationToken).ConfigureAwait(false);
            }

            if (selectUser)
            {
                await ConfirmAsync([ScpiMessageProducer.UseAdcCalibration(AdcCalibrationBank.User)], cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await TrySetLiveAsync(stored.SelectedBank, stored.Live).ConfigureAwait(false);
            throw;
        }

        var selected = selectUser ? AdcCalibrationBank.User : stored.SelectedBank;
        var selectedValues = selected == AdcCalibrationBank.User
            ? stored.User ?? backup.User
            : stored.Factory ?? backup.Factory;
        if (selectedValues != null)
        {
            try
            {
                await ConfirmAsync([LoadCommand(selected)], cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await TrySetLiveAsync(selected, selectedValues).ConfigureAwait(false);
                throw;
            }
        }
        else
        {
            await WriteLiveAsync(stored.Live, cancellationToken).ConfigureAwait(false);
        }

        // The analog channels of this device object still have the values from before. The board's status has the new ones.
        _host.Send(ScpiMessageProducer.GetDeviceInfo);
        return new AdcCalibrationRestoreResult { Factory = factory, User = user };
    }

    private static AdcCalibrationRestoreOutcome Decide(
        IReadOnlyList<AdcChannelCalibration>? saved, IReadOnlyList<AdcChannelCalibration>? stored)
    {
        if (saved == null)
        {
            return AdcCalibrationRestoreOutcome.NotInBackup;
        }

        if (stored == null)
        {
            return AdcCalibrationRestoreOutcome.Restored;
        }

        return FirstDifference(saved, stored) == null
            ? AdcCalibrationRestoreOutcome.AlreadyPresent
            : AdcCalibrationRestoreOutcome.KeptOther;
    }

    /// <summary>Writes one bank, loads it again and compares.</summary>
    private async Task WriteBankAsync(
        AdcCalibrationBank bank,
        IReadOnlyList<AdcChannelCalibration> values,
        CancellationToken cancellationToken)
    {
        // The save takes the live value of every channel, and CheckChannels saw that the values are for all of them.
        await WriteLiveAsync(values, cancellationToken).ConfigureAwait(false);

        var save = bank == AdcCalibrationBank.User
            ? ScpiMessageProducer.SaveAdcCalibration
            : ScpiMessageProducer.SaveFactoryAdcCalibration;
        await ConfirmAsync([save], cancellationToken).ConfigureAwait(false);
        await ConfirmAsync([LoadCommand(bank)], cancellationToken).ConfigureAwait(false);

        var written = await ReadLiveAsync([.. values.Select(value => value.ChannelNumber)], cancellationToken).ConfigureAwait(false);
        if (FirstDifference(values, written) is { } channelNumber)
        {
            throw DeviceCommandFailedException.Contradicted(
                save.Data,
                "has another calibration than was written",
                $"{written.First(value => value.ChannelNumber == channelNumber)}");
        }
    }

    /// <summary>Reads both banks, and leaves the live values as they were.</summary>
    private async Task<Stored> ReadStoredAsync(CancellationToken cancellationToken)
    {
        var (channels, factorySlot) = await ReadChannelsAsync(cancellationToken).ConfigureAwait(false);
        var selected = await ReadSelectedBankAsync(cancellationToken).ConfigureAwait(false);
        var live = await ReadLiveAsync(channels, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<AdcChannelCalibration>? factory = null;
        IReadOnlyList<AdcChannelCalibration>? user;
        try
        {
            // Before v3.10.0 the board does not say what is in the slot, and only the load can tell.
            if (factorySlot is not (CapabilityFactoryCalibrationSlot.Blank or CapabilityFactoryCalibrationSlot.Invalid))
            {
                factory = await TryLoadAsync(
                    AdcCalibrationBank.Factory, live, factorySlot == CapabilityFactoryCalibrationSlot.Valid, cancellationToken).ConfigureAwait(false);
            }

            user = await TryLoadAsync(AdcCalibrationBank.User, live, isStored: false, cancellationToken).ConfigureAwait(false);

            if (factory != null || user != null)
            {
                var bank = selected == AdcCalibrationBank.User ? user : factory;
                await SetLiveAsync(bank == null ? null : selected, bank ?? user ?? factory!, live, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await TrySetLiveAsync(selected, live).ConfigureAwait(false);
            throw;
        }

        // Firmware before v3.9.0 stored 1 and 0 for each channel by itself. That is no calibration.
        if (factory?.All(value => value is { Slope: 1, Offset: 0 }) == true)
        {
            factory = null;
        }

        return new Stored(channels, selected, live, factory, user);
    }

    /// <summary>Loads a bank and reads it, or returns <c>null</c> when the board has nothing usable in it.</summary>
    /// <param name="bank">The bank.</param>
    /// <param name="live">The live values at the start.</param>
    /// <param name="isStored">Whether the board said that the bank has a calibration, so that a refusal is a failure.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private async Task<IReadOnlyList<AdcChannelCalibration>?> TryLoadAsync(
        AdcCalibrationBank bank, IReadOnlyList<AdcChannelCalibration> live, bool isStored, CancellationToken cancellationToken)
    {
        try
        {
            await ConfirmAsync([LoadCommand(bank)], cancellationToken).ConfigureAwait(false);
        }
        catch (DeviceCommandFailedException refusal) when (refusal.ErrorCode == ExecutionError && !isStored)
        {
            // The board checks the bank first, so a refused load has changed nothing. But firmware v3.9.0
            // refuses with the same code while another program streams, and then refuses this too.
            await ConfirmAsync(
                [ScpiMessageProducer.SetAdcCalibrationSlope(live[0].ChannelNumber, live[0].Slope)], cancellationToken).ConfigureAwait(false);
            return null;
        }

        return await ReadLiveAsync([.. live.Select(value => value.ChannelNumber)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Has the board use <paramref name="live"/> again.
    /// </summary>
    /// <param name="bank">The bank to load first, so that the board knows where its values are from; <c>null</c> when it is empty.</param>
    /// <param name="current">The values the board has once that is done.</param>
    /// <param name="live">The values it had at the start. They can differ from the bank, when a program changed them without a save.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private async Task SetLiveAsync(
        AdcCalibrationBank? bank,
        IReadOnlyList<AdcChannelCalibration> current,
        IReadOnlyList<AdcChannelCalibration> live,
        CancellationToken cancellationToken)
    {
        if (bank is { } selected)
        {
            await ConfirmAsync([LoadCommand(selected)], cancellationToken).ConfigureAwait(false);
        }

        await WriteLiveAsync([.. live.Except(current)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same after a failure, as far as the board still answers. The failure itself is what the caller gets.</summary>
    private async Task TrySetLiveAsync(AdcCalibrationBank selected, IReadOnlyList<AdcChannelCalibration> live)
    {
        if (!_host.IsConnected)
        {
            return;
        }

        try
        {
            // Not with the caller's token, which can be what ended the operation.
            try
            {
                await TryLoadAsync(selected, live, isStored: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (DeviceCommandFailedException refusal) when (refusal.ErrorCode != null)
            {
                // The load can be what failed before. The values below are the ones that count.
            }

            await WriteLiveAsync(live, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nothing was lost: a restart of the board loads the stored calibration.
        }
    }

    private async Task<(IReadOnlyList<int> Channels, CapabilityFactoryCalibrationSlot? FactorySlot)> ReadChannelsAsync(
        CancellationToken cancellationToken)
    {
        CapabilityCalibrationStatus? status = null;
        if (_host.Supports(DeviceFeature.CapabilityDocument))
        {
            // Asked again, because the document from the connect can be older than an update.
            for (var attempt = 1; ; attempt++)
            {
                var lines = await _host.ExecuteTextCommandAsync(
                    () => _host.Send(ScpiMessageProducer.GetCapabilitiesJson),
                    ResponseTimeout,
                    attempt == 1 ? QuickCompletionTimeout : CompletionTimeout,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (CapabilityDocumentParser.TryParseLines(lines, out var document))
                {
                    status = document.Identity?.Calibration;
                    break;
                }

                if (attempt >= Attempts)
                {
                    throw DeviceCommandFailedException.Unconfirmed(ScpiMessageProducer.GetCapabilitiesJson.Data, null);
                }
            }
        }

        if (status?.ChannelNumbers is { Count: > 0 } listed)
        {
            return (listed, status.FactorySlot);
        }

        List<int> channels = [.. _host.SnapshotChannels().OfType<IAnalogChannel>().Select(channel => channel.ChannelNumber).Order()];
        if (channels.Count == 0)
        {
            throw new InvalidOperationException(
                "The analog channels of the device are not known yet, so its calibration cannot be read. Wait for its first status.");
        }

        channels.AddRange(MonitoringChannels);
        return (channels, status?.FactorySlot);
    }

    private async Task<AdcCalibrationBank> ReadSelectedBankAsync(CancellationToken cancellationToken)
    {
        var answers = await AskAsync([ScpiMessageProducer.GetAdcCalibrationBank], cancellationToken).ConfigureAwait(false);

        // 2 is the mode for raw codes. It hides the choice, does not survive a restart, and only a choice of
        // a bank ends it, which would be a change that nobody asked for.
        return answers[0] switch
        {
            0 => AdcCalibrationBank.Factory,
            1 => AdcCalibrationBank.User,
            2 => throw new InvalidOperationException(
                "The device sends raw codes instead of volts, and so does not say which calibration it uses. "
                + "Choose a calibration with UseAdcCalibrationAsync, or restart the device."),
            _ => throw DeviceCommandFailedException.Unconfirmed(
                ScpiMessageProducer.GetAdcCalibrationBank.Data, answers[0].ToString(CultureInfo.InvariantCulture)),
        };
    }

    private async Task<IReadOnlyList<AdcChannelCalibration>> ReadLiveAsync(IReadOnlyList<int> channels, CancellationToken cancellationToken)
    {
        var answers = await AskAsync(
            [.. channels.SelectMany(channel => new[]
            {
                ScpiMessageProducer.GetAdcCalibrationSlope(channel),
                ScpiMessageProducer.GetAdcCalibrationOffset(channel),
            })],
            cancellationToken).ConfigureAwait(false);
        return [.. channels.Select((channel, index) => new AdcChannelCalibration
        {
            ChannelNumber = channel,
            Slope = answers[index * 2],
            Offset = answers[(index * 2) + 1],
        })];
    }

    private Task WriteLiveAsync(IReadOnlyList<AdcChannelCalibration> values, CancellationToken cancellationToken)
        => ConfirmAsync(
            [.. values.SelectMany(value => new[]
            {
                ScpiMessageProducer.SetAdcCalibrationSlope(value.ChannelNumber, value.Slope),
                ScpiMessageProducer.SetAdcCalibrationOffset(value.ChannelNumber, value.Offset),
            })],
            cancellationToken);

    /// <summary>Asks for one number per question.</summary>
    private async Task<IReadOnlyList<double>> AskAsync(IReadOnlyList<IOutboundMessage<string>> questions, CancellationToken cancellationToken)
    {
        var answers = new List<double>(questions.Count);
        foreach (var batch in questions.Chunk(CommandsPerExchange))
        {
            var numbers = new double[batch.Length];
            await ExchangeAsync(
                batch,
                replies => replies.Count == numbers.Length && replies.Select((reply, index) =>
                    double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[index]) && IsUsable(numbers[index])).All(isNumber => isNumber),
                cancellationToken).ConfigureAwait(false);
            answers.AddRange(numbers);
        }

        return answers;
    }

    /// <summary>Sends commands, and throws unless the board took each of them.</summary>
    private async Task ConfirmAsync(IReadOnlyList<IOutboundMessage<string>> commands, CancellationToken cancellationToken)
    {
        foreach (var batch in commands.Chunk(CommandsPerExchange))
        {
            await ExchangeAsync(batch, _ => true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends commands with a question for errors behind them, until the reply is complete: the answers, and
    /// "no error" as the last line. Each command here can be sent again without harm.
    /// </summary>
    /// <param name="commands">The commands.</param>
    /// <param name="areComplete">Whether these are all answers, one for each question. An answer can then not go to the wrong channel.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private async Task ExchangeAsync(
        IReadOnlyList<IOutboundMessage<string>> commands,
        Func<IReadOnlyList<string>, bool> areComplete,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            // An older entry in the queue would be taken for the verdict on these commands.
            if (!_errorQueueIsEmpty
                && !await _host.DrainErrorQueueToEmptyAsync(ErrorQueueDrainCap, cancellationToken).ConfigureAwait(false))
            {
                throw DeviceCommandFailedException.NotSent(
                    commands[0].Data,
                    new InvalidOperationException(
                        "The device did not answer when it was asked for older errors, so its answer could not have been told from an older one."));
            }

            _errorQueueIsEmpty = false;
            var lines = await _host.ExecuteTextCommandAsync(
                () =>
                {
                    foreach (var command in commands)
                    {
                        _host.Send(command);
                    }

                    _host.Send(ScpiMessageProducer.GetSystemError);
                },
                ResponseTimeout,
                attempt == 1 ? QuickCompletionTimeout : CompletionTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var replies = lines.Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
            var verdict = ErrorQueueVerdict.Read(replies);
            var hasVerdict = replies.Count > 0 && ScpiResponseClassifier.IsSystemErrorReplyLine(replies[^1]);
            if (hasVerdict && verdict is { Answered: true, IsRefusal: false })
            {
                _errorQueueIsEmpty = true;
                if (areComplete(replies[..^1]))
                {
                    return;
                }
            }

            // A refusal is an answer, so it is not asked for again.
            if (hasVerdict && verdict is { IsRefusal: true, ErrorCode: { } code })
            {
                throw new DeviceCommandFailedException(commands[0].Data, code, verdict.ErrorLine!);
            }

            if (attempt >= Attempts)
            {
                throw DeviceCommandFailedException.Unconfirmed(
                    commands[0].Data, lines.Count == 0 ? null : string.Join(" | ", lines));
            }
        }
    }

    /// <summary>
    /// Refuses while the device streams or records, for this connection or another. The device would refuse
    /// too, but only in the middle, and over a busy link its answers can be lost before it says why.
    /// </summary>
    private async Task EnsureNoStreamAsync(CancellationToken cancellationToken)
    {
        if (_host.IsAcquiringOnDevice)
        {
            throw new InvalidOperationException(
                "The calibration cannot be read or restored while the device streams or logs to the SD card. Stop first.");
        }

        switch (await _host.AskStreamOwnerAsync(cancellationToken).ConfigureAwait(false))
        {
            case DeviceStreamOwner.None:
                return;
            case DeviceStreamOwner.ThisConnection:
                throw new InvalidOperationException(
                    "The device still sends a stream to this connection, so its calibration cannot be read or restored. "
                    + "Stop the stream first.");
            case DeviceStreamOwner.OtherClient or DeviceStreamOwner.SdCard:
                throw DeviceInUseByOtherClientException.ForCalibration(ScpiMessageProducer.LoadAdcCalibration.Data);
            default:
                throw DeviceCommandFailedException.Unconfirmed(ScpiMessageProducer.GetStreamingState.Data, null);
        }
    }

    /// <summary>Two unknown serial numbers are not the same device.</summary>
    private void CheckDevice(AdcCalibrationBackup backup)
    {
        if (string.IsNullOrWhiteSpace(backup.SerialNumber))
        {
            throw new ArgumentException("The backup does not say which device it is from.", nameof(backup));
        }

        if (!string.Equals(backup.SerialNumber, _host.Metadata.SerialNumber, StringComparison.Ordinal))
        {
            throw new ArgumentException("The backup is from another device, and a calibration is true for one device only.", nameof(backup));
        }
    }

    /// <summary>
    /// A bank that will be written needs a value for each channel of the device, and for no other. A gap would
    /// be stored as "not calibrated", and the device would then count as calibrated.
    /// </summary>
    private static void CheckChannels(
        AdcCalibrationRestoreOutcome outcome, IReadOnlyList<AdcChannelCalibration>? values, IReadOnlyList<int> channels, string paramName)
    {
        if (outcome == AdcCalibrationRestoreOutcome.Restored
            && !channels.ToHashSet().SetEquals(values!.Select(value => value.ChannelNumber)))
        {
            throw new ArgumentException("A calibration in the backup is not for the same channels as the device has.", paramName);
        }
    }

    private static void CheckBank(IReadOnlyList<AdcChannelCalibration>? bank, string paramName)
    {
        if (bank == null)
        {
            return;
        }

        if (bank.Count == 0 || bank.Select(value => value.ChannelNumber).Distinct().Count() != bank.Count)
        {
            throw new ArgumentException("A calibration in the backup has no channels, or has a channel twice.", paramName);
        }

        if (bank.Any(value => value.ChannelNumber < 0 || !IsUsable(value.Slope) || !IsUsable(value.Offset)))
        {
            throw new ArgumentException("A calibration in the backup has a value that is not a usable number.", paramName);
        }
    }

    /// <summary>The board sends 9.9E37 for what is not a number, so the size is checked too.</summary>
    private static bool IsUsable(double value) => double.IsFinite(value) && Math.Abs(value) <= AnalogChannel.MaximumCalibrationMagnitude;

    /// <summary>
    /// The first channel of <paramref name="expected"/> whose values are not in <paramref name="actual"/>. Firmware
    /// before v3.9.0 prints 15 digits, so the last one can differ.
    /// </summary>
    private static int? FirstDifference(IReadOnlyList<AdcChannelCalibration> expected, IReadOnlyList<AdcChannelCalibration> actual)
    {
        var byChannel = actual.ToDictionary(value => value.ChannelNumber);
        return expected.FirstOrDefault(value =>
            !byChannel.TryGetValue(value.ChannelNumber, out var other)
            || !AreEqual(value.Slope, other.Slope)
            || !AreEqual(value.Offset, other.Offset))?.ChannelNumber;
    }

    private static bool AreEqual(double left, double right) => Math.Abs(left - right) <= 1e-12 * Math.Max(1, Math.Abs(left));

    private static IOutboundMessage<string> LoadCommand(AdcCalibrationBank bank)
        => bank == AdcCalibrationBank.User ? ScpiMessageProducer.LoadAdcCalibration : ScpiMessageProducer.LoadFactoryAdcCalibration;

    /// <summary>libscpi's <c>SCPI_ERROR_EXECUTION_ERROR</c>: what a load of an empty or damaged bank answers.</summary>
    private const int ExecutionError = -200;

    /// <summary>What a board has: the live values, and each bank with <c>null</c> when it is empty.</summary>
    private sealed record Stored(
        IReadOnlyList<int> Channels,
        AdcCalibrationBank SelectedBank,
        IReadOnlyList<AdcChannelCalibration> Live,
        IReadOnlyList<AdcChannelCalibration>? Factory,
        IReadOnlyList<AdcChannelCalibration>? User);
}
