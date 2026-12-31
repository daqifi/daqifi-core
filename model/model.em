model "DAQiFi Core: one board, several programs"

persona Program
context Board
context Connection

storyline "Stream live" {
  slice "Start Stream" {
    ui Start Call @Program
    command Start Stream note "slices/start-stream.md"
    oneof {
      event Stream Started @Board
      event Stream Start Refused @Board
      event Stream Start Unconfirmed @Board
    }
  }

  slice "Stop Stream" {
    ui Stop Call @Program
    command Stop Stream note "slices/start-stream.md"
    oneof {
      event Stream Stopped @Board
      event Stream Stop Unconfirmed @Board
      event Stream Stop Not Taken @Board
      event Stream Stop Withheld @Board
    }
  }

  slice "Show Stream Owner" {
    view Stream Owner from "Stream Started", "Stream Start Refused", "Stream Start Unconfirmed", "Stream Stopped", "Stream Stop Unconfirmed", "Stream Stop Not Taken", "Stream Stop Withheld" note "slices/start-stream.md"
    ui Owner Report @Program
  }

  slice "Notice Silence" {
    translation Silence Watch
    command Report Silence note "slices/start-stream.md"
    event Stream Went Quiet @Board
  }

  slice "Show Silence" {
    view Stream Owner again from "Stream Went Quiet"
    ui Silence Report @Program
  }
}

storyline "Keep the connection" {
  slice "Notice Drop" {
    translation Link Watch
    command End Lost Connection note "slices/rebuild-connection.md"
    event Connection Lost @Connection
  }

  slice "Show Lost Connection" {
    view Connection State from "Connection Lost" note "slices/rebuild-connection.md"
    ui Loss Report @Program
  }

  slice "Rebuild Connection" {
    processor Reconnect Loop from "Connection State"
    command Rebuild Connection note "slices/rebuild-connection.md"
    oneof {
      event Connection Rebuilt @Connection
      event Reconnect Ended @Connection
    }
  }

  slice "Show Reconnect Result" {
    view Connection State again from "Connection Rebuilt", "Reconnect Ended"
    ui Connection Report @Program
  }
}

storyline "Record to the card" after "Stream live" {
  slice "Start Log" {
    ui Log Call @Program
    command Start Log note "slices/start-log.md"
    oneof {
      event Log Started @Board
      event Log Start Refused @Board
      event Log Start Unconfirmed @Board
    }
  }

  slice "Stop Log" {
    ui Stop Log Call @Program
    command Stop Log note "slices/start-log.md"
    oneof {
      event Log Ended @Board
      event Log Stop Unconfirmed @Board
      event Log Stop Not Taken @Board
      event Log Stop Withheld @Board
    }
  }

  slice "Show Log Owner" {
    view Stream Owner again from "Log Started", "Log Start Refused", "Log Start Unconfirmed", "Log Ended", "Log Stop Unconfirmed", "Log Stop Not Taken", "Log Stop Withheld"
    ui Log Report @Program
  }

  slice "Download Log" {
    ui Download Call @Program
    command Download Log note "slices/start-log.md"
    oneof {
      event Log Downloaded @Connection
      event Log Download Failed @Connection
    }
  }

  slice "Show Download" {
    view Downloaded File from "Log Downloaded", "Log Download Failed" note "slices/start-log.md"
    ui Download Report @Program
  }
}

storyline "Update the firmware" after "Keep the connection" {
  slice "Update Firmware" {
    ui Update Call @Program
    command Update Firmware note "slices/update-firmware.md"
    oneof {
      event Update Refused @Board
      event Firmware Installed @Board
      event Update Failed Safe @Board
      event Update Failed Unsafe @Board
    }
  }

  slice "Show Update Result" {
    view Update Result from "Update Refused", "Firmware Installed", "Update Failed Safe", "Update Failed Unsafe" note "slices/update-firmware.md"
    ui Update Report @Program
  }
}
