# What the code does today

This table compares the rules in [slices/](slices/) with `main` on 2026-12-31 (`da57071`). It is not a part of
a slice, so a new test or a fix changes only this file and never the text that a person approved.

"Yes" needs a test. CI checks that each test named here exists. It cannot check that the test proves the rule.

| Rule | Kept on `main`? | Test, or what is missing |
| --- | --- | --- |
| INV-STREAM-1 | Partly | Kept for the SD card operations: `SdOtherClientRecordingTests.AnOperationOnTheCard_WhileAnotherClientHasTheBoard_IsRefusedAndTheirStreamGoesOn`. Kept for `StartStreamingAsync`: `StartAsksWhoStreamsTests.StartStreamingAsync_WhileAnotherClientHasTheBoard_OnlyAsksAndThrows`. Kept for the release of a live stream: `StopAfterAStartThatAskedTests.StopStreaming_AfterAStartWhileAnotherClientHasTheBoard_LeavesItRunning`, `StopBeforeTheFirstFrameTests.StopStreaming_BeforeTheFirstFrameOfAnOwnStream_StopsIt`, `StopBeforeTheFirstFrameTests.StopStreaming_AfterTheFirstFrame_StopsWithoutAQuestion`. The last one has the known limit that the stop can end the stream or log of a client that took the board over. Kept for the release of a log: `SdLogStopAsksFirstTests.StopOfAnOwnLog_AfterAnotherClientTookTheBoard_SendsNothingAndFreesTheCard`, `SdLogStopWithoutAnotherClientTests.StopOfAnOwnLog_WhenTheAnswerDoesNotNameAnotherClient_SendsAllOfIt`. Not kept for a connect that does not ask, which also ends a log (finding 5), and for a reconnect (finding 3). The synchronous `StartStreaming()` does not ask, which is an exception that the rule names. |
| INV-STREAM-2 | Partly | `StartStreamingAsync` asks: `StartAsksWhoStreamsTests.StartStreamingAsync_WhileAnotherClientHasTheBoard_OnlyAsksAndThrows`, `StartAsksWhoStreamsTests.StartStreamingAsync_WhenTheBoardGivesNoAnswer_ChangesNothingAndCanBeRepeated`. The synchronous `StartStreaming()` does not, and its documentation says so. The starts that Core sends itself, after an SD card operation and after a reconnect, do not ask either. |
| INV-STREAM-3 | Partly | A start sets the channels, and on firmware 3.9.0 and later also the digital port, the format and the destination: `StartAfterASecondClientTests.StartStreaming_AfterASecondClientChangedTheChannels_StreamsTheChannelsOfThisConnection`, `StartAfterASecondClientTests.StartStreaming_OverUsbAfterASecondClientStreamedOverWifi_StreamsProtobufToUsb`. On older firmware it sets only the analog channels. It takes the stream away from the card: `SdRecordingProtectionTests.StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording`. A change during a stream is refused: `ChannelCommandDroppedTests.EnableWhileStreaming_IsRefused_SoFramesKeepTheirChannels`. Nothing switches a test pattern off. |
| INV-STREAM-4 | Yes, for the async calls. The stream that a reconnect starts again is not confirmed. | `DaqifiStreamingDeviceConfirmationTests.Start_NoFrameAndNoAnswer_ThrowsAndLeavesTheSessionAsSent`, `DaqifiStreamingDeviceConfirmationTests.Stop_DeviceSaysItIsStillStreaming_ThrowsAndKeepsTheSession`, `DaqifiStreamingDeviceConfirmationTests.Stop_NoAnswer_ThrowsAndCanBeRepeated` |
| INV-STREAM-5 | Yes | `StreamStallEventsTests.FramesStopAndComeBack_RaisesStalledOnceAndThenResumedOnce`, `StreamStallEventsTests.StreamThatIsStoppedOrDisconnected_RaisesNothing` |
| INV-STREAM-6 | Yes, for a caller that asks | The caller connects without initialization, asks, and then initializes or leaves: `StreamOwnerAtConnectTests.AskedAndLeft_TheBoardIsNotChanged`, `StreamOwnerAtConnectTests.AskedAndInitialized_TheBoardGetsTheCommandsOfAConnect`, `StreamOwnerAtConnectTests.FramesOfAStreamThatWasLeftOn_AreThisConnection`. What a connect does when its caller does not ask is finding 5. |
| INV-RECON-1 | Yes | `DeviceReconnectTests.AHandlerThatDisconnectsOnReconnectAttempt_IsNotOverruledByThatAttempt`, `DeviceReconnectTests.AHandlerThatConnectsOnReconnectAttempt_KeepsItsConnection`, `DeviceReconnectTests.ACallerDisconnectJustBeforeTheLoopGivesUp_IsNotReplacedByFailed`, `ReconnectSupervisorReplugTests.CancellingWhileWaitingForThePort_StopsTheLoopAsCancelled` |
| INV-RECON-2 | Partly | Kept for a live stream: `DeviceReconnectTests.AfterADrop_TheSessionIsRebuiltWithNoConsumerInvolvement`, `DeviceReconnectTests.AfterADrop_NoOutputIsSetAgain`. Broken after a log: see finding 1. |
| INV-RECON-3 | No | See finding 1. |
| INV-RECON-4 | Yes | `DeviceReconnectTests.WhenEveryAttemptFails_ItGivesUpLoudly`, `DeviceReconnectTests.CancelReconnect_StopsTheLoopAndLeavesTheDeviceLost`, `ReconnectSupervisorReplugTests.APortThatNeverComesBack_EndsTheLoopWhenTheWaitRunsOut` |
| INV-RECON-5 | Only with `RequireSameIdentity` or an expected serial number | `ReconnectIdentityEndToEndTests.AnotherBoardOnThePort_IsOnlyAskedWhoItIs_AndIsRefused`, `ReconnectIdentityEndToEndTests.WithBothIdentityChecks_AnUnconfirmedSerialIsRefusedEvenWithTheSameMac`. Both are off by default: finding 4. |
| INV-RECON-6 | No | See finding 3. |
| INV-LOG-1 | Partly | Live start: `SdRecordingProtectionTests.StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording`. Log start in the MCP server: `SdCardToolContractTests.StartSdLogging_WithTheNameOfAFileOnTheCard_IsRefusedAndSaysWhatToDo`. Log start in Core: only when the firmware refuses the name, `SdRecordingProtectionTests.StartSdCardLoggingAsync_WhenTheBoardRefusesTheFileName_KeepsTheLastRecording`. |
| INV-LOG-2 | Yes | `SdCardOperationsTests.SdOperations_DuringAnSdLog_ThrowBusyAndSendNothing`, `SdCardOperationsCollaboratorTests.ALogStartedWhileAFileOperationWaitsForTheDevice_IsNotEndedByThatOperation`. For another client: `SdOtherClientRecordingTests.AnOperationOnTheCard_WhileAnotherClientHasTheBoard_IsRefusedAndTheirStreamGoesOn`. |
| INV-LOG-3 | Yes | `SdCardOperationsTests.DownloadSdCardFileAsync_ShortTransferForListedFile_ThrowsInsteadOfReportingSuccess`, `SdCardFileReceiverTests.ReceiveAsync_StreamGoesQuietBeforeEof_ThrowsStalledWithNoDataReceived`, `SdCardFileReceiverTests.ReceiveAsync_TransferErrorMarker_ThrowsWithPartialContentWritten` |
| INV-LOG-4 | Start yes, stop no | Start: `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_DeviceQueuesAnErrorForTheStart_ThrowsAndEndsTheSession`, `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_QueueCannotBeRead_FailsUnconfirmedAndEndsTheSession`. A log that the board ended by itself: `SdLogStopAfterAnEarlyEndTests.StopOfAnOwnLog_ThatTheBoardEndedWhenItLostItsCard_StopsTheBoardAndSaysSo`. Stop: see finding 2. |
| INV-FW-1 | Partly | `Pic32FirmwareUpdaterTests.RunUpdate_WithNoTargetAndASecondBoardInBootloaderMode_ErasesNothing`, `Pic32FirmwareUpdaterTests.RunUpdate_WithNoTargetAndTheRebootedBoardSlowToAppear_DoesNotTakeTheBoardThatWasThereBefore`, `Pic32FirmwareUpdaterTests.RunUpdate_WithNoTargetAndNoScanBeforeTheReboot_StopsWithTheBoardStillRunning`, `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WithTargetLocationKey_FlashesThatExactBootloaderByLocation`. A board that enters its bootloader after the look and before the updated one appears is not told apart. |
| INV-FW-2 | Yes | `Pic32BootloaderEmptyImageTests.PrepareHexImage_WithAnEndOfFileRecordThatIsNotTheClosingOne_RefusesTheImage`, `GitHubFirmwareDownloadServiceTests.DownloadLatestFirmwareAsync_WhenCancelledAfterTheLastByte_LeavesOnlyWhatWasThereBefore`, `FirmwareUpdateServiceTests.UpdateWifiModuleAsync_WhenAFlashIsNeededButNoVersionGiven_RefusesBeforeUpdateMode` |
| INV-FW-3 | Yes | `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WhenProgrammingFails_ReErasesAndRecovers`, `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WhenCanceledMidFlash_ReErasesAndRecovers`, `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WhenCleanupReEraseAlsoFails_TransitionsToFailedNotStuck`, `Pic32FirmwareUpdaterTests.RunUpdate_WhenTheJumpBackFails_DoesNotReEraseAFlashThatIsAlreadyGood` |
| INV-FW-4 | Yes | `FirmwareUpdateServiceTests.GetFlashCondition_ClassifiesEveryStateDeliberately`, `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WhenHidLinkIsLostMidFlash_ReportsFlashPossiblyHalfFlashed`, `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WhenJumpToAppFails_ReportsFlashProgrammedNotConfirmed`, `FirmwareUpdateServiceTests.UpdateWifiModuleAsync_WhenPostFlashReconnectTimesOut_FailsInReconnectingAfterFlash` |
| INV-FW-5 | Partly | Contents: `FirmwareUpdateServiceTests.UpdateFirmwareAsync_WhenFlashCrcMismatches_ReErasesAndRecoversToCleanBootloaderState`, `FirmwareUpdateServiceTests.UpdateWifiModuleAsync_WhenToolExitsZeroButNeverReportsSuccess_FailsFromOutput`. That the board runs the new version: finding 6. |
| INV-FW-6 | Yes | `WifiModuleUpdaterTests.RunUpdate_WhenTheFlashFailsAfterTheBridgeWasEntered_SendsTheApplyThatLeavesIt`, `WifiModuleUpdaterTests.RunUpdate_WhenCanceledBeforeTheBridgeWasEntered_RebootsToClearTheRequest`, `WifiModuleUpdaterTests.RunUpdate_WhenTheFlashFailsAndTheDeviceNeverReconnects_SendsTheExitOnTheRawPort` |
| INV-FW-7 | Yes | `WifiModuleUpdaterExclusivePrepTests.Prep_AConcurrentChipInfoRetryLoop_WritesNothingBetweenThePowerOnAndTheDisconnect`, `FirmwareUpdateServiceTests.CheckBootloaderHealthAsync_ConcurrentCallFromSeparateContext_WaitsInsteadOfThrowing` |
| INV-FW-8 | Yes | `GitHubFirmwareDownloadServiceTests.CheckForUpdateAsync_NoUpdate_WhenDeviceIsNewer`, `GitHubFirmwareDownloadServiceTests.CheckForUpdateAsync_ReportsUnknownVersion_WhenNoReleasesEither` |
| INV-FW-9 | Partly | `WincModuleWriterTests.Write_PutsTheImageOnTheModule_AndKeepsItsCrystalTable`, `WincModuleWriterTests.MissingCrystalTable_WithoutABackupOfThisBoard_IsRefusedBeforeAnyChange`, `WincModuleWriterTests.BackupThatCannotBeWritten_StopsBeforeAnyChange`, `WincModuleWriterTests.CutConnection_RightAfterTheCrystalTableWasErased_BringsItBackFromTheBackup`, `WifiModuleUpdaterBuiltInWriterTests.WrongPackage_IsRefusedBeforeTheBoardHearsOfIt`. On a simulated module only. |
| INV-FW-10 | Partly | `WincModuleWriterTests.CutConnection_LeavesNoFirmwareThatStarts_AndTheNextUpdateCompletes`, `WincModuleWriterTests.FailedCheck_ThatStays_LeavesNoFirmwareThatStarts`, `WincModuleWriterTests.Cancel_AfterTheFirstErase_FinishesTheWrite`, `WifiModuleUpdaterBuiltInWriterTests.CutConnection_SaysWhatIsOnTheModule_AndTheNextUpdateCompletes`. On a simulated module only. |

## Findings

Each finding is a difference between a proposed rule and the code. None is fixed here.

1. **A short USB drop during a log can cost the rest of the log.** With automatic reconnect on, Core stops the
   board when the link is back, which ends the log. Then it starts a live stream in its place and reports
   `StreamingResumed`. `SdCardOperationsTests.AutomaticReconnect_AfterAnSdLog_DoesNotRestoreTheLog` holds this
   behavior in place, and [DEVICE_INTERFACES.md](../docs/DEVICE_INTERFACES.md) says that the log is left to the
   device. The firmware source (3.10.0) lets a log go on when the USB link drops, if the board still has power. Not tried on a board.
2. **`StopSdCardLoggingAsync` returns before the board confirms the stop.** `StopStreamingAsync` waits for the
   same answer. The next file operation or log start does wait for the board, up to 7 seconds. The MCP tool `stop_sd_logging` reports what Core remembers, not what the board says.
3. **Automatic reconnect takes the board from another client.** It stops the board without a question, also when
   the other client started during the drop.
4. **A reconnect takes any board on the port by default.** Without `RequireSameIdentity`, Core stops and configures
   a different board that has the same port or address now.
5. **A connect that does not ask ends a log.** The maintainer decided on 2026-12-24 that such a connect is refused while the board
   writes a log. Today it stops the board and ends the log: `SdLogAfterDisconnectTests.Disconnect_DuringAnSdLog_LeavesTheBoardRecording_AndTheNextConnectEndsIt`.
   A program can ask first, and the DAQiFi app does.
6. **Core does not say which firmware runs after an update.** When the board is back but does not initialize, Core writes
   that to its log and reports the update as complete. It also gives no version. The check that the board answers is
   an option, and it is off by default. [daqifi-core#1111](https://github.com/daqifi/daqifi-core/issues/1111)
7. **A firmware update asks nobody.** It restarts the board also while another client streams or a log runs. See the first
   open question in [update-firmware.md](slices/update-firmware.md#open-questions).
8. **An update of the WiFi module switches WiFi on.** Afterwards Core enables WiFi and saves that, also when it was off before.
   See the second open question there.

Corrected since the last comparison: the release of a log asks first who has the board
([daqifi-core#1392](https://github.com/daqifi/daqifi-core/pull/1392)), and a program can ask before a connect takes the board
([daqifi-core#1391](https://github.com/daqifi/daqifi-core/pull/1391)).
