# What the code does today

This table compares the rules in [slices/](slices/) with `main` on 2026-12-24 (`3273688d`). It is not a part of
a slice, so a new test or a fix changes only this file and never the text that a person approved.

"Yes" needs a test. CI checks that each test named here exists. It cannot check that the test proves the rule.

| Rule | Kept on `main`? | Test, or what is missing |
| --- | --- | --- |
| INV-STREAM-1 | Partly | Kept for the SD card operations: `SdOtherClientRecordingTests.AnOperationOnTheCard_WhileAnotherClientHasTheBoard_IsRefusedAndTheirStreamGoesOn`. Not kept for a connect (an open question), a live start and `StopStreaming`. [daqifi-core#1377](https://github.com/daqifi/daqifi-core/pull/1377) (open) covers the start, and a stop before the first frame. Its stop follows the rule: before the first frame it asks, and it goes out when the owner is unknown. After the first frame it goes out at once, with the known limit that it can end the stream or log of a client that took the board over. |
| INV-STREAM-2 | No | `main` does not ask. [daqifi-core#1377](https://github.com/daqifi/daqifi-core/pull/1377) (open) asks in `StartStreamingAsync`. |
| INV-STREAM-3 | Partly | A start does not set the channels ([daqifi-core#1377](https://github.com/daqifi/daqifi-core/pull/1377), open), and nothing switches a test pattern off. It does take the stream away from the card: `SdRecordingProtectionTests.StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording`. A change during a stream is refused: `ChannelCommandDroppedTests.EnableWhileStreaming_IsRefused_SoFramesKeepTheirChannels` |
| INV-STREAM-4 | Yes, for the async calls. The stream that a reconnect starts again is not confirmed. | `DaqifiStreamingDeviceConfirmationTests.Start_NoFrameAndNoAnswer_ThrowsAndLeavesTheSessionAsSent`, `DaqifiStreamingDeviceConfirmationTests.Stop_DeviceSaysItIsStillStreaming_ThrowsAndKeepsTheSession`, `DaqifiStreamingDeviceConfirmationTests.Stop_NoAnswer_ThrowsAndCanBeRepeated` |
| INV-STREAM-5 | Yes | `StreamStallEventsTests.FramesStopAndComeBack_RaisesStalledOnceAndThenResumedOnce`, `StreamStallEventsTests.StreamThatIsStoppedOrDisconnected_RaisesNothing` |
| INV-STREAM-6 | No | A normal connect stops the board without a question. A caller can connect with `InitializeDevice = false`, call `GetStreamOwnerAsync` and then `InitializeAsync`, but no test shows that this works. |
| INV-RECON-1 | Yes | `DeviceReconnectTests.AHandlerThatDisconnectsOnReconnectAttempt_IsNotOverruledByThatAttempt`, `DeviceReconnectTests.AHandlerThatConnectsOnReconnectAttempt_KeepsItsConnection`, `DeviceReconnectTests.ACallerDisconnectJustBeforeTheLoopGivesUp_IsNotReplacedByFailed` |
| INV-RECON-2 | Partly | Kept for a live stream: `DeviceReconnectTests.AfterADrop_TheSessionIsRebuiltWithNoConsumerInvolvement`, `DeviceReconnectTests.AfterADrop_NoOutputIsSetAgain`. Broken after a log: see finding 1. |
| INV-RECON-3 | No | See finding 1. |
| INV-RECON-4 | Yes | `DeviceReconnectTests.WhenEveryAttemptFails_ItGivesUpLoudly`, `DeviceReconnectTests.CancelReconnect_StopsTheLoopAndLeavesTheDeviceLost` |
| INV-RECON-5 | Only with `RequireSameIdentity` | `ReconnectIdentityEndToEndTests.AnotherBoardOnThePort_IsOnlyAskedWhoItIs_AndIsRefused`. The option is off by default. |
| INV-RECON-6 | No | See finding 3. |
| INV-LOG-1 | Partly | Live start: `SdRecordingProtectionTests.StartStreaming_OnABoardLeftWithSdLoggingOn_KeepsTheRecording`. Log start in the MCP server: `SdCardToolContractTests.StartSdLogging_WithTheNameOfAFileOnTheCard_IsRefusedAndSaysWhatToDo`. Log start in Core: only when the firmware refuses the name, `SdRecordingProtectionTests.StartSdCardLoggingAsync_WhenTheBoardRefusesTheFileName_KeepsTheLastRecording`. |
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
   same answer. The MCP tool `stop_sd_logging` reports what Core remembers, not what the board says.
3. **Automatic reconnect takes the board from another client.** It stops the board without a question, also when
   the other client started during the drop.
4. **A reconnect takes any board on the port by default.** Without `RequireSameIdentity`, Core stops and configures
   a different board that has the same port or address now.
