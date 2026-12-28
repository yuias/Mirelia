# Mirelia

A desktop music library and player.

Tracks live in a SQLite library with a text query DSL driving smart playlists,
and sync copies playlists to a folder or to a phone over MTP. The app, library
and query engine are C# 14 on .NET 10 with Avalonia; the audio engine is Rust
behind a C ABI.

![Mirelia's main window in the album layout, with the playlists on the left and the queue on the right](docs/images/main-window.png)

## Platform support

Windows and macOS. Playback uses WASAPI on Windows and CoreAudio on macOS, both
with a shared mode and an exclusive mode (WASAPI exclusive, CoreAudio hog mode).
MTP sync and DSP plugins (the r8brain resampler) are Windows-only: MTP drives
the Windows Portable Devices interfaces directly, and the plugin loader has no
macOS branch yet.

## Install

Archives are on the [releases page](https://github.com/yuias/Mirelia/releases):

- **Windows (x64):** extract the `.zip` and run `Mirelia.App.exe`. It needs the
  .NET 10 runtime and the Visual C++ 2015-2022 redistributable.
- **macOS (Apple silicon):** open the `.dmg` and drag the app into Applications.
  The app is unsigned, so Gatekeeper stops a downloaded copy.

Not every release carries both. The packaging routes below build the same
archive, or an MSIX, from a checkout.

## Requirements

- .NET SDK 10
- Rust (stable)
- CMake — only to run the ABI conformance suite
- Windows 10/11 SDK — only to build an MSIX

On macOS, `brew install dotnet@10` provides the SDK. The formula is keg-only, so
put `/opt/homebrew/opt/dotnet@10/bin` on `PATH` and set `DOTNET_ROOT` to
`/opt/homebrew/opt/dotnet@10/libexec`.

## Build

The native backend first, then the solution:

```sh
cargo build --release --manifest-path native/audio-core-rs/Cargo.toml
dotnet build Mirelia.slnx
```

`dotnet run` needs no copy step: the bridge probes
`native/audio-core-rs/target/{debug,release}` when the library is not next to
the executable. `MIRELIA_AUDIO_CORE` overrides the path outright.

## Run

```sh
dotnet run --project src/Mirelia.App
```

The library is `library.db` in `%APPDATA%/Mirelia` on Windows and in
`~/Library/Application Support/Mirelia` on macOS (`MIRELIA_DB` overrides it,
File ▸ Open Library… switches it).

There is also a headless CLI covering scanning, queries, playlists, export and
ReplayGain:

```sh
dotnet run --project src/Mirelia.Cli -- --help
```

## Importing from MusicBee

One-way migration off MusicBee: tracks, ratings, play counts, dates, static
playlists with their folder tree, and auto-playlists translated into the query
DSL. It is CLI only — the app has no import command.

The import reads MusicBee's `iTunes Music Library.xml` export, so **that export
has to be enabled in MusicBee** before it can run, and it takes auto-playlist
rules from the `.xautopf` files beside it.

```sh
dotnet run --project src/Mirelia.Cli -- import musicbee "<MusicBee library folder>"

# from an installed package, where the CLI is on PATH under its alias
mirelia-cli import musicbee "<MusicBee library folder>"
```

Flags, what happens on a re-run, and which rules the DSL cannot express are in
[docs/musicbee-import.md](docs/musicbee-import.md).

## Tests

```sh
cargo clippy --manifest-path native/audio-core-rs/Cargo.toml --all-targets -- -D warnings
cargo test --manifest-path native/audio-core-rs/Cargo.toml
dotnet build Mirelia.slnx -warnaserror
dotnet test Mirelia.slnx --no-build
```

If you touched the FFI, also run the ABI conformance suite:

```sh
cmake -S native/tests/abi-conformance -B build/conformance
cmake --build build/conformance --config Release
build/conformance/Release/abi-conformance.exe \
  native/audio-core-rs/target/release/audio_core_rs.dll tests/fixtures
```

Pull requests run the lint, formatting and test checks on Linux only, which lints
the Windows and macOS code without running it. The tests run on Windows and macOS
after a merge to `main`, and on pull requests that change the output backends, the
C ABI crate or a plugin. To run them on any other branch:

```sh
gh workflow run platform-tests.yml --ref <branch>
```

## Packaging

An archive for the host platform with the app, the CLI and the native backend.
On Windows it also carries the r8brain sample resampler plugin and is
framework-dependent, so the target machine needs the .NET runtime. On macOS it
is a disk image holding a self-contained `Mirelia.app`, with the CLI at
`Mirelia.app/Contents/MacOS/mirelia-cli`:

```sh
dotnet run scripts/package.cs
```

On Windows the script also builds the plugin with clang, CMake and Ninja, so run
it from the developer environment described under "Building C and C++ on
Windows" in [AGENTS.md](AGENTS.md). Configuring the plugin fetches the r8brain
source, which needs network access. `--skip-native` reuses the backend and the
plugin already built and needs neither.

Writes `artifacts/Mirelia-<version>-<githash>-<rid>.zip`, or `.dmg` on macOS. The
app and image are unsigned, so a copy downloaded on another Mac is stopped by
Gatekeeper; one built on the same Mac opens normally. On Windows the archive also
needs the Visual C++ 2015-2022 redistributable, because the Rust audio backend
links `VCRUNTIME140.dll` dynamically. The MSIX covers this with a framework
package instead.

An MSIX for the Microsoft Store, self-contained and unsigned, Windows only:

```sh
dotnet run scripts/package-msix.cs
```

Writes `artifacts/Mirelia-<version>.msix`. The identity values come from Partner
Center and are read from the untracked `packaging/msix/identity.json` or from
flags; see [docs/msix-packaging.md](docs/msix-packaging.md) for those, for the
`runFullTrust` justification, and for how a packaged install treats the library
file.

### Releasing

Set `<Version>` in `Directory.Build.props`, merge it, then push a tag with the same
version and no prefix (`0.2.0`). The release workflow packages Windows and macOS
and drafts a GitHub release with both archives attached; publish the draft by hand.
It stops if the tag and `<Version>` differ. To try the packaging without a tag:

```sh
gh workflow run release.yml
```

## Docs

| | |
|---|---|
| [docs/query-dsl.md](docs/query-dsl.md) | Smart-playlist query language |
| [docs/schema.md](docs/schema.md) | Library database schema |
| [docs/audio-abi.md](docs/audio-abi.md) | Managed ↔ native audio ABI |
| [docs/sync-protocol.md](docs/sync-protocol.md) | Device sync |
| [docs/musicbee-import.md](docs/musicbee-import.md) | MusicBee migration |
| [docs/msix-packaging.md](docs/msix-packaging.md) | Microsoft Store packaging |
| [docs/adr/](docs/adr/) | Architecture decisions |

## License

MIT. See [LICENSE](LICENSE).

Mirelia ships third-party components under their own licenses, including
TagLib# (LGPL-2.1) and the Symphonia decoders (MPL-2.0). See
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), which both packaging routes
include in what they produce.
