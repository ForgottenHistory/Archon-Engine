# Unity 6000.6 upgrade

**Date:** 2026-12-02
**Area:** Engine (Map, Core, Engine, StarterKit)

## What

The engine now compiles on Unity 6000.6 without errors or obsolete-API warnings. It needs 6000.2 or newer
(`Object.GetEntityId`).

- `Object.GetInstanceID()` is an error in 6000.6 (`CS0619`). The engine only used it in log lines, which now print
  `GetEntityId()`.
- `FindFirstObjectByType` and `FindObjectOfType` are deprecated, so every call is now `FindAnyObjectByType`.
  Every engine call looks up a single manager in the scene, so ordering never mattered.
- The obsolete aliases `MapTextureManager.DistanceFieldTexture` / `DualBorderTexture` (and the same pair on
  `DynamicTextureSet`) are gone; use `DistanceFieldBorderTexture` / `PixelPerfectBorderTexture`.
- Unused members removed: `ProvinceMapProcessor.OnProgressUpdate` (never raised),
  `BorderDistanceFieldGenerator.maxDistanceRadius`, `OwnerTextureDispatcher.logPerformance`.
- `MapLabelRenderer` passes the label font's absolute path to the font loader.

## Learnings

- **Runtime UI Toolkit fonts from a file path break in 6000.6.**
  `UnityEngine.TextCore.Text.FontAsset.CreateFontAsset(path, ...)` logs "Unable to load font face", and the
  asset it returns has no source font file. UI Toolkit then reports "FontAsset is invalid. Please assign a Source
  Font File" and draws no text with it. An absolute path doesn't help, and `FontEngine.LoadFontFace(path)` on its
  own still succeeds. What works is building a `Font` from the file first:

  ```csharp
  var source = new Font(absolutePath);
  var asset = FontAsset.CreateFontAsset(source, 64, 6, GlyphRenderMode.SDFAA, 1024, 1024,
      AtlasPopulationMode.Dynamic, true);
  ```

  TextMesh Pro's `TMP_FontAsset.CreateFontAsset(path, ...)` (used by `MapLabelRenderer`) still worked on 6000.6.
  If it breaks too, use the same `new Font(path)` route.
