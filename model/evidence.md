# What the code does today

This table compares the rules in [slices/](slices/) with `main` on 2026-12-24 (`44a9793d`). It is not a part of
a slice, so a new test or a fix changes only this file and never the text that a person approved.

"Yes" needs a test. CI checks that each test named here exists. It cannot check that the test proves the rule.

| Rule | Kept on `main`? | Test, or what is missing |
| --- | --- | --- |
| INV-STREAM-1 | Partly | Kept for the SD card operations: `SdOtherClientRecordingTests.AnOperationOnTheCard_WhileAnotherClientHasTheBoard_IsRefusedAndTheirStreamGoesOn`. Kept for `StartStreamingAsync`: `StartAsksWhoStreamsTests.StartStreamingAsync_WhileAnotherClientHasTheBoard_OnlyAsksAndThrows`. Kept for the release of a live stream: `StopAfterAStartThatAskedTests.StopStreaming_AfterAStartWhileAnotherClientHasTheBoard_LeavesItRunning`, `StopBeforeTheFirstFrameTests.StopStreaming_BeforeTheFirstFrameOfAnOwnStream_StopsIt`, `StopBeforeTheFirstFrameTests.StopStreaming_AfterTheFirstFrame_StopsWithoutAQuestion`. The last one has the known limit that the stop can end the stream or log of a client that took the board over. Not kept for a connect, which also ends a log, a reconnect (finding 3), and the release of a log when another client clearly has the board (finding 5). The synchronous `StartStreaming()` does not ask, which is an exception that the rule names. |
| INV-STREAM-2 | Partly | `StartStreamingAsync` asks: `StartAsksWhoStreamsTests.StartStreamingAsync_WhileAnotherClientHasTheBoard_OnlyAsksAndThrows`, `StartAsksWhoStreamsTests.StartStreamingAsync_WhenTheBoardGivesNoAnswer_ChangesNothingAndCanBeRepeated`. The synchronous `StartStreaming()` does not, and its documentation says so. The starts that Core sends itself, after an SD card operation and after a reconnect, do not ask either. |
| INV-STREAM-3 | Partly | A start sets the channels, and on firmware 3.9.0 and later also the digital port, the format and the destination: `StartAfterASecondClientTests.StartStreaming_AfterASecondClientChangedTheChannels_StreamsTheChannelsOfThisConnection`, `StartAfterASecondClientTests.StartStreaming_OverUsbAfterASecondClientStreamedOverWifi_StreamsProtobufToUsb`. On older firmware it sets only the analog channels. It takes the stream away from the card: `SdRecordingProtectionTests.StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording`. A change during a stream is refused: `ChannelCommandDroppedTests.EnableWhileStreaming_IsRefused_SoFramesKeepTheirChannels`. Nothing switches a test pattern off. |
| INV-STREAM-4 | Yes, for the async calls. The stream that a reconnect starts again is not confirmed. | `DaqifiStreamingDeviceConfirmationTests.Start_NoFrameAndNoAnswer_ThrowsAndLeavesTheSessionAsSent`, `DaqifiStreamingDeviceConfirmationTests.Stop_DeviceSaysItIsStillStreaming_ThrowsAndKeepsTheSession`, `DaqifiStreamingDeviceConfirmationTests.Stop_NoAnswer_ThrowsAndCanBeRepeated` |
| INV-STREAM-5 | Yes | `StreamStallEventsTests.FramesStopAndComeBack_RaisesStalledOnceAndThenResumedOnce`, `StreamStallEventsTests.StreamThatIsStoppedOrDisconnected_RaisesNothing` |
| INV-STREAM-6 | No | A normal connect stops the board without a question. A caller can connect with `InitializeDevice = false`, call `GetStreamOwnerAsync` and then `InitializeAsync`, but no test shows that this works. |
| INV-RECON-1 | Yes | `DeviceReconnectTests.AHandlerThatDisconnectsOnReconnectAttempt_IsNotOverruledByThatAttempt`, `DeviceReconnectTests.AHandlerThatConnectsOnReconnectAttempt_KeepsItsConnection`, `DeviceReconnectTests.ACallerDisconnectJustBeforeTheLoopGivesUp_IsNotReplacedByFailed` |
| INV-RECON-2 | Partly | Kept for a live stream: `DeviceReconnectTests.AfterADrop_TheSessionIsRebuiltWithNoConsumerInvolvement`, `DeviceReconnectTests.AfterADrop_NoOutputIsSetAgain`. Broken after a log: see finding 1. |
| INV-RECON-3 | No | See finding 1. |
| INV-RECON-4 | Yes | `DeviceReconnectTests.WhenEveryAttemptFails_ItGivesUpLoudly`, `DeviceReconnectTests.CancelReconnect_StopsTheLoopAndLeavesTheDeviceLost` |
| INV-RECON-5 | Only with `RequireSameIdentity` | `ReconnectIdentityEndToEndTests.AnotherBoardOnThePort_IsOnlyAskedWhoItIs_AndIsRefused`. The option is off by default. |
| INV-RECON-6 | No | See finding 3. |
| INV-LOG-1 | Yes | Live start: `SdRecordingProtectionTests.StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording`. Log start in the MCP server: `SdCardToolContractTests.StartSdLogging_WithTheNameOfAFileOnTheCard_IsRefusedAndSaysWhatToDo`. Log start in Core: `SdRecordingProtectionTests.StartSdCardLoggingAsync_WithTheNameOfAFileOnTheCard_IsRefusedAndKeepsTheFile`, `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_WouldReplaceAFile_IsRefusedAndSendsNoStart`, `SdRecordingProtectionTests.StartSdCardLoggingAsync_WhenTheBoardRefusesTheFileName_KeepsTheLastRecording`. Replacing on request: `SdRecordingProtectionTests.StartSdCardLoggingAsync_AskedToReplaceTheFile_WritesOverIt`, `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_OnFirmwareThatProtectsFiles_LeavesTheDecisionToTheDevice`. A name that Core makes itself: `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_GeneratedNameIsTaken_TakesALaterSecond`. |
| INV-LOG-2 | Yes | `SdCardOperationsTests.SdOperations_DuringAnSdLog_ThrowBusyAndSendNothing`, `SdCardOperationsCollaboratorTests.ALogStartedWhileAFileOperationWaitsForTheDevice_IsNotEndedByThatOperation`. For another client: `SdOtherClientRecordingTests.AnOperationOnTheCard_WhileAnotherClientHasTheBoard_IsRefusedAndTheirStreamGoesOn`. |
| INV-LOG-3 | Yes | `SdCardOperationsTests.DownloadSdCardFileAsync_ShortTransferForListedFile_ThrowsInsteadOfReportingSuccess`, `SdCardFileReceiverTests.ReceiveAsync_StreamGoesQuietBeforeEof_ThrowsStalledWithNoDataReceived`, `SdCardFileReceiverTests.ReceiveAsync_TransferErrorMarker_ThrowsWithPartialContentWritten` |
| INV-LOG-4 | Start yes, stop no | Start: `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_DeviceQueuesAnErrorForTheStart_ThrowsAndEndsTheSession`, `SdCardOperationsCollaboratorTests.StartSdCardLoggingAsync_QueueCannotBeRead_FailsUnconfirmedAndEndsTheSession`. Stop: see finding 2. |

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
5. **The release of a log never asks who has the board.** `StopSdCardLoggingAsync`, and `StopStreaming()` during a
   log, always send the stop. That is right when the board gives no clear answer. But when another client ended our
   log and now streams, the board would say so, and the stop still ends that stream. So Log Stop Withheld never
   happens on `main`. Known limit, also with a question: while Core has an own log, `GetStreamOwnerAsync` takes any
   log on the card for its own. So when another client ended our log and started its own, the stop ends that log.
