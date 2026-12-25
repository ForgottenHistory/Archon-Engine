# Map Layer File Registry
**Namespace:** `Map.*`
**Purpose:** GPU-accelerated presentation layer - textures, rendering, interaction
**Rules:** GPU compute shaders for visuals, single draw call, presentation only (no simulation changes)

---

## Core/
- **Map.Core.MapInitializer** - Initialize all map subsystems in correct order
- **Map.Core.MapSystemCoordinator** - Coordinate map subsystems (rendering, interaction, modes)

---

## Rendering/
- **Map.Rendering.MapTextureManager** - Facade coordinator for all map textures (delegates to texture sets); `BindGlobalTextures()` publishes them as shader globals
- **Map.Rendering.MapShaderGlobals** - Engine map shader globals: property IDs, `RegisterEngineParameters` (contract + defaults), `SetDefaults`, style→global setters. Map shaders must not declare these in Properties
- **Map.Rendering.MapShaderParameterRegistry** - Map shader contract: registered parameters (name, type, Global/Material scope, default, required), global defaults, generic apply, `ValidateMaterial` (shadowed globals, missing required properties)
- **Map.Rendering.MapShaderParameter / ShaderValue** - Parameter definition + typed value (float/int/color/vector/texture)
- **Map.Rendering.ShaderParameterOverride** - Serializable custom shader value on VisualStyleConfiguration (`customShaderParameters`)
- **Map.Rendering.MapRendererRegistry** - Central registry for all pluggable renderer implementations (Pattern 20)
- **Map.Rendering.CoreTextureSet** - Core textures: Province ID (RenderTexture), Owner (RenderTexture), Color (Texture2D), Development (RenderTexture UAV-enabled for GPU writes)
- **Map.Rendering.VisualTextureSet** - Visual textures: Terrain, Heightmap, Normal Map, Texture2DArray (27 terrain detail textures)
- **Map.Rendering.DynamicTextureSet** - [BURST] Dynamic textures with mode-aware binding: DistanceField/DualBorder RenderTextures, Highlight, FogOfWar
- **Map.Rendering.PaletteTextureManager** - Color palette texture (256×1 RGBA32) with HSV distribution
- **Map.Rendering.MapRenderer** - Single draw call map rendering
- **Map.Rendering.MapRenderingCoordinator** - Coordinate rendering subsystems
- **Map.Rendering.OwnerTextureDispatcher** - Update owner texture from simulation state
- **Map.Rendering.TextureStreamingManager** - Stream texture LODs for memory optimization
- **Map.Rendering.TextureUpdateBridge** - Bridge simulation state changes to GPU textures via EventBus
- **Map.Rendering.MapTexturePopulator** - Populate textures from loaded map data
- **Map.Rendering.BillboardAtlasGenerator** - Generate texture atlases for billboard rendering
- **Map.Rendering.FogOfWarSystem** - Fog of war rendering system (legacy, see IFogOfWarRenderer)
- **Map.Rendering.InstancedBillboardRenderer** - Instanced rendering for billboards (units, buildings)
- **Map.Rendering.NormalMapGenerator** - Generate normal maps from heightmaps for 3D terrain
- **Map.Rendering.TreeInstanceGenerator** - Generate tree instance positions and types
- **Map.Rendering.TreeInstanceRenderer** - Render trees using GPU instancing
- **Map.Rendering.UnitPathRenderer** - Render unit movement path lines; subscribes to UnitMovementStartedEvent/CompletedEvent/CancelledEvent
- **Map.Rendering.ProvinceIdReadback** - CPU copy of the province ID texture (ushort per pixel, row 0 = top) for mesh borders and labels

### Rendering/Border/ (Pluggable via IBorderRenderer)
- **Map.Rendering.Border.IBorderRenderer** - Interface for pluggable border generation (Pattern 20)
- **Map.Rendering.Border.BorderRendererBase** - Abstract base with common utilities
- **Map.Rendering.Border.BorderRendererContext** - Initialization context struct
- **Map.Rendering.Border.Implementations.DistanceFieldBorderRenderer** - JFA distance field implementation
- **Map.Rendering.Border.Implementations.PixelPerfectBorderRenderer** - Pixel-perfect border implementation
- **Map.Rendering.Border.Implementations.MeshGeometryBorderRenderer** - Triangle strip mesh implementation
- **Map.Rendering.BorderComputeDispatcher** - [OPTIMIZED] Orchestrates border rendering via IBorderRenderer from registry
- **Map.Rendering.BorderEnums** - Shared enums: BorderMode, BorderRenderingMode (single source of truth)
- **Map.Rendering.Border.BorderGraph** - Planar border graph on the pixel-corner lattice: junction-to-junction arcs (one province pair each) + closed loops, smoothed (RDP, Chaikin)
- **Map.Rendering.Border.BorderClasses** - Border class styles (BorderClassStyle/BorderClassStyles, data-driven), IBorderClassifier + DefaultBorderClassifier (province/country/sea/coast)
- **Map.Rendering.BorderCurveCache** - Border arcs + class per arc (classified via MapRendererRegistry.BorderClassifier)
- **Map.Rendering.BorderDistanceFieldGenerator** - [GPU] Generate signed distance field using Jump Flooding Algorithm (JFA) - dual channel R=country, G=province (~14ms for 5.6M pixels)
- **Map.Rendering.Border.BorderShaderManager** - Manage compute shader loading and kernel initialization
- **Map.Rendering.Border.BorderParameterBinder** - Centralize border rendering parameters (thickness, colors, alphas)
- **Map.Rendering.Border.BorderDebugUtility** - Debug utilities and benchmarking tools
- **Map.Rendering.BorderMeshGenerator** - Generate triangle strip meshes from border curves (MeshGeometry mode only)
- **Map.Rendering.BorderMeshRenderer** - Render border meshes, one material per class ordered by class order (Archon/BorderMesh)

### Rendering/Rivers/
- **Map.Rendering.Rivers.RiverGraph** - Trace one-pixel river lines (width level per pixel) into arcs with per-point levels
- **Map.Rendering.Rivers.MapRiverRenderer** - Optional map/rivers.png rivers drawn as border-style strips (line class "river")

### Rendering/Lines/
- **Map.Rendering.Lines.MapLineLayer** - Game-supplied polylines (MapLine: points in map px, line class) drawn as border-style strips on their own render queue

### Rendering/Atmosphere/
- **Map.Rendering.Atmosphere.MapAtmosphereRenderer** - Haze (zoomed out) + procedural drifting clouds with ground shadows; two map quads (Archon/MapAtmosphere), runtime tileable noise. Clouds are lit volumes: a noise height field over a flat base, parallax-marched and sun-lit with self shadow. GAME hooks: `SetCloudMask` (where extra clouds gather), `SetCloudLights` (lights inside the clouds, e.g. lightning)
- **Map.Rendering.Atmosphere.MapAtmosphereStyle / MapAtmosphereStyles** - Atmosphere settings ("atmosphere" section of the visual style data file)
- **Map.Rendering.DayNight.MapDayNight** - Day/night from Archon time (hour + date season tilt); publishes _ArchonSun/_ArchonDayNight globals for Shaders/Includes/DayNight.hlsl; runtime toggle (Enabled / toggle key, fades)
- **Map.Rendering.DayNight.MapDayNightStyle / MapDayNightStyles** - Day/night settings ("dayNight" section of the visual style data file)

### Rendering/Labels/
- **Map.Rendering.Labels.LabelPlacer** - Country label placement (pure C#, worker-thread safe): territory pieces, distance field, skeleton arc + centre lines, fit text size
- **Map.Rendering.Labels.MapLabelRenderer** - Places labels in the background (re-places only countries whose territory changed), builds SDF letter-quad mesh (Archon/MapLabel, TextMeshPro runtime font asset)
- **Map.Rendering.Markers.MapMarkerRenderer** - Map markers (`MapMarker`: map px, atlas rect, pivot, screen scale, zoom fade): atlas sprites standing on the heightmap, facing the camera at a screen size that grows a little with zoom (`Growth`), one draw call (Archon/MapMarker), far to near. GAME supplies the atlas and markers (`SetMarkers`); e.g. city seals
- **Map.Rendering.Models.MapModelRenderer** - 3D figures on the map (`MapFigure`: entity, map px, yaw, scale, state) from a MapModelLibrary: one instanced draw per model (Archon/MapModel), anchors stand on the heightmap, zoom fade or Opacity (dithered), state machine over baked clips; static models work too (no clips: rest pose)
- **Map.Rendering.Models.MapModelLibrary / MapModel / GlbReader** - Entities from JSON5 and their .glb models (skinned or static, bones baked to a texture); optional `_GROUND` vertex attribute: each part of a static model stands on the terrain at its own ground point (a city's houses step down a slope); optional `COLOR_0` vertex colours multiply the base colour (colours and baked occlusion without a texture)
- **Map.Rendering.Labels.MapLabelStyle / MapLabelStyles** - Label look and placement settings ("labels" section of the visual style data file)
- **Map.Rendering.Labels.IMapLabelSource / DefaultMapLabelSource** - Label text (localized tag) and capital province; GAME override via MapRendererRegistry.LabelSource
- **Map.Rendering.BorderTextureDebug** - Debug visualization for border textures

### Rendering/Highlight/ (Pluggable via IHighlightRenderer)
- **Map.Rendering.Highlight.IHighlightRenderer** - Interface for pluggable highlight rendering
- **Map.Rendering.Highlight.HighlightRendererBase** - Abstract base with common utilities
- **Map.Rendering.Highlight.HighlightRendererContext** - Initialization context struct
- **Map.Rendering.Highlight.Implementations.DefaultHighlightRenderer** - Default GPU compute implementation

### Rendering/FogOfWar/ (Pluggable via IFogOfWarRenderer)
- **Map.Rendering.FogOfWar.IFogOfWarRenderer** - Interface for pluggable fog of war rendering
- **Map.Rendering.FogOfWar.FogOfWarRendererBase** - Abstract base with common utilities
- **Map.Rendering.FogOfWar.FogOfWarRendererContext** - Initialization context struct
- **Map.Rendering.FogOfWar.Implementations.DefaultFogOfWarRenderer** - Default GPU compute implementation

### Rendering/Terrain/ (Pluggable via ITerrainRenderer)
- **Map.Rendering.Terrain.ITerrainRenderer** - Interface for pluggable terrain blend map generation
- **Map.Rendering.Terrain.TerrainRendererBase** - Abstract base with common utilities
- **Map.Rendering.Terrain.TerrainRendererContext** - Initialization context struct
- **Map.Rendering.Terrain.Implementations.DefaultTerrainRenderer** - Default 4-channel blend implementation
- **Map.Rendering.Terrain.TerrainBlendMapGenerator** - [GPU] Imperator Rome-style 4-channel blend map generation: samples ProvinceIDTexture in configurable radius (default 5x5), counts terrain types via ProvinceTerrainBuffer, outputs DetailIndexTexture (RGBA8: 4 indices) + DetailMaskTexture (RGBA8: 4 weights). Configurable sample radius and blend sharpness. (~50-100ms at load time)
- **Map.Rendering.Terrain.ProvinceTerrainAnalyzer** - [GPU] Analyze terrain.png per province, generate ProvinceTerrainBuffer (65536 entries, uint per province). Feeds TerrainBlendMapGenerator.

---

## Interaction/
- **Map.Interaction.ProvinceSelector** - Ultra-fast province selection via texture lookup (<1ms)
- **Map.Interaction.ProvinceHighlighter** - Province highlighting system

---

## MapModes/
- **Map.MapModes.IMapModeHandler** - Interface for map mode DATA (what values provinces have)
- **Map.MapModes.MapModeManager** - Switch between map modes (political, terrain, development)
- **Map.MapModes.DebugMapModeHandler** - Generic handler for debug visualization modes
- **Map.MapModes.MapModeDataTextures** - Manage textures for different map modes
- **Map.MapModes.TextureUpdateScheduler** - Schedule texture updates to avoid frame spikes
- **Map.MapModes.ColorGradient** - Color gradient utilities for map modes
- **Map.MapModes.GradientMapMode** - [GPU] Base class for gradient-based map modes (uses IMapModeColorizer from registry)
- **Map.MapModes.GradientComputeDispatcher** - [GPU] Dispatch gradient colorization compute shader (manages ComputeBuffers)

### MapModes/Colorization/ (Pluggable via IMapModeColorizer)
- **Map.MapModes.Colorization.IMapModeColorizer** - Interface for pluggable map mode colorization (separate from data)
- **Map.MapModes.Colorization.MapModeColorizerBase** - Abstract base with common utilities
- **Map.MapModes.Colorization.MapModeColorizerContext** - Initialization context struct
- **Map.MapModes.Colorization.ColorizationStyleParams** - Color configuration parameters
- **Map.MapModes.Colorization.Implementations.GradientMapModeColorizer** - Default 3-color gradient via GPU compute

---

## Province/
- **Map.Province.ProvinceIDEncoder** - Pack/unpack province IDs in R16G16 texture format
- **Map.Province.ProvinceNeighborDetector** - CPU-based neighbor detection (flood fill)
- **Map.Province.GPUProvinceNeighborDetector** - GPU compute shader for parallel neighbor detection
- **Map.Province.ProvinceDataStructure** - Data structures for province metadata
- **Map.Province.ProvinceMetadataGenerator** - Generate metadata (center points, bounds, pixel counts)

---

## VisualStyles/
- **Map.VisualStyles.VisualStyleConfiguration** - ScriptableObject defining complete visual style with pluggable renderer references:
  - BorderStyle - customRendererId references IBorderRenderer
  - HighlightStyle - customRendererId references IHighlightRenderer
  - FogOfWarStyle - customRendererId references IFogOfWarRenderer
  - TerrainStyle - customRendererId references ITerrainRenderer
  - MapModeColorizerStyle - customColorizerId references IMapModeColorizer
- **Map.VisualStyles.VisualStyleConfiguration (Sections)** - Partial: fog, tessellation, highlight, terrain blend, colorizer section types
- **Map.VisualStyles.VisualStyleManager** - Applies styles (globals + material), custom params, style data file, contract validation; F5 reload; "Export Style To Data File" context menu
- **Map.VisualStyles.VisualStyleDataFile** - JSON5 style overrides (`map/visual_style.json5`, override-first via DataFileResolver): shader params by name, runtime PNG textures, export template

---

## Loading/
- **Map.Loading.IMapDataProvider** - Interface for map data sources
- **Map.Loading.MapDataLoader** - Load map from image files (provinces.png/.bmp, terrain.png/.bmp, heightmap.png/.bmp). Prefers PNG, falls back to BMP. Orchestrates terrain blend map generation after terrain analysis. Without a terrain image, land takes the default land category and the provinces listed under terrain.json5's `terrain_override`.
- **Map.Loading.ProvinceMapProcessor** - Process loaded province map data. Supports BMP and PNG formats via auto-detection.
- **Map.Loading.DetailTextureArrayLoader** - Load terrain detail textures into Texture2DArray: scans Assets/Data/textures/terrain_detail/ for {index}_{name}.jpg/png files, supports 0-255 indices, missing textures filled with neutral gray (128,128,128), 512x512 per texture with mipmaps
- **Map.Loading.NoiseTextureGenerator** - Generate noise textures for terrain variation
- **Map.Loading.TerrainTypeTextureGenerator** - Generate terrain type textures from province data

### Loading/Images/
- **Map.Loading.Images.ImageParser** - Unified image parser, auto-detects PNG vs BMP format
- **Map.Loading.Images.PNGParser** - Low-level PNG file parsing
- **Map.Loading.Images.BMPParser** - Low-level BMP file parsing (legacy support)
- **Map.Loading.Images.TerrainImageLoader** - Load terrain.png/.bmp, uses ImageParser
- **Map.Loading.Images.HeightmapImageLoader** - Load heightmap.png/.bmp (R8 grayscale)
- **Map.Loading.Images.NormalMapImageLoader** - Load world_normal.png/.bmp (RGB24)

### Loading/Data/
- **Map.Loading.Data.TerrainColorMapper** - Map terrain colors to terrain types

---

## Simulation/
- **Map.Simulation.SimulationMapLoader** - Bridge between map loading and simulation layer
- **Map.Simulation.StateValidator** - Validate map state consistency

---

## Integration/
- **Map.Integration.MapDataIntegrator** - Coordinate province data integration (high-level orchestrator)
- **Map.Integration.ProvinceDataConverter** - Convert ProvinceMapLoader.LoadResult to ProvinceDataManager format
- **Map.Integration.ProvinceTextureSynchronizer** - Synchronize CPU province data with GPU textures
- **Map.Integration.ProvinceMetadataManager** - Manage province metadata (neighbors, terrain flags, coastal status)

---

## Compatibility/
- **Map.Compatibility.ProvinceMapping** - Old province mapping system (legacy)
- **Map.Compatibility.Map.Loading** - Old map loading code (legacy)

---

## Tests/
- **Map.Tests.MapDataIntegratorTests** - Test map data integration
- **Map.Tests.ProvinceIDEncoderTests** - Test ID encoding/decoding
- **Map.Tests.ProvinceMapLoaderTests** - Test province map loading

### Tests/Rendering/
- **Map.Tests.Rendering.TextureInfrastructureTests** - Test texture creation and management

### Tests/Simulation/
- **Map.Tests.Simulation.CommandSystemTests** - Test command execution on map
- **Map.Tests.Simulation.ProvinceStateTests** - Test ProvinceState operations
- **Map.Tests.Simulation.ProvinceSimulationTests** - Test province simulation logic

---

## Root/
- **Map.MapRenderer** - Single draw call map rendering
- **Map.MapRendererSetup** - Setup and configure MapRenderer
- **Map.MapTextureManager** - Facade for all map texture management
- **Map.FastAdjacencyScanner** - Fast province adjacency scanning
- **Map.Color32Comparer** - Color comparison for province detection
- **Map.MapDataIntegrator** - High-level map data integration coordinator
- **Map.SubdividedPlaneMeshGenerator** - Generate subdivided plane meshes for GPU tessellation support

---

## Quick Reference
**Update province visual?** → TextureUpdateBridge listens to events → Updates MapTextureManager
**Add new map mode?** → Implement IMapModeHandler (data) + optionally IMapModeColorizer (colors)
**Select province at mouse?** → ProvinceSelector.GetProvinceAtMouse() (texture lookup)
**Generate borders?** → BorderComputeDispatcher → IBorderRenderer from MapRendererRegistry
**Load map from file?** → MapDataLoader.LoadFromBitmap()
**Province neighbors?** → GPUProvinceNeighborDetector for large maps
**Custom renderer?** → Implement I*Renderer interface → Register in MapRendererRegistry → Reference by ID in VisualStyleConfiguration
**Available pluggable systems?** → IBorderRenderer, IHighlightRenderer, IFogOfWarRenderer, ITerrainRenderer, IMapModeColorizer

---

## Data Flow
```
Core.ProvinceSystem (state change)
    ↓
Core.EventBus (ProvinceOwnershipChangedEvent)
    ↓
Map.TextureUpdateBridge (listens)
    ↓
Map.MapTextureManager (updates texture)
    ↓
Map.MapRenderer (renders)
```

**IMPORTANT:** Map layer is presentation only and CANNOT modify Core simulation state. All state changes go through Core.Commands.

---

*Updated: 2026-01-24*
*Added: UnitPathRenderer for movement visualization*
