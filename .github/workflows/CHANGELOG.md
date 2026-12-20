> [!NOTE]
> Iridium supports multiple mod loaders.See README.md for platform installation.

> [!WARNING]
> Linux/macOS requires libgdiplus for UI rendering and image compression. See gdi.md to installation.

## CHANGES

### Fixes

1. Fixed all tiles turning completely white after inserting or deleting a floor with the editor floor optimizations enabled. The "Skip Full Event Re-Apply on Insert" option has been removed: an incremental rebuild resets floor materials and styles, so skipping `ApplyEventsToFloors` left every tile at the default white material and dropped event-driven floor state.
2. Fixed the problems seen after exiting editor test play and starting play again with Fast Editor Play/Exit Transition enabled: hit tiles no longer end up on the wrong sorting layer/order (they are restored to the Floor layer with their original sorting orders), residual hit-flash overexposure is cleared (`_FlashColor`/`_Flash` are reset), and the fast exit path now falls back to the full ResetScene when pause-sensitive events or editor-only PositionTrack events are present.
3. Fixed the custom easing engine still advancing animations while the game is paused or before the song starts. MoveDecorations with a missing target sprite no longer throws an exception, and v3 MoveDecorations now applies crop pivot, original size and smoothing on game versions that have those fields.
4. Fixed the `ArgumentException: method return type is incompatible` crash when selecting tiles with Optimize Editor Interactions enabled (`InspectorPanel.ModifyMessageText` returns void and is now bound with the correct delegate type).
5. Fixed frame-spread decoration loading being armed by mistake when the editor reset its scene.
6. Fixed the settings search box losing focus and caret position when the UI rebuilt, and made long search result lists scrollable instead of overflowing.

### New

7. Added Fast Editor Play/Exit Transition (off by default, v2 and v3). On charts like Arche, entering play mode from the editor now takes about 0.5s: cached textures are kept instead of wiped, duplicate decoration resets and redundant RemakePath calls are skipped, and MoveDecorations/MoveTrack/floor appear-disappear effects are virtualized onto reusable hosts.
8. Added Track Animation Timeline (off by default, used with Fast Editor Play/Exit Transition). MoveTrack and non-Extend floor appear/disappear animations are compiled into a flat time-indexed array, so charts with thousands of these events enter play mode and rebuild their editor preview faster instead of stalling on per-effect lookups.
9. Added Fast Chart Loading (off by default). Events decode in parallel, decoration texture dictionary insertion is O(1), images are prefetched and pre-resized in parallel with bounded concurrency, loading-time UnloadUnusedAssets is skipped, decorations are created with a 40 ms per-frame budget, and prefetched raw pixels can be uploaded directly. Built for huge custom charts with hundreds of thousands of events and many decoration images.
10. Improved frame-spread decoration loading: MoveDecorations image preloads are deduplicated, use the per-frame time budget, and display their own "Preloading MoveDecorations images: x/y" progress counter without inflating the decoration count.
11. Renamed the "Editor Floor Optimizations" section to "Editor Optimizations".
12. Added Smooth Editor Camera Drag (off by default). While panning or zooming the editor view, off-screen decorations without parallax skip their per-frame position and shader updates and refresh as soon as they enter view, keeping decoration-heavy charts smooth to drag.
13. Added Faster Tile Selection & Inspector (off by default). The tile-to-event index is cached across clicks, spawned event indicators are tracked instead of searching the scene by tag, and InspectorPanel's property enable-state refresh is merged from once per property into a single pass (O(P²) to O(P); a 50-property panel drops from about 2500 UpdateEnabled calls to about 50), making clicking tiles and opening the Inspector noticeably faster.

> [!CAUTION]
> Disclaimer: Optimization mods are not a silver bullet — do not chase FPS blindly. If issues occur, disable the specific feature and report the bug instead of labeling the entire mod broken.
