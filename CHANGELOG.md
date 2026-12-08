# Changelog

All notable changes to DZMAC are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [1.2.0.0] - 2026-12-08

### Added

- Added a security policy (`SECURITY.md`) documenting vulnerability reporting and supported versions.
- Added regression tests for ObjectListView integration, including model binding, sorting, selection preservation and status checkbox behaviour.
- Added deterministic failure-injection tests for adapter binding, model ownership and rollback.
- Added regression tests for asynchronous adapter operation serialisation and deferred refresh recovery.
- Added runtime architecture verification for both x86 and x64.
- Added standalone executable verification to ensure embedded dependencies load correctly without external assemblies.

### Changed

- Updated ObjectListView to the maintained and modernised dependency revision.
- Consolidated ObjectListView integration and namespace references.
- Serialised asynchronous adapter operations and network adapter refreshes to prevent conflicting operations.
- Deferred adapter refreshes while an adapter operation is in progress.
- Replaced task-based periodic refresh scheduling with timer-based scheduling.
- Standardised application assembly and namespace naming.
- Improved nullable reference type handling throughout the application.
- Simplified internal implementations and removed redundant code.
- Retained .NET Framework 4.8.1 compatibility and single-executable distribution.

### Fixed

- Fixed race conditions between asynchronous adapter operations and adapter list refreshes.
- Fixed potential operation target changes when the selected adapter changes during asynchronous execution.
- Fixed adapter selection preservation across asynchronous operations and grid refreshes.
- Fixed premature disposal of adapter models still referenced by the connections grid.
- Fixed adapter model replacement and binding failure recovery.
- Fixed unbalanced grid update lifecycle when exceptions occur.
- Fixed unintended adapter state mutations through status checkbox interactions.
- Improved adapter administration timeout and cancellation handling.
- Fixed scheduling-dependent failures in adapter administration regression tests.
- Corrected nullable reference handling across application components.

### Security

- Pinned GitHub Actions dependencies to immutable commit hashes to reduce CI/CD supply-chain risks.
- Formalised the vulnerability disclosure process through the repository security policy.

### Build and Testing

- Introduced an explicit Windows x86 and x64 CI test matrix.
- Aligned architecture-specific package restoration, compilation and test execution.
- Enabled CI validation for ObjectListView submodule revision changes.
- Added ObjectListView dependency revision reporting to CI.
- Updated test execution and TRX result reporting.
- Added isolated executable smoke tests and embedded ObjectListView assembly loading verification.
- Removed the ObjectListView project as an explicit solution entry while retaining its project reference.
- Updated release workflow handling to accommodate the revised application assembly naming.

## [1.1.0.0] - 2026-05-07

### Changed

- Replaced the previous ObjectListView dependency with a maintained implementation.

### Fixed

- Corrected MAC address handling involving the `02` octet.

[1.2.0.0]: https://github.com/DeltaZulu-OU/dzmac/compare/v1.1.0.0...master
[1.1.0.0]: https://github.com/DeltaZulu-OU/dzmac/compare/v1.0.1.0...v1.1.0.0