# Build guide

ChroMapper is developed with Unity **6000.3.13f1** in C#.

This GitHub repository comes with the assets and scripts you need to easily open it up in Unity, no dependency bullshit required.

## Development Environment Setup
* Clone the project from GitHub to your local work folder.
* Download and install [Unity Hub](https://unity3d.com/get-unity/download).
* Activate your license within Unity Hub. Most people should be eligible for a free Personal license.
* Use Unity's [build archive](https://unity.com/releases/editor/archive) to locate and install ChroMapper's version of Unity (see above).
* Add the project in the "Projects" section. Select your main folder you cloned from GitHub.
* Open the project. Project dependencies should download automatically.

## Running the project
* Open scene `00 Bootup` from the Project window before running or building.
  * Hitting the **Play button** in Unity on this scene will launch ChroMapper directly in the editor — much faster to iterate than a full build.
* Select "File" -> "Build and Run" within Unity for a standalone build.
  * It is recommended to always build with Mono; building with IL2CPP will cause issues in areas that utilize [Harmony](https://github.com/pardeike/Harmony) patches, including post processing and input.
* Most errors, including "Missing Project ID" and "Discord RPC error", can be ignored.

## Building the tracks-rs native library

Noodle and Chroma animation runs on [tracks-rs](https://github.com/bsq-ports/tracks-rs), a native Rust library. `ThirdParty/tracks-rs` holds a small crate that links tracks-rs at a pinned commit, plus the Unity package (`ThirdParty/tracks-rs/unity`) that Unity loads. See `ThirdParty/tracks-rs/README.md`.

The repository ships prebuilt libraries for **Linux x64**, **Windows x64** and **Android**. **macOS** has no prebuilt library: build it yourself before opening the project on a Mac, or animation code throws `DllNotFoundException`. Rebuild on Windows or Linux only if you change the pinned tracks-rs commit.

Close the Unity Editor before rebuilding. The Editor keeps the loaded library open, and on Windows the copy fails while it's locked.

### Prerequisites (all platforms)
* [Rust](https://rustup.rs/) through `rustup`. The stable toolchain is selected by `rust-toolchain.toml`.
* Git and internet access: Cargo downloads tracks-rs from GitHub, plus the crates it uses.

### macOS (Apple Silicon or Intel)
1. Install the Xcode command line tools: `xcode-select --install`.
2. Build a universal (arm64 + x86_64) `libtracks_rs.dylib`, which also writes its Unity `.meta`:
   ```bash
   cd ThirdParty/tracks-rs
   ./build-native.sh macos
   ```
   The script adds the `aarch64-apple-darwin` and `x86_64-apple-darwin` Rust targets if they're missing.
3. Check that `ThirdParty/tracks-rs/unity/Runtime/Plugins/macOS/libtracks_rs.dylib` and its `.meta` exist, then open the project.

If macOS blocks the library ("cannot be opened because the developer cannot be verified"), remove the quarantine flag: `xattr -dr com.apple.quarantine ThirdParty/tracks-rs/unity/Runtime/Plugins/macOS`.

### Windows x64
1. Install the [Visual Studio Build Tools](https://visualstudio.microsoft.com/visual-cpp-build-tools/) with the **Desktop development with C++** workload. Rust's MSVC toolchain needs its linker.
2. With [Git for Windows](https://git-scm.com/download/win) installed, run this from **Git Bash**:
   ```bash
   cd ThirdParty/tracks-rs
   ./build-native.sh win-x64
   ```
   Without Git Bash, build and copy by hand from PowerShell:
   ```powershell
   cd ThirdParty\tracks-rs
   rustup target add x86_64-pc-windows-msvc
   cargo build --release --target x86_64-pc-windows-msvc
   Copy-Item target\x86_64-pc-windows-msvc\release\tracks_rs.dll unity\Runtime\Plugins\Windows\x86_64\tracks_rs.dll
   ```
   The existing `.meta` stays valid, since the file name doesn't change.

### Linux x64
```bash
cd ThirdParty/tracks-rs
./build-native.sh linux-x64          # add win-x64 to cross-compile with mingw-w64
```

### Rebuilding the managed bindings
`./build-native.sh managed` checks out the C# bindings at the pinned commit and rebuilds `unity/Runtime/Managed/TracksRs.dll`. It needs the [.NET SDK](https://dotnet.microsoft.com/download) (8 or later). Run it only after changing the pinned commit.

## Localizing UI text and tooltips

All user-facing ChroMapper text should use Unity Localization rather than a literal string.

### Add a string-table entry

1. In the Unity Project window, open the **base table asset** in `Assets/Locales` for the relevant area—for example, open `Mapper.asset`, not a locale-specific file such as `Mapper_en.asset` or `Mapper_de.asset`.
2. Use the Unity Localization table editor to add a descriptive, dot-separated key and its English text.
3. Provide that English text in every locale column as a fallback. Missing entries produce localization errors for users of that language; translators can replace the fallback later.

Do not hand-edit the generated locale-specific `.asset` files. Manage the table through the base asset's editor UI so Unity keeps the collection in sync.

### Wire the text into the UI

For a `TextMeshProUGUI` object in a scene or prefab, add a `LocalizeStringEvent` component and select the table and key you added. The component refreshes the text when the active locale changes.

For an existing `Tooltip` component, set its `LocalizedTooltip` field to the table and key instead of using `TooltipOverride`. The tooltip component resolves that `LocalizedString` when it is shown, and then appends any configured hotkey hint.

For UI created in code, fetch the string with `LocalizationSettings.StringDatabase.GetLocalizedString(table, key)` or use an existing localized helper such as `ButtonComponent.WithLabel(table, key)`. Keep the table/key in the same collection that owns the surrounding UI strings.

## Environment Branch Setup

> Make sure scene `00 Bootup` is open in the Unity editor before running the steps below.

1. Extract the environment assets ZIP (usually from Discord) to `_Scenes/Environments/Data`
2. In Unity, run `Environment/Populate Build Data`
3. In Unity, run `Environment/Create All from Data` (this may take a while and may show some errors, which is fine)
4. In Unity, run `Environment/Update Environment List` (registers scenes and color schemes in `EnvironmentListSO`)
5. Never commit scenes and materials until final commit

## Contributing
Please follow the [Contributing guidelines](CONTRIBUTING.md) as you are making contributions to ChroMapper.
