## Next release

Fixes for problems found by building a realistic application with five services on StoveDotnet 0.3.0.

### Added

- **`RunningTimeProvider`**, a test clock that runs with real time and can still jump ahead with `Advance`. A plain
  `FakeTimeProvider` also freezes the HTTP retries and timeouts of an application that uses the .NET resilience handlers.
- `IStoveKafkaAsyncSerde.DescribeAsync` lets a custom Kafka format provide readable text for failure reports. It is
  optional.

### Changed behaviour

- **Repeated calls appear once in trace trees.** Identical sibling spans are printed as one line with a count and the range
  of their durations, so a test that polls no longer fills its report. Trees are cut after 300 lines, followed by the
  failed spans that were left out. This also applies to `RenderTree()`; `Spans()` still returns everything.
- **Kafka reports show Avro values as JSON.** Secrets in them are now redacted by field name. Keys and values that are
  not text are shown by their size instead of as raw bytes.

### Fixed

- The Azure Service Bus module removes the emulator's SQL Server container and network when Stove is disposed. Before,
  they stayed until Testcontainers' cleanup container removed them, or forever where that is disabled.
