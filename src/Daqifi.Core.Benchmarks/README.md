# Daqifi.Core.Benchmarks

A BenchmarkDotNet harness for the library's hot paths (issue #640).

Nine performance tickets in this repo each state a specific number — "~700 ms of fixed overhead
per SCPI exchange", "~1 s per port wasted on teardown" — and every one of those numbers was
produced by hand, once, on somebody's machine. None of them was reproducible afterwards and
nothing noticed when one regressed. This project is where those numbers get produced from now on.

## Running it

```bash
dotnet run -c Release --project src/Daqifi.Core.Benchmarks/Daqifi.Core.Benchmarks.csproj
```

With no arguments it lists the families and asks which to run. The usual BenchmarkDotNet switches
all work:

```bash
# one family
dotnet run -c Release --project src/Daqifi.Core.Benchmarks/Daqifi.Core.Benchmarks.csproj -- --filter '*Decode*'

# a quick look — fewer iterations, correspondingly less trustworthy
dotnet run -c Release --project src/Daqifi.Core.Benchmarks/Daqifi.Core.Benchmarks.csproj -- --filter '*' --job short

# what is available
dotnet run -c Release --project src/Daqifi.Core.Benchmarks/Daqifi.Core.Benchmarks.csproj -- --list flat
```

Release is not optional — BenchmarkDotNet refuses to measure an unoptimized build.

There is also a `Benchmarks` workflow on GitHub Actions (`workflow_dispatch`) that runs the suite
on demand and posts the tables to the run summary.

### Measuring on another runtime

The project targets `net10.0` alone, so that `dotnet run -c Release` needs no `-f`. Measuring the
library on another runtime as well is a BenchmarkDotNet job, not a second target framework — add a
`[SimpleJob]` for that runtime alongside `[SimpleJob(RuntimeMoniker.Net10_0)]` on the class you
care about and one run reports both runtimes side by side.

## What is measured, and why

| Family | Covers | The ticket behind it |
| --- | --- | --- |
| `StreamDecodeBenchmarks` | A stream frame arriving and becoming per-channel samples: channel-snapshot caching, timestamp reconstruction, gap detection, analog and digital unpacking, event dispatch. | #490 (per-frame allocation), #531 (measuring it with the wrong instrument) |
| `ProtobufFramingBenchmarks` | Varint length prefixes, frame boundaries, and the partial frame a read almost always ends on. | #490 |
| `StreamConsumerBenchmarks` | The consumer's read/append/drain loop over a scripted stream that never hands out a whole frame. It uses the plain protobuf parser and the `MessageReceived` event, which a connected device does not. | #490 |
| `ReceivePathBenchmarks` | The whole way from received bytes to samples, through the parser, consumer and decoder a device uses, once for each way to subscribe: nobody, `SampleReceived`, `StreamFrameDecoded`, `StreamSamplesAsync`. | #1265 |
| `SdCardParseBenchmarks` | All three log parsers, each measured twice: full drain (throughput) and time to first sample (latency). | #489 (parsers materialized the whole file before yielding anything) |
| `CsvExportBenchmarks` | A recording of 16 channels to CSV, with nothing behind the writer. | Long recordings: 200 million samples in an hour |
| `ChannelScalingBenchmarks` | The two per-sample conversions — device calibration and the user's transducer transform. | #534 |

The decode, framing, consumer and receive-path families report **per frame** and the scaling and CSV
families **per sample** (`OperationsPerInvoke`), so the figures can be read straight against a sample rate rather
than divided first. The SD family reports per file.

`StreamConsumerBenchmarks` prints a `MinIterationTime` advisory. That is expected: its iterations
have to be whole drains of a scripted stream, which is tens of milliseconds rather than the 100 ms
BenchmarkDotNet would prefer. The measurement is stable regardless — the standard deviation is
well under 1% of the mean.

`ReceivePathBenchmarks` measures elapsed time, not CPU time. `StreamSamplesAsync` hands every sample
to a second thread, so it costs more CPU than its time shows, and its time varies far more from run
to run than the others'. Every invocation checks that the subscriber got all of its samples, and
fails if it did not.

**The allocation column is the one to watch.** Timings on a shared runner move with the weather;
allocation does not. A change that reintroduces a per-frame allocation shows up as bytes-per-frame
climbing, and that reads the same on any machine.

## Not part of CI

This is deliberately not wired into the pull-request build. Benchmark timings on shared GitHub
runners are noisy enough that a perf gate would fail green PRs on a regular basis, which is
exactly the flake pattern (#634, #632) the repo has spent effort getting out of. The suite runs on
demand: before a release, or either side of a change that claims a performance win, with the table
pasted into the ticket making the claim.

If a gate is ever wanted, gate on allocation rather than time.

## Baseline

The timing tables below are not one run. Apart from the receive path, every row except `ProtobufDrainAll` and
`ProtobufTimeToFirstSample` is the `2a59fd1` run on `main` (the table that filed #697). Those two are the *after* figures
from #699's own before/after run (default job), a separate invocation, copied here rather than
re-measured.

Nothing refreshes these tables automatically. The Benchmarks workflow posts its tables to the run
summary from an `ubuntu-latest` runner, and those numbers do not compare with these. Replace them
with one full run on one machine.

```
BenchmarkDotNet v0.15.8, macOS Tahoe 26.5 (25F71) [Darwin 25.5.0]
Apple M3 Pro, 1 CPU, 12 logical and 12 physical cores
.NET SDK 10.0.203, .NET 10.0.7, Arm64 RyuJIT armv8.0-a
```

**Stream decode** — per frame, 16 analog channels:

| Method | Mean | Allocated |
| --- | ---: | ---: |
| DecodeRawAnalogFrame | 329.8 ns | 1.38 KB |
| DecodeAnalogFloatFrame | 257.7 ns | 1.38 KB |

**Receive path, bytes to samples** — per frame, 16 analog channels:

| Subscriber | Allocated |
| --- | ---: |
| None | 2,258 B |
| SampleReceived | 2,770 B |
| StreamFrameDecoded | 3,210 B |
| StreamSamplesAsync | 3,282 B |

This table is from a later, separate run (`--job short`, December 2026, on top of `f0027ce`, same
machine). It has no times because the machine was busy with other work, which allocation does not
depend on.

**SD-card parsing** — per 10,000-row file, 8 analog channels:

| Method | Mean | Allocated |
| --- | ---: | ---: |
| ProtobufDrainAll | 2,091.4 µs | 13,170 KB |
| ProtobufTimeToFirstSample | 9.4 µs | 263 KB |
| CsvDrainAll | 5,412 µs | 15,212 KB |
| CsvTimeToFirstSample | 1.96 µs | 13.6 KB |
| JsonDrainAll | 7,042 µs | 7,181 KB |
| JsonTimeToFirstSample | 2.10 µs | 9.9 KB |

**Channel scaling** — per sample:

| Method | Mean | Allocated |
| --- | ---: | ---: |
| GetScaledValue | 4.25 ns | – |
| ApplyTransducerScaling | 0.67 ns | – |
| ApplyIdentityScaling | 0.67 ns | – |

The absolute numbers are a property of this machine, not of the library. What travels between
machines is the shape: the ratios between cases, and the allocation figures.

#699 closed #697: the reader yields each frame as it is decoded instead of parsing a whole 64 KB
buffer first, and the configuration pre-scan stops once the clock is known. At `2a59fd1` the
protobuf parser took 1,623 µs and 6,754 KB to hand back its first sample, about 800× CSV. On
#699's run it took 9.4 µs against `CsvTimeToFirstSample`'s 2.0 µs, 4.7× CSV. Draining the whole
file got 2.2× faster as a side effect (4,504.4 µs to 2,091.4 µs on that run): the per-chunk list
and message wrappers are gone.
