using Daqifi.Core.Communication.Producers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>The implementation of <see cref="DaqifiStreamingDevice.GetHighDigitalChannelsAsync"/>.</summary>
internal static class DigitalLevelReader
{
    internal static async Task<IReadOnlySet<int>> ReadAsync(IDeviceOperationHost host, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var question = ScpiMessageProducer.GetDioPortStates;
        IReadOnlyList<string> lines = [];
        await host.RunExclusiveAsync(
            async ct =>
            {
                host.EnsureConnected(ct);
                if (host.IsAcquiringOnDevice)
                {
                    // A text question takes the link away from the samples that arrive.
                    throw new InvalidOperationException(
                        "The levels of the digital terminals cannot be read while the device streams or logs to the SD card. Stop first, then read them.");
                }

                lines = await host.ExecuteTextCommandAsync(() => host.Send(question), cancellationToken: ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        // Signed, because the firmware writes its mask as an int32.
        foreach (var line in lines)
        {
            if (int.TryParse(line.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var mask))
            {
                return Enumerable.Range(0, 32).Where(bit => (mask & (1 << bit)) != 0).ToHashSet();
            }
        }

        throw new DeviceCommandFailedException(question.Data.Trim(), string.Join("\n", lines));
    }
}
