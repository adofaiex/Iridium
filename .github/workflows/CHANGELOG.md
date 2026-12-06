> [!NOTE]
> Iridium supports multiple mod loaders.See README.md for platform installation.

> [!WARNING]
> Linux/macOS requires libgdiplus for UI rendering and image compression. See gdi.md to installation.

## CHANGES

### Fixes

1. Fixed a memory leak caused by old decoration textures not being released when a level is reloaded.

### New

2. Added an optional stutter guard (experimental, off by default). It gets a level's graphics and game code ready before you start playing, so effects and busy sections are less likely to stutter the first time they appear. It can also log unusually long delays to help track down the cause of stutters.
3. Added an optional hybrid texture compression mode (off by default). It splits texture compression between the CPU and GPU to speed up chart loading, while large textures still use the safer CPU path to keep graphics memory in check.

> [!CAUTION]
> Disclaimer: Optimization mods are not a silver bullet — do not chase FPS blindly. If issues occur, disable the specific feature and report the bug instead of labeling the entire mod broken.
