using System.Text.RegularExpressions;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Build;

/// <summary>
/// The device is built on the links and channels, not the other way round. A transport, a parser or
/// a channel that reaches up into the device cannot be read, tested or changed without it.
/// </summary>
public partial class LayeringTests
{
    /// <summary>
    /// Files that name a type of a higher layer because their public signature does. Moving the type
    /// would break callers, so they stay until a major version. Don't add to this list.
    /// </summary>
    private static readonly string[] FixedByThePublicApi =
    [
        "Communication/Producers/ScpiMessageProducer.cs", // DeviceLogLevel, WifiMode, WifiSecurityType
    ];

    [Fact]
    public void LowerLayers_DoNotUseHigherOnes()
    {
        var library = Path.Combine(RepositoryRoot.FullPath, "src", "Daqifi.Core");
        var files = new[] { "Communication", "Channel", "Internal" }
            .SelectMany(layer => Directory.EnumerateFiles(
                Path.Combine(library, layer), "*.cs", SearchOption.AllDirectories))
            .ToList();

        var offenders = files
            .Where(file => File.ReadLines(file).Any(UsesAHigherLayer))
            .Select(file => Path.GetRelativePath(library, file).Replace('\\', '/'));

        Assert.NotEmpty(files);
        Assert.Equal(FixedByThePublicApi, offenders);
    }

    [Theory]
    [InlineData("using Daqifi.Core.Device.Internal;", true)]
    [InlineData("await Device.Discovery.SerialDeviceFinder.WaitAsync();", true)]
    [InlineData("    Firmware.FirmwareUpdateState state;", true)]
    [InlineData("using Daqifi.Core.Internal;", false)]
    [InlineData("    /// <see cref=\"Daqifi.Core.Device.DaqifiDevice.Connect\"/>", false)]
    [InlineData("    if (_hidDevice.Device.Path == path)", false)]
    public void UsesAHigherLayer_SeesCodeAndNotComments(string line, bool expected) =>
        Assert.Equal(expected, UsesAHigherLayer(line));

    private static bool UsesAHigherLayer(string line) =>
        !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && HigherLayer().IsMatch(line);

    [GeneratedRegex(@"(?:\bDaqifi\.Core\.|(?<![\w.]))(?:Device|Firmware|Export)\.[A-Z]|using (?:static )?Daqifi\.Core\.(?:Device|Firmware|Export)\b")]
    private static partial Regex HigherLayer();
}
