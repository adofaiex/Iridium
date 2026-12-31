> [!NOTE]
> Iridium supports multiple mod loaders.See README.md for platform installation.

> [!WARNING]
> Linux/macOS requires libgdiplus for UI rendering and image compression. See gdi.md to installation.

## 2.1.3_snapshot2

### Features
1. **Settings UI Rebuild (v2 & v3)**: Rebuilt the settings interface with a new Material Design 3 theme, consolidated navigation (`Core Optimization`, `Loading & Editor`, `UI & Audio`, `Compatibility`, `Appearance & System`), animated transitions, search, and usable feedback states across the new IML pages.
2. **YAML Configuration System (v2 & v3)**: Replaced `Settings.xml` storage with human-readable `config/core.yaml` and `config/extra.yaml`. Legacy `Settings.xml` and `Config/FerriteCore.json` are migrated automatically on first launch, with the original files preserved as `.migrated.bak`.
3. **Appearance & System Settings**: Added theme mode (dark/light), Material You seed color, UI scale, corner radius scale, animation speed, custom colors, panel geometry persistence, an "Open Config Folder" action, and a click-to-copy version string.
4. **YAML Language Packs (v2 & v3)**: Migrated localization files from `Resources/lang/*.json` to `resources/lang/*.yaml` and added strings for the rebuilt UI, configuration management, and the snapshot2 upgrade notice.
5. **Custom Playback Engine & Virtual Decorations (`iridium_core v0.4.0`, v2 & v3)**: Added the Rust-backed timeline engine and GameObject-free virtual decoration renderer (`VirtualDecoStore`, `VirtualDecoRenderer`, `QuadBatchKernel`, `ManagedTimelineFallback`) under the experimental loading optimization section.
6. **RenderTexture Atlas Batching (Zero Custom Shaders)**: Packed `VirtualDecoRenderer` textures into up to four `4096×4096` `RenderTexture` pages using a cross-page best-fit multi-shelf allocator and Unity's built-in `Hidden/BlitCopy`, merging draw calls per layer (`Bg` / `Default`) in exact back-to-front order while splitting cleanly at vanilla decoration `sortingOrder` boundaries (Arche peak batches: `1,014` → `6`).
7. **Cross-Depth Software Opaque Occlusion Culling (`build_quads_occluded`)**: Added Rust front-to-back opaque occlusion culling with `FLAG_FULLY_OPAQUE` and `FLAG_OCCLUDER_ONLY` largest solid-opaque inner rectangle cores computed from a `16×16` pixel grid (32-slot occluder stack, pre-allocated scratch `Vec`s, zero ABI break).
8. **Unused `Camera.depthTextureMode` Cleanup**: Automatically clears `Camera.depthTextureMode` back to `None` when no active camera component requires `_CameraDepthTexture` (without skipping neutral-value filters).
9. **Decoration Placeholder Tree Bugfix (v3, ADOFAI 3.3.1+ / r148+)**: Added the version-gated bugfix for decorations turning into the placeholder tree texture on replay/death reset.

### Performance
1. **Persistent Pinned `GCHandle` Buffers**: Eliminated `~4,056` `GCHandle.Alloc/Free` calls per frame in `QuadBatchKernel` by caching pinned handles on reusable scratch buffers.
2. **VirtualDeco Micro-Optimizations**: Added `0.5px` UV inset for all atlased sprites `>= 2×2` to eliminate bilinear edge seams, replaced per-quad `Mathf.Clamp(Mathf.RoundToInt(...))` with inline float-to-byte truncation, and added `pack=` / `kern=` / `upl=` / `batches=` / `atlasPages=` / `atlased=` / `occCore=` / `cfp=` / `depthMode=` perf diagnostics.
3. **Recursive `PlayerLoop` Subsystem Trimming (`EngineLoopTrimPatch`)**: Fixed `EngineLoopTrimPatch` to recursively filter nested `PlayerLoop` subsystems (previously only checked top-level phases and trimmed nothing).
4. **Playback & Texture Pipeline Refinements**: Updated `DecorationSoA`, `PlaybackSessionManager`, `PlaybackTimelineEngine`, `SpatialGrid`, `VirtualDecoStore`, `EditorPlayTransitionPatch`, `FastChartLoadingPatch`, `TextureOptimizationPatch`, and `v2/Patches/OptimizerPatches.cs` (`TryGetDecorRatioForTexture`).

### Improvements
1. **Settings Navigation & Organization**: Reorganized scattered options into the new top-level pages while keeping the existing optimizer, editor, compatibility, audio, and diagnostics controls available.
2. **Resource Directory Normalization**: Standardized runtime resources on the lowercase `resources/` directory, updated build/deploy targets for v2/v3 and all loaders, and added migration for legacy `Config`/`Resources` casing.
3. **Configuration Schema Mapping**: Added explicit YAML mappings for legacy fields with changed names or semantics (such as `dontCompress` → `enableTextureCompression`) and preserved the merged FerriteCore configuration under the `ferriteCore` section.
4. **Loader Diagnostics**: UMM and MiniModLoader handlers now log XML deserialization failures instead of silently swallowing exceptions.

### Fixes
1. **Legacy `Settings.xml` Migration Writing Default Values (v3)**: Fixed `AppearanceSettings.customColors` failing `XmlSerializer` reflection, which caused the legacy loader to return a fresh default `Settings` object and overwrite the migrated YAML with defaults. Migration now preserves the original language, version state, optimizer toggles, memory/compatibility/judge-text/editor-shortcut settings, and other legacy values.
2. **`skipApplyEventsOnInsert` Lost During Migration (v2 & v3)**: Added the missing `WriteExtra` / `ReadExtra` mapping so the editor option survives `Settings.xml` → YAML migration.
3. **Upgrade Notice Tracking**: Updated the v3 upgrade prompt to track `lastUpgradeMessageSeen_2_1_3_snapshot2` independently from the older 1.0.6 notice.
4. **Custom Playback Dependency Handling**: Enabling the custom playback engine now automatically enables the custom easing engine when required.
5. **PR #34 — Tile Update Optimization Track Disappearance (`f0bc410`, v2 & v3)**: Fixed "Optimize tile update logic" causing tracks to disappear/fail by applying tile update flags to the floor prefab instead of live floors (contributed by `adofaiex`).
6. **Timeline `scrub()` Visibility Leak**: Fixed `timeline.rs` and `ManagedTimelineFallback.cs` restoring `start_val` when scrubbing to `lo == 0` (before a slot's first segment).
7. **Image-Swap Hide Bug**: Fixed `CustomPlaybackEnginePatch` (`md.imageFilenameUsed`) resolving uncached swap sprites via `GetOrAddSprite` instead of falling back to `ImageSlotHidden`.
8. **Harmony Target & Layer Split Fixes**: Fixed `VirtualGetTaggedDecorationsPatch` overload ambiguity via `[HarmonyTargetMethod]`, and fixed vanilla decoration interleaving in `VirtualDecoRenderer` to check `sortingLayerName == "Bg"` instead of `gameObject.layer == 9`.

> [!CAUTION]
> Disclaimer: Optimization mods are not a silver bullet — do not chase FPS blindly. If issues occur, disable the specific feature and report the bug instead of labeling the entire mod broken.
