# RRAdapter integration checks

A dependency-free console regression suite for `Factograph.Data` and `Polar.DB`.
It creates a unique temporary `rr:` database, tests FOG loading, primary-key lookup,
name/word/inverse indexes, updates, tombstones and repeated reopen, then deletes that
one temporary directory. It never uses the application's real cassette paths.

Run from the repository root with the .NET 10 runtime:

```sh
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release
```

This repository intentionally does not test binary compatibility between old
Polar.DB 2.1.0 and the current 3.1.1. Internal database-file tests belong to
the Polar.DB repository; this suite checks Factoria-level contracts.

The test runner targets .NET 10 and requires no runtime roll-forward.

## Larger dataset and abrupt-process-stop regression (stage 3)

Build the console project, then run the complete isolated scenario:

```sh
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- stage3-all 12000
```

The runner creates its own uniquely named database below the test-only temporary
folder and removes it afterward. It loads 12,000 synthetic FOG records, reopens
and updates 10% of them, and checks names, words and inverse links again. It then
launches a child process, appends 100 flushed updates, forcibly terminates that
process *without* calling `RRAdapter.Close()`, and verifies recovery on two opens.
The crash test covers abrupt termination **after successful Flush**, not power loss,
corruption mid-write, multiple writers, or durability of unflushed operations.

The compiled runner is at `tests/RRAdapter.Integration/bin/Release/net10.0/RRAdapter.Integration.dll`.
The runner never reads the application's configured production cassette paths.

The GitHub Actions fast workflow runs the small RRAdapter regression.
The extended workflow runs Stage 3 and Stage 4 (real killed-child recovery)
nightly and by manual dispatch; see [the test overview](../README.md).
