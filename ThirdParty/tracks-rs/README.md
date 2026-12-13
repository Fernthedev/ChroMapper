# tracks-rs for ChroMapper

ChroMapper evaluates Heck point definitions and track animation with [tracks-rs](https://github.com/bsq-ports/tracks-rs). This folder doesn't copy tracks-rs: it links to it.

- **`Cargo.toml` / `src/lib.rs`**: a small crate that depends on tracks-rs at a pinned commit and re-exports its C ABI from a cdylib named `tracks_rs`, the name the managed bindings load.
- **`unity/`**: the Unity package (`dev.totalbs.tracks-rs`) that ChroMapper loads through `Packages/manifest.json`. It contains the managed `TracksRs.dll`, the Unity helpers and the prebuilt native libraries.
- **`build-native.sh`**: builds this crate and copies the result into `unity/Runtime/Plugins`.

**Pinned commit:** [`905db11`](https://github.com/bsq-ports/tracks-rs/commit/905db11ec697a7dffd8f743493585cec5e6789a8) on the `chromapper-integration` branch.

**Shipped libraries:** Linux x64, Windows x64 and Android. There is no macOS library; Mac users build one first. `BUILD.md` at the repo root has the steps for each OS.

## Updating tracks-rs
1. Change `rev` in `Cargo.toml`, and `TRACKS_RS_REV` in `build-native.sh` to match.
2. Run `cargo update -p tracks_rs` so `Cargo.lock` follows the new commit.
3. Rebuild every shipped platform: `./build-native.sh linux-x64 win-x64 android`. Also run `managed` if the C# bindings changed.
4. Commit `Cargo.toml`, `Cargo.lock`, `build-native.sh` and the changed files under `unity/`.
