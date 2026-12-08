# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the plugin,
[CONTRIBUTING.md](CONTRIBUTING.md) covers building, testing, pull requests and releases, and
[docs/architecture/README.md](docs/architecture/README.md) describes how it works.

## What this repository is

The Bluetooth Low Energy integration for Reeve, built and released independently of the platform
([reeve-iot/reeve](https://github.com/reeve-iot/reeve)) as two artefacts under one version: an in-process plugin DLL (an
OCI artefact) and a sidecar adapter image that drives a BLE radio through its own bundled BlueZ stack. The adapter's
only connection outside its container is its gateway session, and the plugin learns about devices only from the
adapter's frames. It compiles against the published Reeve SDK packages, never the platform source tree; a
cross-repository problem is fixed by releasing a package or raising a minimum version.

## Build and test

```bash
dotnet build ReevePluginBt.slnx -c Release
dotnet test ReevePluginBt.slnx -c Release
sh tools/third-party-notices/test-os-packages.sh
```

The tests need no radio. Run what your change can reach, not every suite. Image and pack commands are in
[CONTRIBUTING.md](CONTRIBUTING.md#building).

## Rules to read before changing code

[docs/architecture/README.md](docs/architecture/README.md#rules) holds the rules and the [FAQ](docs/faq.md) the radio
and BlueZ traps.  The wire literals shared by adapter and plugin ([wire
contracts](docs/architecture/README.md#wire-contracts)) change together, and `AssemblyName` must equal `dllAssetName` in
`reeve-plugin.json`.

`<ReeveSdkVersion>` in `Directory.Build.props` is the single SDK pin and stays at or below the oldest host the plugin
supports; `minSdkVersion` in `reeve-plugin.json` states that floor and `PLUGINDEV_VERSION` in the workflows moves on
its own, with the `Reeve.PluginDev` release the plugins are packed with, whose `pack` writes the manifest's `declared`
section a Reeve host registers a native plugin from. The adapter is published as Native AOT and talks to BlueZ through
`Tmds.DBus.Protocol`, with proxies generated at build time from `src/Reeve.Adapters.Bluetooth/BlueZ/bluez.xml`; a D-Bus
library that builds proxies at run time cannot be used, and a bump of `Tmds.DBus.Protocol` needs a run against a real
radio. Plugin and adapter build with the trim and AOT analyzers, so serialize through a `JsonSerializerContext`, never
the reflection overloads, and widen adapter telemetry with `ProtocolValues` before it is published. Keep
`<EnableDynamicLoading>true</EnableDynamicLoading>` on the plugin project. `src/Reeve.Ble.Decoding` is also published as a
NuGet package, with its own version and tag; [CONTRIBUTING.md](CONTRIBUTING.md#releasing-reevebledecoding) describes it.

## Engineering principles

Refuse rare cases instead of building mechanisms for them. The code does not have to survive every misuse: whoever
sets out to break an installation will manage it, and what matters is that the damage is noticed early and named in
plain words. Before adding a fallback, recovery path, retry, second check, compatibility shim or tolerant reader, ask
how often the case really occurs. If it is extremely rare, or only hand-crafted input reaches it, detect it, refuse it
with a clear error that says what the operator can do, and document the refusal. Stopping is a valid outcome; the
system does not have to recover from everything. When the choice is between a cheap detection with a refusal and heavy
machinery or a hopeful rescue, choose the refusal.

Source code carries no comments. Do not add any, including the explanatory comments a generated change tends to carry:
names, types and tests carry the meaning, and the documentation carries what code cannot show. The exceptions are tool
and compiler directives, doc comments on the public API of published packages, and licence headers of vendored files.

When review finds a serious defect, fix its cause and every other place that relies on the same assumption, not only the
line that showed it. When a plan disagrees with the code, the code wins.

Never claim a build or a test passed without the output that shows it. If you could not run something, say so.

## Tests

A test proves behaviour, never a value: assert what the code does, not that a constant holds its literal or that a file
contains a line. Never write a test that reads source or project files and matches a pattern. No fixed sleeps and no
wall-clock assertions; use fake time or an awaited signal. Tests use xUnit v3 and AwesomeAssertions, and the adapter
tests run against fakes of BlueZ and the mock workload gateway from `Reeve.Adapters.Protocol.MockGateway`.

## Documentation

Update the documentation a change affects in the same pull request. Describe the system as it is now, without history.
Use no internal hostnames, private addresses, home paths or credentials, in docs or anywhere else in a diff. Do not
commit plans, task lists, notes or scratch files.

## Pull requests

Open a pull request against `main` when the branch is finished and its tests pass. Use Conventional Commits and push
follow-up commits rather than force-pushing during review. Leave the Claude Code session link out of pull request
descriptions, comments and reviews, and end a description written by Claude with:

`🤖 Generated with [Claude Code](https://claude.com/claude-code)`
