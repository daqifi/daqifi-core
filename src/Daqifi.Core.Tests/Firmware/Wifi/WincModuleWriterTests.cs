using Daqifi.Core.Firmware.Wifi;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Firmware.Wifi;

/// <summary>Writes to a <see cref="SimulatedWincModule"/>, and what is left on it when that goes wrong.</summary>
public sealed class WincModuleWriterTests : IDisposable
{
    private const string Board = "test board";
    private const ushort Offset = 0x0123;
    private const int Sector = 4096;

    private readonly string _backups = Directory.CreateTempSubdirectory("daqifi-winc-backup-").FullName;
    private readonly WincModuleImage _image = TestImage(seed: 2);
    private readonly SimulatedWincModule _module = ModuleWith(TestImage(seed: 1));

    public void Dispose() => Directory.Delete(_backups, recursive: true);

    [Fact]
    public async Task Write_PutsTheImageOnTheModule_AndKeepsItsCrystalTable()
    {
        var before = (byte[])_module.Flash.Clone();

        var result = await WriteAsync();

        AssertHoldsNewFirmware();
        Assert.Equal(before[0x3000..0x3400], _module.Flash[0x3000..0x3400]);
        Assert.Equal(before, File.ReadAllBytes(result.BackupPath!));
    }

    [Fact]
    public async Task Write_KeepsTheTableOfMicrochipsWindowsTool_ByteForByte()
    {
        var table = WincCrystalTable.Build(0x014C, windowsTool: true);
        table.CopyTo(_module.Flash, 0x3000);

        await WriteAsync();

        Assert.True(_image.ForModule(table).AsSpan().SequenceEqual(_module.Flash));
        Assert.Equal(table, _module.Flash[0x3000..0x3400]);
    }

    [Fact]
    public async Task Write_ErasesTheStartFirst_AndWritesItLast()
    {
        var startWasErased = true;
        _module.OnErase = () => startWasErased &= IsErased(0);

        await WriteAsync();

        Assert.Equal(0, _module.Erased[0]);
        Assert.Single(_module.Erased, sector => sector == 0);
        Assert.True(startWasErased);
    }

    [Fact]
    public async Task Write_ToAModuleWithTheSameFirmware_ChangesNothing()
    {
        await WriteAsync();
        var (erased, programmed) = (_module.Erased.Count, _module.PagesProgrammed);

        var result = await WriteAsync();

        Assert.Equal(0, result.SectorsWritten);
        Assert.Equal((erased, programmed), (_module.Erased.Count, _module.PagesProgrammed));
    }

    [Fact]
    public async Task Write_ChangesOnlyTheSectorsThatDiffer()
    {
        await WriteAsync();
        _module.Erased.Clear();
        _module.Flash[0x20000] ^= 0x01;

        await WriteAsync();

        Assert.Equal([0, 0x20000], _module.Erased);
        AssertHoldsNewFirmware();
    }

    // Early, in the middle, and close to the end: in each phase the cable can go.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(20)]
    [InlineData(200)]
    [InlineData(-10)]
    [InlineData(-2)]
    [InlineData(-1)]
    public async Task CutConnection_LeavesNoFirmwareThatStarts_AndTheNextUpdateCompletes(int changes)
    {
        // A negative number counts from the end of a whole write.
        _module.CutAfterFlashChanges = changes > 0 ? changes : await ChangesOfAWholeWriteAsync() + changes;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NoFirmware, error.Condition);
        Assert.Contains("no working firmware", error.Guidance, StringComparison.Ordinal);
        Assert.True(_module.Flash.AsSpan(0, 256).IndexOfAnyExcept((byte)0xFF) < 0);

        _module.ComesBackAfterCut = true;
        await WriteAsync();
        AssertHoldsNewFirmware();
    }

    [Fact]
    public async Task CutConnection_ThatComesBack_IsFinishedInTheSameUpdate()
    {
        _module.CutAfterFlashChanges = 100;
        _module.ComesBackAfterCut = true;

        await WriteAsync();

        AssertHoldsNewFirmware();
        Assert.Equal(2, _module.PortsOpened);
    }

    [Theory]
    [InlineData(0x1000, true)]
    [InlineData(0x9000, true)]
    [InlineData(0x10000, false)]
    public async Task CutConnection_AtTheVeryEnd_AcceptsOnlyWhatAStartedModuleWrites(int changedSince, bool accepted)
    {
        // The last page is in the flash, and nobody heard of it. The board restarts, and the module starts.
        _module.CutAfterFlashChanges = await ChangesOfAWholeWriteAsync();
        _module.ComesBackAfterCut = true;
        var opened = 0;
        var writer = NewWriter(_backups, () =>
        {
            if (opened++ == 1)
            {
                _module.Flash[changedSince] ^= 0x01;
            }

            return _module.OpenPort();
        });

        var write = writer.WriteAsync("a port", _image, Board, null, CancellationToken.None);

        if (accepted)
        {
            await write;
        }
        else
        {
            await Assert.ThrowsAsync<WincModuleWriteException>(() => write);
        }

        Assert.Equal(2, opened);
        _module.Flash[changedSince] ^= 0x01;
        AssertHoldsNewFirmware();
        Assert.Single(_module.Erased, sector => sector == 0);
        Assert.Empty(_module.Violations);
    }

    // 1 is the erase of the start, 2 that of the calibration, 40 is in the middle.
    [Theory]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(2, 0x1000)]
    [InlineData(2, 0x2000)]
    [InlineData(2, 0x9000)]
    [InlineData(40, 0x9000)]
    public async Task CutConnection_ThatComesBackWithACompleteModule_IsNoSuccess_AndTheFirstOneIsStillRecovered(
        int cutAfter, int? changedByItsFirmware)
    {
        // Another module with the same calibration, which already has the new firmware.
        var other = ModuleWith(_image);
        if (changedByItsFirmware is { } at)
        {
            other.Flash[at] ^= 0x01;
        }

        var before = (byte[])other.Flash.Clone();
        _module.CutAfterFlashChanges = cutAfter;
        var opened = 0;
        var writer = NewWriter(_backups, () => opened++ == 0 ? _module.OpenPort() : other.OpenPort());

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(
            () => writer.WriteAsync("a port", _image, Board, null, CancellationToken.None));

        Assert.Equal(2, opened);
        Assert.Contains("another WiFi module", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, other.Flash);

        // The first module comes back to a new update, which finds its calibration by itself.
        _module.ComesBackAfterCut = true;
        await WriteAsync();
        AssertHoldsNewFirmware();
    }

    [Fact]
    public async Task CutConnection_DuringTheFirstErase_LeavesAModuleAlone_ThatDiffersOnlyInItsStart()
    {
        var other = ModuleWith(_image);
        other.Flash.CopyTo(_module.Flash, 0);
        _module.Flash[0] ^= 0xFF;
        _module.CutAfterFlashChanges = 1;
        var opened = 0;
        var writer = NewWriter(_backups, () => opened++ == 0 ? _module.OpenPort() : other.OpenPort());

        await Assert.ThrowsAsync<WincModuleWriteException>(
            () => writer.WriteAsync("a port", _image, Board, null, CancellationToken.None));

        Assert.Empty(other.Erased);
    }

    // The power can go in the middle of the erase too. Then the sector holds anything.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CutConnection_RightAfterTheCrystalTableWasErased_BringsItBackFromTheBackup(bool halfErased)
    {
        var table = _module.Flash[0x3000..0x3400];
        _module.OnErase = () =>
        {
            if (_module.Erased[^1] == 0x3000)
            {
                _module.CutAfterFlashChanges = 1;
            }
        };

        await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());
        Assert.True(IsErased(0x3000));
        if (halfErased)
        {
            new Random(1).NextBytes(_module.Flash.AsSpan(0x3000, Sector));
        }

        // A new update, so nothing of the first one is in memory.
        _module.OnErase = null;
        _module.ComesBackAfterCut = true;
        await WriteAsync();

        Assert.Equal(table, _module.Flash[0x3000..0x3400]);
        AssertHoldsNewFirmware();
    }

    // A different calibration, the same one, and none at all.
    [Fact]
    public async Task ModuleThatWasThereBefore_GetsItsOwnCalibrationBack_AndNotThatOfTheNewestBackup()
    {
        // Module A, then B, then A again, all in the same board. A's backup is the older file.
        var a = (byte[])_module.Flash.Clone();
        var store = new WincModuleBackupStore(_backups);
        store.Save(Board, a);
        store.Save(Board, TestImage(seed: 1).ForModule(WincCrystalTable.Build(0x0456)));
        _module.CutAfterFlashChanges = 2;
        await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());
        Assert.True(IsErased(0x3000));

        _module.ComesBackAfterCut = true;
        await WriteAsync();

        AssertHoldsNewFirmware();
        Assert.Null(store.FindUnfinished(Board));
    }

    [Fact]
    public async Task UnfinishedUpdate_IsNotContinuedOnAnotherModuleWithoutACalibration()
    {
        _module.CutAfterFlashChanges = 2;
        await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        // A new, empty module in the same board.
        var empty = new SimulatedWincModule();
        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => NewWriter(_backups, empty.OpenPort)
            .WriteAsync("a port", _image, Board, null, CancellationToken.None));

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Contains("calibration", error.Message, StringComparison.Ordinal);
        Assert.Empty(empty.Erased);
    }

    [Fact]
    public async Task MissingCrystalTable_AfterACompletedUpdate_IsNotGuessedFromItsBackup()
    {
        await WriteAsync();
        _module.Erased.Clear();
        _module.Flash.AsSpan(0x3000, Sector).Fill(0xFF);

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Empty(_module.Erased);
    }

    // Cut during the first erase, and later.
    [Theory]
    [InlineData(0x0456, 1)]
    [InlineData((int)Offset, 1)]
    [InlineData(null, 1)]
    [InlineData(0x0456, 30)]
    [InlineData((int)Offset, 30)]
    [InlineData(null, 30)]
    public async Task CutConnection_ThatComesBackWithAnotherModule_LeavesThatOneAlone(int? otherOffset, int changes)
    {
        var other = ModuleWith(TestImage(seed: 3));
        other.Flash.AsSpan(0x3000, WincCrystalTable.Length).Fill(0xFF);
        if (otherOffset is { } offset)
        {
            WincCrystalTable.Build((ushort)offset).CopyTo(other.Flash, 0x3000);
        }

        var before = (byte[])other.Flash.Clone();
        _module.CutAfterFlashChanges = changes;
        var opened = 0;
        var writer = NewWriter(_backups, () => opened++ == 0 ? _module.OpenPort() : other.OpenPort());

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(
            () => writer.WriteAsync("a port", _image, Board, null, CancellationToken.None));

        Assert.Equal(2, opened);
        Assert.Equal(WincModuleCondition.NoFirmware, error.Condition);
        Assert.Empty(other.Erased);
        Assert.Equal(before, other.Flash);
    }

    [Fact]
    public async Task CutConnection_ThatComesBackWithoutTheCalibration_IsFinishedByANewUpdate()
    {
        // 2 is the erase of the calibration's sector.
        _module.CutAfterFlashChanges = 2;
        _module.ComesBackAfterCut = true;

        await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());
        Assert.Equal(2, _module.PortsOpened);
        Assert.Equal([0, 0x3000], _module.Erased);

        await WriteAsync();
        AssertHoldsNewFirmware();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BoardWithoutASerialNumber_IsRefusedBeforeAnyChange(string? board)
    {
        // Its backup would be of no use: a new update after a cut could not know that it belongs to it.
        _module.CutAfterFlashChanges = 2;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync(board));

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Contains("serial number", error.Message, StringComparison.Ordinal);
        Assert.Empty(_module.Erased);
    }

    [Fact]
    public async Task StartThatDoesNotErase_StopsBeforeAnythingElseChanges()
    {
        var before = (byte[])_module.Flash.Clone();
        _module.IgnoredErases = 1;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Equal([0], _module.Erased);
        Assert.Equal(0, _module.PagesProgrammed);
        Assert.Equal(before, _module.Flash);
    }

    [Fact]
    public async Task MissingCrystalTable_WithoutABackupOfThisBoard_IsRefusedBeforeAnyChange()
    {
        await WriteAsync();
        _module.Erased.Clear();
        _module.Flash.AsSpan(0x3000, Sector).Fill(0xFF);
        var before = (byte[])_module.Flash.Clone();

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync("another board"));

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Contains("calibration", error.Message, StringComparison.Ordinal);
        Assert.Empty(_module.Erased);
        Assert.Equal(before, _module.Flash);
    }

    [Fact]
    public async Task BackupThatCannotBeWritten_StopsBeforeAnyChange()
    {
        var file = Path.Combine(_backups, "a file");
        File.WriteAllText(file, "");

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync(backups: file));

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Empty(_module.Erased);
    }

    [Fact]
    public async Task FailedCheck_ThatGoesAway_IsWrittenAgain()
    {
        var failures = 1;
        _module.BitsLostWhenProgramming = address => address == 0x20000 && failures-- > 0 ? (byte)0xFF : (byte)0;

        await WriteAsync();

        Assert.Equal(2, _module.Erased.Count(sector => sector == 0x20000));
        AssertHoldsNewFirmware();
    }

    [Fact]
    public async Task FailedCheck_ThatStays_LeavesNoFirmwareThatStarts()
    {
        _module.BitsLostWhenProgramming = address => address == 0x20000 ? (byte)0xFF : (byte)0;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NoFirmware, error.Condition);
        Assert.Contains("0x020000", error.Message, StringComparison.Ordinal);
        Assert.True(IsErased(0));
        Assert.Equal(3, _module.Erased.Count(sector => sector == 0x20000));
        Assert.Equal(1, _module.PortsOpened);
    }

    [Fact]
    public async Task FailedCheck_OfTheStart_ErasesItAgain()
    {
        _module.BitsLostWhenProgramming = address => address == 0 ? (byte)0xFF : (byte)0;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NoFirmware, error.Condition);
        Assert.True(IsErased(0));
    }

    [Fact]
    public async Task ProtectedFlash_IsNeverReportedAsWritten()
    {
        _module.IsProtected = true;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
    }

    [Theory]
    [InlineData(0u, 0xC21320C2u)]
    [InlineData(0x001503A0u, 0x00000000u)]
    [InlineData(0x001503A0u, 0xC21220C2u)]
    [InlineData(0x001503A0u, 0xFFFFFFFFu)]
    public async Task UnknownModule_IsRefusedBeforeAnyChange(uint chipId, uint flashId)
    {
        _module.ChipId = chipId;
        _module.FlashId = flashId;

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(() => WriteAsync());

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Empty(_module.Erased);
    }

    [Fact]
    public async Task Cancel_BeforeTheFirstErase_ChangesNothing()
    {
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WriteAsync(progress: (_, _) => cancel.Cancel(), cancellationToken: cancel.Token));

        Assert.Empty(_module.Erased);
    }

    [Fact]
    public async Task Cancel_AfterTheFirstErase_FinishesTheWrite()
    {
        using var cancel = new CancellationTokenSource();
        _module.OnErase = cancel.Cancel;

        await WriteAsync(cancellationToken: cancel.Token);

        AssertHoldsNewFirmware();
    }

    [Fact]
    public async Task Restore_OfALostCalibration_UsesTheGivenBackupAndNotAnotherOne()
    {
        // Two boards share the folder, and the other one's backup is newer.
        var store = new WincModuleBackupStore(_backups);
        var before = (byte[])_module.Flash.Clone();
        var mine = store.Save(Board, before);
        store.Save("another board", TestImage(seed: 1).ForModule(WincCrystalTable.Build(0x0456)));
        _module.Flash.AsSpan(0x3000, Sector).Fill(0xFF);

        await NewWriter(_backups).RestoreAsync("a port", mine, Board, null, CancellationToken.None);

        Assert.Equal(before, _module.Flash);
        Assert.Empty(_module.Violations);
    }

    [Fact]
    public async Task Restore_OfABackupOfAnotherBoard_IsRefusedBeforeThePortOpens()
    {
        var other = new WincModuleBackupStore(_backups).Save("another board", _module.Flash);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => NewWriter(_backups).RestoreAsync("a port", other, Board, null, CancellationToken.None));

        Assert.Equal(0, _module.PortsOpened);
    }

    [Fact]
    public async Task Restore_ToAnotherModuleInTheSameBoard_IsRefusedBeforeAnyChange()
    {
        var old = new WincModuleBackupStore(_backups).Save(
            Board, TestImage(seed: 1).ForModule(WincCrystalTable.Build(0x0456)));

        var error = await Assert.ThrowsAsync<WincModuleWriteException>(
            () => NewWriter(_backups).RestoreAsync("a port", old, Board, null, CancellationToken.None));

        Assert.Equal(WincModuleCondition.NotChanged, error.Condition);
        Assert.Contains("another WiFi module", error.Message, StringComparison.Ordinal);
        Assert.Empty(_module.Erased);
    }

    private WincModuleWriter NewWriter(string backups, Func<IWincSerialPort>? open = null) => new(
        new WincBridgeConnector((_, _) => (open ?? _module.OpenPort)(), NullLogger.Instance, baudSettleDelay: TimeSpan.Zero),
        new WincModuleBackupStore(backups),
        NullLogger.Instance,
        attempts: 2,
        retryDelay: TimeSpan.Zero);

    private async Task<WincModuleWriteResult> WriteAsync(
        string? board = Board,
        string? backups = null,
        Action<double, string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var writer = NewWriter(backups ?? _backups);
        try
        {
            return await writer.WriteAsync("a port", _image, board, progress, cancellationToken);
        }
        finally
        {
            Assert.Empty(_module.Violations);
        }
    }

    private async Task<int> ChangesOfAWholeWriteAsync()
    {
        using var other = new WincModuleWriterTests();
        await other.WriteAsync();
        return other._module.Erased.Count + other._module.PagesProgrammed;
    }

    private void AssertHoldsNewFirmware() =>
        Assert.True(_image.ForModule(WincCrystalTable.Build(Offset)).AsSpan().SequenceEqual(_module.Flash));

    private bool IsErased(int sector) => _module.Flash.AsSpan(sector, Sector).IndexOfAnyExcept((byte)0xFF) < 0;

    private static SimulatedWincModule ModuleWith(WincModuleImage image)
    {
        var module = new SimulatedWincModule();
        image.ForModule(WincCrystalTable.Build(Offset)).CopyTo(module.Flash, 0);
        return module;
    }

    /// <summary>An image with sectors of all kinds: full, half full and empty, as in a real one.</summary>
    internal static WincModuleImage TestImage(int seed)
    {
        var contents = Enumerable.Repeat((byte)0xFF, WincModuleImage.Size).ToArray();
        var random = new Random(seed);
        random.NextBytes(contents.AsSpan(0, 1304));
        random.NextBytes(contents.AsSpan(0x3400, 1600));
        random.NextBytes(contents.AsSpan(seed * Sector + 0x5000, 700));
        random.NextBytes(contents.AsSpan(0x10000, 0x11000 + seed * 100));
        contents[0x20000] = (byte)(0x50 + seed);
        contents[^1] = (byte)seed;
        return new WincModuleImage("19.7.7", contents);
    }
}
