# Contributing

## Building

You need the .NET 11 SDK. The Reeve SDK packages come from nuget.org.

```bash
dotnet build ReevePluginBt.slnx -c Release
```

Every project targets `net11.0`, so the plugin loads only into a Reeve host on .NET 11. The Reeve SDK version is
set once, as `ReeveSdkVersion` in `Directory.Build.props`. Keep it at or below the oldest Reeve version the
plugin supports: a host refuses a plugin built against a newer SDK than its own. The manifest's
`minSdkVersion` in `reeve-plugin.json` states that floor.

The plugin and the adapter build with the trim and AOT analyzers, and their warnings fail the build. Serialize
JSON through a `JsonSerializerContext` or a `JsonTypeInfo<T>` overload, never the reflection overloads.

### Adapter image

The build context is the repository root:

```bash
docker buildx build -f src/Reeve.Adapters.Bluetooth/Dockerfile --load -t reeve-bluetooth-adapter:dev .
```

The image build writes `/app/THIRD-PARTY-NOTICES.md` and `/usr/share/doc/reeve/OS-PACKAGES.md`, and fails when a
package's licence cannot be reproduced. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

### Plugin package

`reeve-plugindev pack`, from the `Reeve.PluginDev` dotnet tool, publishes the plugin, strips the assemblies the
host provides and writes the release manifest, with the `declared` section the Reeve platform registers the
plugin from, and the layer. For the host BlueZ plugin, set `BluetoothBlueZ=host`
(the plugin type its factory declares) and pass `--manifest reeve-plugin.host.json`; `reeve-plugindev validate`
refuses a manifest whose type differs from the factory's:

```bash
dotnet tool install Reeve.PluginDev --version 1.13.0 --tool-path .reeve-tools
.reeve-tools/reeve-plugindev pack --project src/Reeve.Plugins.Bluetooth/Reeve.Plugins.Bluetooth.csproj \
  --manifest reeve-plugin.json --out pack-out --version 0.0.0-dev --unsigned
```

## Testing

```bash
dotnet test ReevePluginBt.slnx -c Release
sh tools/third-party-notices/test-os-packages.sh
```

The tests need no radio and no running Reeve: the adapter tests run against fakes of BlueZ and an in-process mock
of the workload gateway, and the plugin tests use `Reeve.PluginAuthoring.TestKit`.

### Manifests

The plugin has two manifests, `reeve-plugin.json` (bundled BlueZ) and `reeve-plugin.host.json` (the host's
BlueZ), which must differ only in the deployment's privileges and what follows from them.
`tests/manifest/test_manifests.py` validates both with the backend's parser, renders their Kubernetes and Docker
Compose deployments with `reeve-plugindev deploy render`, and checks the privileges each one gets. It needs
PyYAML:

```bash
python3 -m venv .venv && .venv/bin/pip install --require-hashes -r tests/manifest/requirements.txt
.venv/bin/python tests/manifest/test_manifests.py .reeve-tools/reeve-plugindev
```

### Adapter image

`tests/container/test-adapter-image.sh` runs the image under the privileges Reeve gives each variant and checks
every process's user, capabilities and `no_new_privs` in `/proc/<pid>/status`, what a compromised adapter may
write (`tests/container/compromised-adapter.sh`, mounted over the adapter's binary), the private and host D-Bus
policies, the restart of `bluetoothd`, the migration of a bindkey store root wrote, and the entrypoint's
refusals. A fake `bluetoothd` (`tests/container/dbus_probe.py`) stands in for BlueZ, so it needs Docker but no
radio. It expects a kernel with Landlock; set `REEVE_BT_TEST_ALLOW_NO_LANDLOCK=1` to run it on one without. It builds a probe image (the image plus Python) from `tests/container/Dockerfile.probe`.

```bash
bash tests/container/test-adapter-image.sh reeve-bluetooth-adapter:dev
```

CI runs both, the container tests on amd64 and arm64. What needs a radio is in the hardware checklist of the
release's CHANGELOG section.

## Proposing a change

Open a pull request against `main`. CI builds the solution and runs the tests on amd64 and arm64
runners, builds the adapter image for both architectures, joins them into an OCI image index and packs the plugin
against it. Update the documentation and `CHANGELOG.md` in the same pull request when behaviour,
configuration or the manifest changes.

CodeRabbit reviews a pull request once, when it is opened against `main` or a `release/` branch. Later pushes are not
reviewed automatically: comment `@coderabbitai review` to review the commits since the last review, or
`@coderabbitai full review` to review the whole change again. Renovate's pull requests are skipped. Its settings live
in `.coderabbit.yaml`.

### Which jobs run

The first CI job, `changes`, uses `dorny/paths-filter` to tell which areas a change touches, and every other job waits for it
and runs only when its area changed:

| Output | Jobs | Paths that start it |
|---|---|---|
| `test` | Build and test on both architectures, with the SonarQube Cloud analysis, the `Reeve.Ble.Decoding` pack and the OS notices test | `src/`, `tests/`, `tools/`, `deploy/`, `.github/`, the .NET build files, both manifests |
| `image` | Build the adapter image on both architectures and its container tests, and pack the plugin | `src/`, `tools/`, `tests/container/`, `tests/manifest/`, `deploy/host-bluez/`, `LICENSE`, `.dockerignore`, the .NET build files, both manifests |

The pack job needs the images, so both share one output. A change that touches none of the lists, such as documentation,
`CHANGELOG.md`, `THIRD-PARTY-NOTICES.md` or `renovate.json`, runs no job.

A change to `ci.yml` runs every job. So does a run started by hand and every release: the Release workflow calls `ci.yml` on
a tag, which the workflow treats as a full run, and its `ci` job grants the `changes` job the read permissions it needs. A push
to `main` is compared with the last green run on `main`, so an area changed by a run that was replaced or failed is tested by
the next one; with no usable green run every job runs. No ruleset requires a status check. A job skipped by the filter
reports success, but a skipped matrix job reports one check under its unexpanded name, so a required check on a single leg
would never be reported.

A job that starts reading a new place, such as a new folder, a root file or a file of another job's area, needs that place in
its list in `ci.yml`. When unsure, add the path: an extra run costs minutes, a missed one lets a break through.

The plugin and the adapter share a few wire literals, among them the `__adapterPubKey` and `__bleDiscovery` keys
and the `bluetooth.radio-health` data kind. They are declared on both sides; change them together. The full list
is in [the architecture overview](docs/architecture/README.md#wire-contracts).

## SonarQube Cloud

The `CI` workflow also uploads a SonarQube Cloud analysis when the `SONAR_TOKEN` secret is present. The project uses the
built-in **Sonar way comprehensive** quality profile, and everything else about the analysis lives in
`.github/sonarqube/SonarQube.Analysis.xml`, which the scanner reads through `/s:`: the coverage
settings and the rules the repository turns off. SonarQube Cloud raises only rules scoped to test code in the test
projects.

No method may exceed a cognitive complexity of 15 (S3776). The rule is on in SonarQube Cloud and reports on the pull
request; split the method rather than raising the limit.

| Rule | Why it is off |
|---|---|
| S108 empty block | An empty `catch` of a named exception is the deliberate form here, and the rule asks for a comment, which the code does not carry. Swallowing a generic exception is still caught by S2486. |
| S3267 loop to LINQ | A plain loop is kept where it allocates less; the choice is not a defect. |
| S3358 nested ternary | Style only. |
| S2325 could be static | Duplicates CA1822, which the build already reports. |
| S3265 bitwise on a non-flags enum | External APIs, such as Npgsql's `NpgsqlDbType.Array`, compose values of a non-flags enum by bitwise or; that is their API. |
| S1994 loop counter not in the condition | Flags the `for (var attempt = 1; ; attempt++)` retry form. |
| S3871 exception type not public | Internal exceptions that never leave the assembly are deliberate. |
| S1075 hard-coded path | Flags documented default paths and URIs. |
| S2094 empty class | Flags marker types. |
| S2699 test without an assertion | Tests prove behaviour through awaited signals and shared helpers that the rule does not recognise. |
| S3236 caller information passed explicitly | A guard on a member of an argument passes the argument's name, so `ParamName` names a parameter, as S3928 asks. |
| S6667 exception not passed to the log call | An expected condition, such as a timeout the code waits for or a lost race, is logged as a sentence; its stack trace says nothing. |
| S107 too many parameters | Constructors take their injected dependencies, and internal helpers take the state they work on explicitly. A parameter object made only to lower the count adds a type without making the code clearer. |
| S7679 shell function parameters assigned to locals | shell | Style only; short functions read `$1` directly. |

A rule is turned off here, with its reason in this table, never in the SonarQube Cloud quality profile. A single
finding that is wrong, or one the code keeps on purpose, is marked as a false positive or won't fix in SonarQube Cloud.

## Releasing

A release is a `vX.Y.Z` tag on `main`, with a matching `## [X.Y.Z]` section in `CHANGELOG.md`. The plugin and
the adapter are released together under that tag. The Release workflow:

1. runs CI;
2. builds the adapter image natively on an amd64 and an arm64 runner, joins the two images into one OCI image
   index with `tools/image-index.sh` and records the index digest;
3. stamps that index digest into both plugin manifests, packs the `bluetooth` and `bluetooth-host` plugins, signs
   them with the `REEVE_PLUGIN_SIGNING_KEY` secret (an ML-DSA-65 key in PEM form, signer label `reeve`), refusing a
   key that is not the official publisher key Reeve trusts, and validates each against its factory. That job runs
   in the `release` environment, which holds the secret;
4. pushes each architecture's image by digest and the index to
   `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-adapter` (tags `X.Y.Z`, `X.Y` and `X`, all on the index), the
   `bluetooth` plugin to `ghcr.io/reeve-iot/reeve-plugin-bt:X.Y.Z` and the `bluetooth-host` plugin to
   `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-host:X.Y.Z`, refusing a version that is already published;
5. checks that the three packages pull anonymously, then creates the GitHub Release from the CHANGELOG section.

Nothing is pushed until every build step has passed. A published version is never replaced: to fix a release,
release a new patch version. Packages that ghcr.io creates on a first push are private, so on the first release
the anonymous pull check fails; make the new packages public in the organisation's package settings and use
**Re-run failed jobs**. **Re-run all jobs** would rebuild and be refused as already published.

### Releasing Reeve.Ble.Decoding

The decoding library is released from the same repository under its own tag. Set `ReeveBleDecodingVersion` in
`Directory.Build.props`, add a `## [X.Y.Z]` section to `src/Reeve.Ble.Decoding/CHANGELOG.md`, and push the tag
`ble-decoding/vX.Y.Z` on `main`. The Release Reeve.Ble.Decoding workflow checks that the tag equals the property,
builds and tests the library, packs it, pushes it to nuget.org through trusted publishing in the `nuget`
environment and creates a GitHub Release from the library's changelog section. The plugin's Release workflow
does not run for this tag. CI packs the library on every pull request without pushing it.
