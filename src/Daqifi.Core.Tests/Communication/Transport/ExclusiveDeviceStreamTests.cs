using System.IO;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Tests.Communication.Transport;

/// <summary>
/// Pins the sharing contract of the strict exclusive open behind
/// <see cref="HidOpenMode.RequireExclusive"/> on Windows. A temporary file stands in for the HID
/// device path: the share mode is enforced the same way, and no device is touched.
/// </summary>
public sealed class ExclusiveDeviceStreamTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"daqifi-exclusive-{Guid.NewGuid():N}.bin");

    public ExclusiveDeviceStreamTests()
    {
        File.WriteAllBytes(_path, new byte[] { 0x00, 0x01, 0x02, 0x03 });
    }

    public void Dispose()
    {
        File.Delete(_path);
    }

    [Fact]
    public void Open_WhileHeld_RefusesEveryOtherOpenEvenOneThatSharesReadAndWrite()
    {
        using (ExclusiveDeviceStream.Open(_path))
        {
            // The open HidSharp's Windows stream makes (read/write access, read/write sharing) must
            // not get in while the hold has the device.
            Assert.ThrowsAny<IOException>(() =>
                new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());
        }

        // Released on dispose.
        new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose();
    }

    [Fact]
    public void Open_WhenAnotherHandleIsAlreadyOpen_ThrowsInsteadOfSharing()
    {
        using var other = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var ex = Assert.Throws<IOException>(() => ExclusiveDeviceStream.Open(_path).Dispose());

        Assert.Contains("exclusively", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(ex.InnerException);
    }

    [Fact]
    public void Open_WhenThePathDoesNotExist_ThrowsIOException()
    {
        var missing = _path + ".missing";

        Assert.Throws<IOException>(() => ExclusiveDeviceStream.Open(missing).Dispose());
    }

    [Fact]
    public void Read_ReturnsTheBytesReadUpToTheReportLength()
    {
        using var stream = ExclusiveDeviceStream.Open(_path);

        var result = ExclusiveDeviceStream.Read(stream, reportLength: 8, timeoutMs: 1000);

        Assert.Equal(HidTransportReadStatus.Success, result.Status);
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0x03 }, result.Data);
    }

    [Fact]
    public void ReadAndWrite_AfterTheStreamIsClosed_ReportFailureInsteadOfThrowing()
    {
        var stream = ExclusiveDeviceStream.Open(_path);
        stream.Dispose();

        Assert.Equal(HidTransportReadStatus.Error, ExclusiveDeviceStream.Read(stream, 8, 1000).Status);
        Assert.False(ExclusiveDeviceStream.Write(stream, new byte[] { 0x01 }, 1000));
    }
}
