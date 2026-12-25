> [!NOTE]
> Iridium supports multiple mod loaders.See README.md for platform installation.

> [!WARNING]
> Linux/macOS requires libgdiplus for UI rendering and image compression. See gdi.md to installation.

## CHANGES

### Fixes

1. Fixed Fast Chart Loading stalling permanently partway through loading decorations or preloading `MoveDecorations` images while the game remained responsive (both with and without image compression). Fixed the `RDFile.ReadAllBytes` patch parameter binding (`loadResult`), normalized cached image paths, guaranteed unconsumed prefetch slots are released after each decoration/image finishes, and added a per-image prefetch wait timeout fallback so loading cannot deadlock.
2. Fixed clicking the Stop button during Fast Chart Loading failing to actually cancel the loader, and fixed the loading progress notification's Stop button disappearing or becoming unclickable mid-load. VRAM-saved notifications are now queued until loading completes instead of replacing the progress bar, the bar layout and raycast state are preserved, and Stop now cancels both Frame-Spread Decoration Loading and Fast Chart Loading.
3. Fixed toggling decoration image compression on or off in settings not taking effect immediately at runtime (v2 and v3). Texture compression now respects the setting change right away without restarting, and the VRAM-saved toast is no longer shown when compression is disabled.
4. Fixed remaining un-reset visual state after exiting editor test play with Fast Editor Play/Exit Transition enabled: canonical floor sorting orders, floor alpha and outline opacity, passed speed icons (rabbit/snail), camera parent rotation/scale, planet positions/scales, and untouched particle/object decorations (v3) are now properly restored on exit.
5. Fixed a `KeyNotFoundException` crash (`'None'`) and broken editor `Update` loop when exiting the editor and re-entering it from level select after opening a chart with unrecognized modded events (such as `KeyLimiter`). Stale placeholder event definitions are now cleared before `LoadEditorProperties` and `InspectorPanel.Init` (v2 and v3).
6. Fixed the custom autoplay hint UI stopping working under MelonLoader + UMMBridge when another mod transpiles `scnEditor.Update`. The patch now runs in `scnEditor.LateUpdate`, accesses `controlsTip` directly without reflection, and caches the formatted text to avoid per-frame allocations (v3).

> [!CAUTION]
> Disclaimer: Optimization mods are not a silver bullet — do not chase FPS blindly. If issues occur, disable the specific feature and report the bug instead of labeling the entire mod broken.
