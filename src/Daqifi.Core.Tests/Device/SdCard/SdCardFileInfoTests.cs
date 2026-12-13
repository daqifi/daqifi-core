using Daqifi.Core.Device.SdCard;
using System;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

public class SdCardFileInfoTests
{
    [Fact]
    public void Constructor_WithNullFileName_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => new SdCardFileInfo(null!));
    }

    [Fact]
    public void RelativePath_WhenNotSet_IsTheFileName()
    {
        Assert.Equal("log_a.bin", new SdCardFileInfo("log_a.bin").RelativePath);
    }

    [Fact]
    public void RelativePath_WhenSet_KeepsTheFileNameForDisplay()
    {
        var info = new SdCardFileInfo("log_a.bin") { RelativePath = "P001/log_a.bin" };

        Assert.Equal("P001/log_a.bin", info.RelativePath);
        Assert.Equal("log_a.bin", info.FileName);
    }

    [Fact]
    public void RelativePath_SetToNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new SdCardFileInfo("log_a.bin") { RelativePath = null! });
    }
}
