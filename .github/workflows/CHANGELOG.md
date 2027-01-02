> [!NOTE]
> Iridium supports multiple mod loaders.See README.md for platform installation.

> [!WARNING]
> Linux/macOS requires libgdiplus for UI rendering and image compression. See gdi.md to installation.

## 2.1.3_snapshot3

### Fixes
1. **Repeated-Play Reset State Leak (`CustomPlaybackEnginePatch`, v2 & v3)**: Extracted `ClearFloorAndCompileState()` so `scnGame.ResetScene()` (`ResetPlaybackPatch.Postfix`) clears all stale floor/culling/compiled caches (`_floorSoA`, `_virtualFloors`, `_decoSoA`, `_animatedFloors`, `_animatedFloorList`, `_floorRendererVisible`, `_floorRendererMask`, `_floorVisibleList`, `_floorVisibleScratch`, `_pinnedFloorList`, `_pinnedFloorSet`, `_floorCullingActive`, `_compiledFloorEffects`, `_compiledDecoEffects`, `_lastTickFrame`, `_floors`) alongside `SessionEndPatch.Prefix`, while preserving virtual decorations' initial state via `ResetToInitial(preserveHydrated: true)`.
2. **Track Timeline Retroactive Exclusion Bug (`CompiledTrackTimeline` & `EditorPlayTransitionPatch`, v2 & v3)**: Separated `_excludedAppearFloors` from `_excludedTrackFloors` so floors falling back to vanilla appear/disappear animations no longer retroactively drop previously compiled `MoveTrack` segments on those floors.
3. **Conditional Event Virtualization Filtering (`EditorPlayTransitionPatch`, v2 & v3)**: Fixed `CanVirtualize` to only exclude events whose `eventTag` actually matches a conditional tag on that floor, allowing untagged or unrelated events on conditional floors to continue virtualizing cleanly.
4. **Track-Animated Floor Pinning in Custom Playback Engine (v2 & v3)**: Wired `EditorPlayTransitionPatch.TrackAnimatedFloorCount` / `GetTrackAnimatedFloorIndex` into `CustomPlaybackEnginePatch` so floors animated by `CompiledTrackTimeline` are marked animated and never culled out prematurely.
5. **PR #37 — v2 Deferred Playback (`be449ba` / `59ee046`)**: Resumes playback cleanly in v2 after individual decoration load failures.

### Improvements
1. **Version Bump**: Bumped `VersionManager.MinorVersion` to `3` (`2.1.3_snapshot3`) for both `v2` and `v3`.

> [!CAUTION]
> Disclaimer: Optimization mods are not a silver bullet — do not chase FPS blindly. If issues occur, disable the specific feature and report the bug instead of labeling the entire mod broken.
