# Replace the point definition and animation engine with tracks-rs

ChroMapper's own implementation of Heck point definitions, AnimateTrack, AssignPathAnimation and base providers is removed. Native [tracks-rs](https://github.com/bsq-ports/tracks-rs) now evaluates them through its .NET and Unity bindings. ChroMapper keeps only the Unity-side work: transforms, materials, fog and tube bloom. Native calls are batched per frame.

Branches: ChroMapper `tracks-rs-animation`, tracks-rs `chromapper-integration` (from `origin/main` at `edc5291`). Nothing is committed yet.

## Status

- **Compiles.** `dotnet build Tests.csproj` (Unity's generated projects, so Main and Tests) gives 0 errors, and `dotnet format style` reports nothing in the changed files. The open Unity Editor hasn't recompiled since the tests were ported.
- **Tests not run** (deferred on request).
- tracks-rs: `cargo build`, `cargo test` (including the new `ffi_holder_batch` tests), `dotnet build` for all three targets and the smoke tests pass. Clippy and the Android build were skipped on request.

## How it works

### Structure and event flow

Solid arrows are calls, dashed arrows are ownership. Everything in the `tracks-rs (native)` box is Rust behind the .NET bindings.

```mermaid
flowchart LR
    subgraph Input["Map data"]
        CE["BaseCustomEvent<br/>AnimateTrack / AssignPathAnimation"]
        AC["BaseCustomEvent<br/>AnimateComponent"]
        OBJ["BaseGrid object<br/>own 'animation' field"]
        BPM["BPM changes"]
    end

    subgraph CM["ChroMapper"]
        CEG["CustomEventGridContainer<br/>map load: BeginBulk / CommitBulk<br/>edits: Add / Remove"]
        TM["TracksManager"]
        HOST["TracksRuntimeHost<br/>(one per editor session)"]
        COMP["AnimationEventCompiler<br/>key → PropertyNames<br/>start = SongBpmTime<br/>duration × songBpm / bpmAtStart"]
        FEED["BaseProviderFeeder<br/>head, song time, NJS, colors"]
        SYS["TracksSystem<br/>the only per-frame driver"]
        TA["TrackAnimator<br/>(per track)"]
        OA["ObjectAnimator<br/>(per object)"]
        CACHE["ObjectAnimationCache"]
        FOG["FogAnimator / TubeBloomAnimator"]
        CAT["ComponentAnimationTimeline<br/>Chroma rules, stays in CM"]
    end

    subgraph RS["tracks-rs (native)"]
        CTX["BaseProviderContext<br/>base values + smoothing"]
        TL["TimelineCoroutineManager<br/>seekable, 60 BPM:<br/>1 song-BPM beat = 1 s"]
        HOLD["TracksHolder<br/>tracks, values, paths"]
        PPM["PathPropertiesMap"]
    end

    CE --> CEG --> COMP
    COMP -- "parse points" --> CTX
    COMP -- "EventData (bulk AddEvents)" --> TL
    BPM --> TM -- "RefreshTiming: re-add in file order" --> COMP
    AC --> FOG --> CAT
    CAT -. "FloatPointDefinition" .-> CTX
    OBJ --> CACHE -- "parse once" --> PPM

    TM -. owns .-> HOST
    TM -. creates .-> SYS
    HOST -. owns .-> COMP
    HOST -. owns .-> FEED
    HOST -. "owns (recreated on map load)" .-> CTX
    HOST -. owns .-> TL
    HOST -. owns .-> HOLD
    TM -. "one per track" .-> TA
    TA -- "CachedChildren" --> OA
```

### One frame

`TracksSystem` runs at `[DefaultExecutionOrder(-50)]`. Each native step is one call for the whole map, not one per track or object.

```mermaid
sequenceDiagram
    autonumber
    participant SYS as TracksSystem.Update
    participant HOST as TracksRuntimeHost
    participant CTX as BaseProviderContext
    participant TL as TimelineCoroutineManager
    participant HOLD as TracksHolder
    participant TA as TrackAnimator (each)
    participant DRV as Fog / TubeBloom (ITracksDriven)
    participant OA as ObjectAnimator (each)

    SYS->>HOST: Tick(deltaTime)
    HOST->>CTX: Update(dt): advance smoothed bases
    SYS->>HOST: Apply(atsc.CurrentSongBpmTime)
    HOST->>CTX: Bases.Write: one SetValues batch
    HOST->>TL: Apply(songBpmTime, ctx, holder)
    TL->>HOLD: write active event values, unset the rest
    SYS->>HOLD: GetValues(all track keys): one call
    SYS->>TA: ReceiveValues
    TA->>OA: Push: position, rotation, scale, color, dissolve...
    SYS->>DRV: TracksTick(songBpmTime)
    DRV->>DRV: ComponentAnimationTimeline.Evaluate → material / fog
    loop every enabled ObjectAnimator
        SYS->>OA: WritePathQueries (track key + normalized lifetime)
    end
    SYS->>HOLD: GetPathValues(all queries): one call
    SYS->>CTX: PathPropertiesMap.GetValues(all own animations): one call
    OA->>OA: LateUpdate: ApplyPathAnimation, combine track + own paths, apply transform
```

While the song is stopped, a seek (`Atsc.OnTimeChangedEarly`) runs steps 3–9 immediately (track values only; paths update on the next frame), so the scrubbed frame shows the new values before it renders.

## tracks-rs changes

### Native (Rust FFI)
- `tracks_holder_get_properties_values_batch(holder, keys, len, out)`: reads the current values of many tracks by key in one call.
- `tracks_holder_get_path_properties_values_batch(holder, queries, len, ctx, out)` with `CPathQuery { track_key, time }`: samples the path animation of many (track, time) pairs in one call.
- `timeline_add_events(manager, bpm, events, len, out_ids)`: adds many events in one call. A null entry gets an invalid id.
- `CPropertiesValues::from_map` and `CPathPropertiesValues::from_map` are now `pub(crate)` for the batch functions.
- All new entry points go through the panic guard. Tests are in `tests/ffi_holder_batch.rs`.

### .NET bindings
- New `netstandard2.1` target, next to `netstandard2.0` and `net10.0`, so Unity gets `Span<T>` APIs without System.Memory. Preprocessor checks changed from `NETSTANDARD2_0` to `NETSTANDARD` where they apply to both.
- New `HolderBatches.cs`:
  - `PathQuery(TrackKey, float)`
  - `TracksHolder.GetValues(keys, results)` and `TracksHolder.GetPathValues(queries, results, ctx)`
  - `TimelineCoroutineManager.AddEvents(bpm, events, ids)`
  - Span overloads of `Track.GetPathValues`, `PathPropertiesMap.GetValues` and `InterpolateBatch` for the four point definition types (array overloads kept)
- `Easings.TryParse(string, out Easing)` reads Heck easing names such as `easeInOutBack`. It rejects names that don't start with a letter.
- Smoke tests for each new API.
- `build-native.sh` copies the `netstandard2.1` DLL into the Unity package. The package now needs Unity `2021.2`. `CHANGELOG.md` lists the additions.

## ChroMapper changes

### Removed
`PointDefinition.cs` (including `PointDataParsers`, `PointModifier` and `StaticValues`), `PointDataInterpolator.cs`, `PointDefinitionInterpolation.cs`, `AnimateProperty.cs`, `AnimationDefinitionOrdering.cs`, `BaseProviderManager.cs` and `ObjectPathAnimationRegistry.cs`, with their `.meta` files. About 2,000 lines.

### New: `Assets/__Scripts/Beatmap/Animations/Tracks/` (namespace `Beatmap.Animations.Tracks`)
| File | Purpose |
| --- | --- |
| `TracksRuntimeHost` | Owns the native context, the track holder and one event timeline, plus a name → track key and index map. It converts event durations to song-BPM beats. It is disposed on scene teardown, `Application.quitting` and editor assembly reload. |
| `TracksSystem` | The only per-frame driver (`[DefaultExecutionOrder(-50)]`). Each frame it writes base values, applies the timeline at the current song-BPM beat and reads every track's values in one native call, then hands them to each `TrackAnimator`. It ticks fog and tube bloom, and samples every registered object's path in one native call (plus one for objects' own `animation` maps). It re-evaluates at once on a seek while stopped. Every stage has a profiler marker, and the buffers are reused every frame. |
| `AnimationEventCompiler` | Turns AnimateTrack and AssignPathAnimation events into one native event per (track, property), timed in song-BPM beats. It resolves named point definitions, logs parse failures with the event's context, and treats `null` values as "clear the property". It keeps event ids so edits can remove and re-add events, and re-times every event (in original order) on BPM edits. It records whether each property was set with a V2 or V3 key, and keeps value timing for transform anchor lookups. At map load it adds events in bulk. |
| `AnimationPropertyMap` | Maps V2 and V3 property keys to tracks-rs property names and value types, and maps them back to keys when a removed property must be restored. |
| `BaseProviderFeeder` | Writes base values into one batch: head transform, song time and length, NJS, jump offset and distance, and scheme colors. Constant values are written once. |
| `ComponentAnimationTimeline` | Float timeline for AnimateComponent (fog, tube bloom) and V2 fog keys, on song-BPM beats and re-timed on BPM edits. tracks-rs parses and samples the points; the timing follows Chroma's `AnimateComponent`: the last started event wins, the start shows the event's own first point, there is no repeat, and `null` stops the animation and holds the current value. V2 fog keys come from AnimateTrack and keep its repeats. |
| `ObjectAnimationCache` | An object's own `animation` field parsed into a native map. It is cached on the object and rebuilt when the field or the loaded map changes. |

### Changed
- **`TrackAnimator`**: no per-key properties or `Update`. It holds its track state, receives values from `TracksSystem` and pushes them to its children with the old rules:
  - V2 `_position` offsets every target in lane units; V3 `position` places transforms only.
  - V2 `_rotation` turns every target; V3 `rotation` turns transforms only.
  - Color isn't applied to transforms.
  - When the `time` override ends, objects return to the song clock.

  New helpers: `TryRead`, `HasProperty` and `GetTransformAnchorTime`.
- **`ObjectAnimator`**:
  - Tracks come from `customData.track`. Path values come from the batch, or from a sample of just this object when it updates outside the batch (attach, edits). An object's own animation overrides its tracks' path for the same property.
  - Track-parent matrices, environment Z lookups and geometry anchoring read values through the timeline at any song-BPM beat.
  - The value accumulator holds up to 8 values (was 4).
- **`FogAnimator` / `TubeBloomAnimator`**: use `ComponentAnimationTimeline` and are ticked by `TracksSystem` at the song-BPM beat. They have no `Update`. V2 `AssignFogTrack` assignments compare on the events' song-BPM beats.
- **`TracksManager`**: creates the host and `TracksSystem` in `Awake` and disposes them in `OnDestroy`. Map reset calls `ResetForMapLoad`, and BPM changes re-time every animation event.
- **`CustomEventGridContainer`**: AnimateTrack and AssignPathAnimation events go through the compiler. Map load adds events in bulk, and path refreshes are deferred to the end of loading.
- **`ObstacleGridContainer`**: the `time` lookup reads through the track at the song-BPM beat (`-1` before the first event, as before).
- **`LightPairRotationEffect`**: the environment Z sampler takes the callback's song-BPM beat directly instead of converting it to a JSON beat.
- **`MapLoader`**: dropped the path-animation preparation pass. The cache is built on first attach instead.
- **`BaseGrid`, `BeatmapRuntimeContext`, `BeatmapLogContext`**: small call-site updates. `AnimationLogContext` now takes `(source, property, points)`.
- **`Main.asmdef`** references `TracksRs.Unity`. **`Packages/manifest.json`** adds `dev.totalbs.tracks-rs` from `file:../ThirdParty/tracks-rs/unity` (`packages-lock.json` changes with it). `ThirdParty/tracks-rs` is a small crate that links tracks-rs at commit `df5ed89` (branch `chromapper-integration` on bsq-ports/tracks-rs) and builds the native library into that Unity package; see its `README.md`. `BUILD.md` explains how to build the native library on macOS, Windows and Linux.

### Design notes
- **One clock, like Heck.** Every event (AnimateTrack, AssignPathAnimation, AnimateComponent) runs on song time, here the song-BPM beat. The old code ran AnimateTrack and AnimateComponent on JSON beats, which drifted from Heck after any BPM change. The timeline runs at 60 BPM, so one song-BPM beat is one timeline second. Base `baseSongTime` is real seconds.
- **Durations follow Heck:** `duration × songBpm / bpmAtStart` song-BPM beats. Heck converts the duration with the BPM current when the event's callback is evaluated, which is at its start. A BPM change inside an event doesn't stretch it. The old path code integrated across BPM changes instead.
- **V2/V3 key spelling** changes how a value applies (lane units, which targets), so each track records the spelling per property.
- **Map load starts a fresh `BaseProviderContext`,** so smoothed bases (`.s` suffixes) start from zero like a new Heck level. Code reads `host.Context` when it needs it instead of keeping a reference.
- **Known deviations from Heck** are tracked in [bsq-ports/tracks-rs#16](https://github.com/bsq-ports/tracks-rs/issues/16): a point with one number too few parses as a dynamic point, and the seekable timeline keeps evaluating base providers after an event ends.
- **Code style:** no `?.` on Unity objects (UNT0008), camelCase non-public fields, namespaces that match folders.

## Tests
- `Tests.asmdef` references `TracksRs.Unity` and `TracksRs.dll`.
- `Tests/Infrastructure/TrackValueReader.cs` reads track and path values by map key (`"_position"`, `"position"`) through the runtime.
- Ported: `ParadigmMapParityTest`, `WorldCavesInEnvironmentTest`, `SameTimeEventOrderTest` (the internal definition-order check is gone; the value checks cover file order), `AdditionalAnimationParityTest`, `AnimationPropertyVersionParityTest`, `PointDefinitionParityTest` and `PointDefinitionBaseProviderTest` (on tracks-rs point definitions), and `AnimatePropertyScrubTest` (on a standalone `TimelineCoroutineManager`).
- `MalformedPointValueCountIsLoggedAndSkipped` is `[Ignore]`d until tracks-rs#16 is decided, because tracks-rs accepts that point.
- The null-erase test now checks that the value is cleared after the `null` event, not that the property is missing, since the null event is recorded.
- To add: EditMode tests for the compiler, `ComponentAnimationTimeline`, and zero GC allocation per frame in `TracksSystem`.

## Before merging
- Run the EditMode suite.
- Once `chromapper-integration` is merged into tracks-rs `main`, point `ThirdParty/tracks-rs` at the merge commit (see its `README.md`).
- Run clippy and build Android for tracks-rs.
- Check scrubbing, playback and editing on Noodle/Chroma maps against `master`, and check the profiler.

### Checklist
- [x] The proposed code conforms to the code styling and guidelines set by the project's `.editorconfig` file. *(Not yet checked by the analyzers, since it hasn't compiled.)*
- [ ] The proposed code is platform-agnostic __*OR*__ the platform-dependent code does not hinder ChroMapper's ability to run on other platforms. **Partly:** tracks-rs is a native plugin. The repo ships Linux x64, Windows x64 and Android builds. macOS has no prebuilt library yet; `BUILD.md` explains how to build a universal one locally, and without it animation does not load on macOS.
