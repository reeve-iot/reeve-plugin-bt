# Third-party notices

The Reeve Bluetooth LE integration is under the MIT licence in [LICENSE](LICENSE).

Each release artifact carries the notices of the third-party works it redistributes:

| Artifact | Notices |
|---|---|
| Adapter image | `/app/THIRD-PARTY-NOTICES.md` lists the NuGet packages in the adapter, each with its version and licence, and every licence or notice text they carry. `/usr/share/doc/reeve/OS-PACKAGES.md` lists every operating system package in the image, base image included, with its binary and source versions, a written offer for the source code, the copyright files and the common licence texts. The image also carries this project's licence at `/usr/share/licenses/reeve/LICENSE` and the label `org.opencontainers.image.licenses="MIT"`. |
| Plugin OCI artifact | None. Its layer holds only Reeve assemblies; everything else it uses is provided by the Reeve host. |

The NuGet notices are written during `dotnet publish` by
[tools/third-party-notices/ThirdPartyNotices.targets](tools/third-party-notices/ThirdPartyNotices.targets), which a
project enables with `<ReeveThirdPartyNotices>publish</ReeveThirdPartyNotices>`. Reeve's own packages (`Reeve.*`)
are not listed. The build fails when a shipped package carries no licence text and states no licence the
generator has a text for, or states a licence that requires a copyright notice (MIT, BSD-2-Clause, BSD-3-Clause,
ISC) and gives no copyright. Such a package gets its licence or copyright declared by hand as a
`ReeveThirdPartyPackageLicence` item in the targets file, with the licence text of its upstream release in
[tools/third-party-notices/licenses](tools/third-party-notices/licenses). `Tmds.DBus.Protocol` is declared there, because
its package names its authors but not the copyright notice of its licence.

The operating system notices are written by
[tools/third-party-notices/os-packages.sh](tools/third-party-notices/os-packages.sh), which the image build runs
right after `apt-get install`, the last step that changes packages. The build fails when the package list is
empty or a package has no `/usr/share/doc/<package>/copyright` file.

Several of those packages are under the GPL or LGPL. They are separate programs and libraries that run alongside
the adapter (the bundled `bluetoothd` and `dbus-daemon`), are not linked into Reeve's code, and ship unmodified.
The written offer in the image is this project's: for at least three years after the last distribution of an
image version, it provides the corresponding source of those packages at the exact versions listed, on request
through this repository's issue tracker. The distribution's source pages are listed for convenience.
[tools/third-party-notices/test-os-packages.sh](tools/third-party-notices/test-os-packages.sh) tests the script and
runs in CI.
