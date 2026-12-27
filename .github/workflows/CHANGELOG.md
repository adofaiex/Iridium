> [!NOTE]
> Iridium supports multiple mod loaders.See README.md for platform installation.

> [!WARNING]
> Linux/macOS requires libgdiplus for UI rendering and image compression. See gdi.md to installation.

## 2.1.3_snapshot1

### Features
1. **Custom Playback Engine & Virtual Decorations (`iridium_core v0.4.0`, v2 & v3)**: Added the Rust-backed timeline engine and GameObject-free virtual decoration renderer (`VirtualDecoStore`, `VirtualDecoRenderer`, `QuadBatchKernel`, `ManagedTimelineFallback`) under the experimental loading optimization section.
2. **RenderTexture Atlas Batching (Zero Custom Shaders)**: Packed `VirtualDecoRenderer` textures into up to four `4096×4096` `RenderTexture` pages using a cross-page best-fit multi-shelf allocator and Unity's built-in `Hidden/BlitCopy`, merging draw calls per layer (`Bg` / `Default`) in exact back-to-front order while splitting cleanly at vanilla decoration `sortingOrder` boundaries (Arche peak batches: `1,014` → `6`).
3. **Cross-Depth Software Opaque Occlusion Culling (`build_quads_occluded`)**: Added Rust front-to-back opaque occlusion culling with `FLAG_FULLY_OPAQUE` and `FLAG_OCCLUDER_ONLY` largest solid-opaque inner rectangle cores computed from a `16×16` pixel grid (32-slot occluder stack, pre-allocated scratch `Vec`s, zero ABI break).
4. **Unused `Camera.depthTextureMode` Cleanup**: Automatically clears `Camera.depthTextureMode` back to `None` when no active camera component requires `_CameraDepthTexture` (without skipping neutral-value filters).
5. **Decoration Placeholder Tree Bugfix (v3, ADOFAI 3.3.1+ / r148+)**: Added the version-gated bugfix for decorations turning into the placeholder tree texture on replay/death reset.

### Performance
1. **Persistent Pinned `GCHandle` Buffers**: Eliminated `~4,056` `GCHandle.Alloc/Free` calls per frame in `QuadBatchKernel` by caching pinned handles on reusable scratch buffers.
2. **VirtualDeco Micro-Optimizations**: Added `0.5px` UV inset for all atlased sprites `>= 2×2` to eliminate bilinear edge seams, replaced per-quad `Mathf.Clamp(Mathf.RoundToInt(...))` with inline float-to-byte truncation, and added `pack=` / `kern=` / `upl=` / `batches=` / `atlasPages=` / `atlased=` / `occCore=` / `cfp=` / `depthMode=` perf diagnostics.
3. **Recursive `PlayerLoop` Subsystem Trimming (`EngineLoopTrimPatch`)**: Fixed `EngineLoopTrimPatch` to recursively filter nested `PlayerLoop` subsystems (previously only checked top-level phases and trimmed nothing).
4. **Playback & Texture Pipeline Refinements**: Updated `DecorationSoA`, `PlaybackSessionManager`, `PlaybackTimelineEngine`, `SpatialGrid`, `VirtualDecoStore`, `EditorPlayTransitionPatch`, `FastChartLoadingPatch`, `TextureOptimizationPatch`, and `v2/Patches/OptimizerPatches.cs` (`TryGetDecorRatioForTexture`).

### Fixes
1. **PR #34 — Tile Update Optimization Track Disappearance (`f0bc410`, v2 & v3)**: Fixed "Optimize tile update logic" causing tracks to disappear/fail by applying tile update flags to the floor prefab instead of live floors (contributed by `adofaiex`).
2. **Timeline `scrub()` Visibility Leak**: Fixed `timeline.rs` and `ManagedTimelineFallback.cs` restoring `start_val` when scrubbing to `lo == 0` (before a slot's first segment).
3. **Image-Swap Hide Bug**: Fixed `CustomPlaybackEnginePatch` (`md.imageFilenameUsed`) resolving uncached swap sprites via `GetOrAddSprite` instead of falling back to `ImageSlotHidden`.
4. **Harmony Target & Layer Split Fixes**: Fixed `VirtualGetTaggedDecorationsPatch` overload ambiguity via `[HarmonyTargetMethod]`, and fixed vanilla decoration interleaving in `VirtualDecoRenderer` to check `sortingLayerName == "Bg"` instead of `gameObject.layer == 9`.

---

## 2.1.2_hotfix1 (Previous)

### Fixes

1. Fixed Fast Chart Loading stalling permanently partway through loading decorations or preloading `MoveDecorations` images while the game remained responsive (both with and without image compression). Fixed the `RDFile.ReadAllBytes` patch parameter binding (`loadResult`), normalized cached image paths, guaranteed unconsumed prefetch slots are released after each decoration/image finishes, and added a per-image prefetch wait timeout fallback so loading cannot deadlock.
2. Fixed clicking the Stop button during Fast Chart Loading failing to actually cancel the loader, and fixed the loading progress notification's Stop button disappearing or becoming unclickable mid-load. VRAM-saved notifications are now queued until loading completes instead of replacing the progress bar, the bar layout and raycast state are preserved, and Stop now cancels both Frame-Spread Decoration Loading and Fast Chart Loading.
3. Fixed toggling decoration image compression on or off in settings not taking effect immediately at runtime (v2 and v3). Texture compression now respects the setting change right away without restarting, and the VRAM-saved toast is no longer shown when compression is disabled.
4. Fixed remaining un-reset visual state after exiting editor test play with Fast Editor Play/Exit Transition enabled: canonical floor sorting orders, floor alpha and outline opacity, passed speed icons (rabbit/snail), camera parent rotation/scale, planet positions/scales, and untouched particle/object decorations (v3) are now properly restored on exit.
5. Fixed a `KeyNotFoundException` crash (`'None'`) and broken editor `Update` loop when exiting the editor and re-entering it from level select after opening a chart with unrecognized modded events (such as `KeyLimiter`). Stale placeholder event definitions are now cleared before `LoadEditorProperties` and `InspectorPanel.Init` (v2 and v3).
6. Fixed the custom autoplay hint UI stopping working under MelonLoader + UMMBridge when another mod transpiles `scnEditor.Update`. The patch now runs in `scnEditor.LateUpdate`, accesses `controlsTip` directly without reflection, and caches the formatted text to avoid per-frame allocations (v3).

> [!CAUTION]
> Disclaimer: Optimization mods are not a silver bullet — do not chase FPS blindly. If issues occur, disable the specific feature and report the bug instead of labeling the entire mod broken.
