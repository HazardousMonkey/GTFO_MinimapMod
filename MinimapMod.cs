using BepInEx;
using BepInEx.Configuration;
using CellMenu;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using System;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using System.Collections.Generic;
using System.IO;
using Player;
using LevelGeneration;
using GTFO.API.Utilities;

// ============================================================
//  GTFO Minimap Mod
//  Displays the game's map as a small always-visible overlay.
//
//  Architecture (confirmed via UnityExplorer):
//  - CellUI_Camera renders ALL UI to a shared RenderTexture
//  - MapSprite is a SpriteRenderer (3D, not UI) on the UI layer
//  - Camera visibility determined by layer, not scene hierarchy
//
//  CRITICAL: MapHolder must NEVER be destroyed. CM_PageMap holds
//  internal references to CM_MapDrawPixel children inside MapHolder.
//  Destroying MapHolder causes CM_PageMap.OnEnable() to NRE when
//  it calls CM_MapDrawPixel.Hide() on those destroyed children.
//  Instead, Cleanup() always reparents MapHolder back to its
//  original parent and restores its original layer.
//
//  Initialization gate:
//  - PlayerLayer.activeSelf = player is alive and in gameplay
//  - PlayerManager.GetLocalPlayerAgent() != null = local player exists
//  - Both must be true before the minimap is built
//
//  Built for BepInEx 6.x IL2CPP / net6.0
// ============================================================

namespace MinimapMod {

    [BepInPlugin("minimap.HazardousMonkey", "MinimapMod", "1.1.0")]
    public class MinimapPlugin : BasePlugin {

        public static MinimapPlugin Instance { get; private set; }

        public static ConfigEntry<float>   MapScale;
        public static ConfigEntry<string>  MapBackgroundZoomColor;
        public static ConfigEntry<float>   OffsetX;
        public static ConfigEntry<float>   OffsetY;
        public static ConfigEntry<string>  AnchorX;
        public static ConfigEntry<string>  AnchorY;
        public static ConfigEntry<KeyCode> ToggleKey;
        public static ConfigEntry<KeyCode> ZoomKey;
        public static ConfigEntry<bool>    SuppressInventoryOnZoom;
        public static ConfigEntry<bool>    MapMatchPlayerRotation;
        public static ConfigEntry<string>  MapShape;
        public static ConfigEntry<int>     MapUpdateRate;
        public static ConfigEntry<int>     PlayerLineThickness;
        public static ConfigEntry<float>   PlayerIconScale;
        public static ConfigEntry<float>   MinimapObjectIconScale;
        public static ConfigEntry<bool>    ShowLocationLabel;
        public static ConfigEntry<string>  LocationLabelPosition;
        public static ConfigEntry<int>     LocationLabelFontSize;
        public static ConfigEntry<string>  LocationLabelFont;
        public static ConfigEntry<string>  LabelOutlineColor;
        public static ConfigEntry<float>   LabelOutlineThickness;

        public static ConfigEntry<bool>    DetectCombatState;

        // Drama-state label colors (each "R G B A", components 0.0-1.0)
        public static ConfigEntry<string>  ColorElevatorIdle;
        public static ConfigEntry<string>  ColorElevatorGoingDown;
        public static ConfigEntry<string>  ColorUndetected;
        public static ConfigEntry<string>  ColorEncounter;
        public static ConfigEntry<string>  ColorCombat;
        public static ConfigEntry<string>  ColorSurvival;
        public static ConfigEntry<string>  ColorIntentionalCombat;

        // Compass
        public static ConfigEntry<bool>   ShowCompass;
        public static ConfigEntry<int>    CompassFontSize;
        public static ConfigEntry<string> CompassNorthColor;
        public static ConfigEntry<string> CompassSouthColor;
        public static ConfigEntry<string> CompassEastColor;
        public static ConfigEntry<string> CompassWestColor;

        // Overlay appearance
        public static ConfigEntry<float>  MinimapOpacity;

        public const int MinimapLayer = 31;
        public static int UILayer = -1;

        // True when DimensionMaps (dev.aurirex.gtfo.dimensionmaps) is loaded.
        // Set once at Load() via the BepInEx plugin registry — the same check
        // DimensionMaps itself uses to detect BetterMaps.
        // When false: non-Reality dimensions have no map data, so the minimap
        // must be hidden while the player is outside Reality.
        public static bool DimensionMapsInstalled { get; private set; }

        public override void Load() {
            Instance = this;
            
            // This detects DimensionMaps install state:
            DimensionMapsInstalled = IL2CPPChainloader.Instance.Plugins
                .ContainsKey("dev.aurirex.gtfo.dimensionmaps");
            Log.LogInfo("[MinimapMod] DimensionMaps: " + (DimensionMapsInstalled ? "detected" : "not found") + ".");

            MapShape = Config.Bind("Shape and Position", "Shape", "Square",
                new ConfigDescription(
                    "Minimap shape.",
                    new AcceptableValueList<string>("Square", "Circle")));
            
            MapScale   = Config.Bind("Shape and Position", "Scale",   0.3f, "Size of the minimap panel as a fraction of screen size (0.1 - 1.0)");

            MinimapOpacity = Config.Bind("Shape and Position", "Opacity", 1f,
                new ConfigDescription(
                    "Overall opacity of the minimap overlay (0.0 = fully transparent, 1.0 = fully opaque).",
                    new AcceptableValueRange<float>(0f, 1f)));

            AnchorX = Config.Bind("Shape and Position", "AnchorX", "Right",
                new ConfigDescription(
                    "Horizontal screen edge to anchor the minimap to.",
                    new AcceptableValueList<string>("Left", "Right")));

            AnchorY = Config.Bind("Shape and Position", "AnchorY", "Bottom",
                new ConfigDescription(
                    "Vertical screen edge to anchor the minimap to.",
                    new AcceptableValueList<string>("Top", "Bottom")));
                    
            OffsetX = Config.Bind("Shape and Position", "OffsetX", 16f,
                "Distance in pixels inward from the chosen horizontal edge.");

            OffsetY = Config.Bind("Shape and Position", "OffsetY", 16f,
                "Distance in pixels inward from the chosen vertical edge.");

            MapMatchPlayerRotation = Config.Bind("General Functions", "Match player rotation (False disables compass)", true,
                "Minimap rotates to match your facing direction");

            ToggleKey = Config.Bind("General Functions", "ToggleKey", KeyCode.M,    "Key to show/hide the minimap");

            ZoomKey   = Config.Bind("General Functions", "ZoomKey",   KeyCode.LeftAlt,
                "Hold this key while scrolling to zoom the minimap.");

            SuppressInventoryOnZoom = Config.Bind("General Functions", "SuppressInventoryOnZoom", true,
                "Holding ZoomKey prevents weapon switching while scrolling. ");

            MapBackgroundZoomColor = Config.Bind("General Functions", "MapBackgroundZoomColor", "#ff9933",
                "Color of the minimap background while ZoomKey is held (hex #rrggbb)");

            PlayerLineThickness = Config.Bind("General Functions", "PlayerLineThickness", 5,
                "Thickness of player-to-player lines on the minimap in world units (0 = off)");

            PlayerIconScale = Config.Bind("General Functions", "PlayerIconScale", 2f,
                "Scale multiplier applied to player icons on the minimap 1.0 = game default, 2.0 = double size, etc");

            MinimapObjectIconScale = Config.Bind("General Functions", "MinimapObjectIconScale", 2f,
                "Scale multiplier applied to map object icons (doors, lockers, terminals, ladders, etc.) on the minimap. CM_MapSign items are excluded as they lack a centered origin. 1.0 = game default, 2.0 = double size, etc");

            MapUpdateRate = Config.Bind("General Functions", "UpdateRate", 0,
                "Frames between minimap data ticks. 0 = every frame (smoothest) Higher values reduce CPU cost but obviously will look worse");
            
            ShowLocationLabel = Config.Bind("Zone label", "ShowLocationLabel", true,
                "Reveal what Zone & Area you're in above the minimap. Updated every 0.25 seconds");

            LocationLabelPosition = Config.Bind("Zone label", "Label Position (might require Offset adjustment)", "Top",
                new ConfigDescription(
                    "Position of the zone label relative to the minimap edge. Top = floats above, Bottom = floats below.",
                    new AcceptableValueList<string>("Top", "Bottom")));

            LocationLabelFontSize = Config.Bind("Zone label", "LocationLabelFontSize", 24,
                "Font size of the Zone|Area label displayed near the minimap");

            LocationLabelFont = Config.Bind("Zone label", "Font", "Arial",
                "Font name for the Zone|Area label. Must be a Unity built-in resource name (e.g. \"Arial\"). Falls back to Arial if the name is not found.");

            LabelOutlineColor = Config.Bind("Zone label", "OutlineColor", "#000000",
                "Color of the text outline stroke (hex #rrggbb). Applied once at first level load — requires a game restart to change.");

            LabelOutlineThickness = Config.Bind("Zone label", "OutlineThickness", 2f,
                "Pixel radius of the text outline stroke. Applied once at first level load — requires a game restart to change.");

            DetectCombatState = Config.Bind("Zone label", "DetectCombatState (2 second delay)", true,
                "Zone label changes color to reflect the current drama state (Undetected, Scout wave, Door Alarm, etc). There's a 2 second delay in color changes to avoid balance concerns");

            ColorElevatorIdle = Config.Bind("Zone label", "ElevatorIdle", "#ffffff",
                "Level not yet started, obviously (hex #rrggbb)");

            ColorElevatorGoingDown = Config.Bind("Zone label", "ElevatorGoingDown", "#ffffff",
                "Level not yet started, obviously (hex #rrggbb)");

            ColorUndetected = Config.Bind("Zone label", "Undetected", "#1ae08c",
                "Label color while undetected (hex #rrggbb)");

            ColorEncounter = Config.Bind("Zone label", "Encounter", "#ffa600",
                "Label color while generally detected (hex #rrggbb)");

            ColorCombat = Config.Bind("Zone label", "Combat", "#ffff00",
                "Label color while fighting several sleepers (hex #rrggbb)");

            ColorSurvival = Config.Bind("Zone label", "Survival", "#00ffff",
                "Label color during Scout & Reactor waves (hex #rrggbb)");

            ColorIntentionalCombat = Config.Bind("Zone label", "IntentionalCombat", "#ff0000",
                "Label color during Door Alert wave (hex #rrggbb)");

            ShowCompass = Config.Bind("Compass", "Show Compass (Requires ► Match Player Rotation)", true,
                "Show N/S/E/W compass labels around the minimap edge. Most useful when MapMatchPlayerRotation is enabled.");

            CompassFontSize = Config.Bind("Compass", "FontSize", 22,
                "Font size for the compass direction labels.");

            CompassNorthColor = Config.Bind("Compass", "NorthColor", "#1ae08c",
                "Color of the North (N) compass label (hex #rrggbb) (Green = default).");

            CompassSouthColor = Config.Bind("Compass", "SouthColor", "#ff0000",
                "Color of the South (S) compass label (hex #rrggbb) (Red = default).");

            CompassEastColor = Config.Bind("Compass", "EastColor", "#3ca3ff",
                "Color of the East (E) compass label (hex #rrggbb) (Blue = default).");

            CompassWestColor = Config.Bind("Compass", "WestColor", "#ffe600",
                "Color of the West (W) compass label (hex #rrggbb) (Yellow = default).");

            ClassInjector.RegisterTypeInIl2Cpp<MinimapToggler>();

            new Harmony("minimap.HazardousMonkey").PatchAll();

            // Set up a filesystem watcher so config changes saved by an external
            // tool (e.g. Gale Mod Manager) are picked up while the game is running.
            // LiveEdit fires OnConfigFileChanged on a background thread, so we only
            // call Config.Reload() there — the actual Unity API work is deferred to
            // MinimapManager.LiveConfigTick(), which MinimapToggler.Update() calls on
            // the main thread whenever _configDirty is set.
            LiveEditListener cfgListener = LiveEdit.CreateListener(
                Paths.ConfigPath,
                Path.GetFileName(Config.ConfigFilePath),
                false);
            cfgListener.FileChanged += _ => {
                Config.Reload();
                MinimapManager.MarkConfigDirty();
            };

            Log.LogInfo("MinimapMod loaded.");
        }
    }


    // --------------------------------------------------------
    //  Manages the persistent Canvas that hosts the minimap UI.
    // --------------------------------------------------------
    public static class OverlayCanvasManager {

        public static GameObject CanvasRoot  { get; private set; }
        public static CanvasGroup CanvasGroup { get; private set; }

        public static void EnsureCreated() {
            if (CanvasRoot != null && CanvasRoot.Pointer != IntPtr.Zero) return;

            try {
                CanvasRoot = new GameObject("MinimapOverlayCanvas");
                GameObject.DontDestroyOnLoad(CanvasRoot);

                var canvas = CanvasRoot
                    .AddComponent(Il2CppType.Of<Canvas>())
                    .Cast<Canvas>();
                canvas.renderMode   = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 50;

                var scaler = CanvasRoot
                    .AddComponent(Il2CppType.Of<CanvasScaler>())
                    .Cast<CanvasScaler>();
                scaler.uiScaleMode         = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080);

                // CanvasGroup drives overall opacity without touching any individual
                // Graphic color channel — zoom-color and drama-state colors are unaffected.
                var cg = CanvasRoot
                    .AddComponent(Il2CppType.Of<CanvasGroup>())
                    .Cast<CanvasGroup>();
                cg.alpha                  = MinimapPlugin.MinimapOpacity.Value;
                cg.interactable           = false; // minimap never receives input
                cg.blocksRaycasts         = false; // don't steal clicks from game UI
                CanvasGroup               = cg;

            } catch (Exception ex) {
                Debug.LogError($"[MinimapMod] Failed to create overlay canvas: {ex}");
                CanvasRoot  = null;
                CanvasGroup = null;
            }
        }
    }


    // --------------------------------------------------------
    //  Tracks which Zone and Area the local player is currently in.
    //
    //  Data path:
    //    PlayerAgent.CourseNode (LG_CourseNode)
    //      → .m_area            (LG_Area)
    //          → .m_zone        (LG_Zone)  → Alias (int) + Layer.m_type (LG_LayerType)
    //          ↑ index in zone.m_areas determines the area letter (A, B, C…)
    //
    //  Checked every 0.25 seconds, not every frame, because the player
    //  rarely changes zone/area and the IL2CPP boundary crossing adds
    //  measurable overhead when done 60×/second. Using Time.time instead
    //  of a frame counter keeps the interval consistent across all
    //  frame rates.
    // --------------------------------------------------------
    public static class ZoneAreaTracker {

        public  static string CachedLabel   { get; private set; } = "";
        private const  float  _tickInterval = 0.25f;  // seconds between lookups
        private static float  _nextTickTime = 0f;

        // Force a fresh lookup (e.g. after level load).
        public static void Reset() {
            _nextTickTime = 0f;
            CachedLabel   = "";
        }

        // Call once per frame from MinimapToggler.Update().
        public static void Tick() {
            if (Time.time < _nextTickTime) return;
            _nextTickTime = Time.time + _tickInterval;
            CachedLabel   = BuildLabel();
        }

        private static string LayerSuffix(LG_LayerType type) {
            switch (type) {
                case LG_LayerType.SecondaryLayer: return "b";
                case LG_LayerType.ThirdLayer:     return "c";
                default:                          return "";  // MainLayer — no suffix
            }
        }

        private static string BuildLabel() {
            try {
                // Use MinimapManager's cached agent — avoids a redundant GetLocalPlayerAgent()
                // IL2CPP call every 0.25 s when MinimapManager already refreshes this lazily.
                var agent = MinimapManager.LocalPlayerAgent;
                if (agent == null || agent.Pointer == IntPtr.Zero) return "";

                var courseNode = agent.CourseNode;
                if (courseNode == null || courseNode.Pointer == IntPtr.Zero) return "";

                var area = courseNode.m_area;
                if (area == null || area.Pointer == IntPtr.Zero) return "";

                var zone = area.m_zone;
                if (zone == null || zone.Pointer == IntPtr.Zero) return "";

                // zone.Alias is the designer-assigned number shown in the warbriefing (e.g. 135).
                // zone.Layer.m_type is LG_LayerType: Main = no suffix, Secondary = "b", etc.
                string layerSuffix = zone.Layer != null ? LayerSuffix(zone.Layer.m_type) : "";
                string zoneStr = $"Zone {zone.Alias}{layerSuffix}";

                // Determine area letter by finding this LG_Area's index in
                // the zone's ordered area list (index 0 = A, 1 = B, etc.).
                string areaStr = "Area ?";
                var areas = zone.m_areas;
                if (areas != null) {
                    for (int i = 0; i < areas.Count; i++) {
                        try {
                            var a = areas[i];
                            if (a != null && a.Pointer == area.Pointer) {
                                areaStr = "Area " + (char)('A' + i);
                                break;
                            }
                        } catch {
                            // Slot may be null/stale during zone streaming; skip it.
                        }
                    }
                }

                return $"{zoneStr}  |  {areaStr}";

            } catch (Exception ex) {
                Debug.LogWarning($"[MinimapMod] ZoneAreaTracker.BuildLabel failed: {ex.Message}");
                return "";
            }
        }
    }


    // --------------------------------------------------------
    //  Core minimap logic.
    // --------------------------------------------------------
    public static class MinimapManager {

        public static GameObject BackgroundPanel { get; private set; }
        public static GameObject MinimapDisplay  { get; private set; }


        public static CM_PageMap MapPageInstance;


        // Suppresses OnEnable/OnDisable patches during TickMapUpdate
        public static bool IsTickingUpdate = false;
        public static bool IsFullMapOpen   => _isFullMapOpen;
        // Read by MinimapToggler.Update() to gate ZoneAreaTracker.Tick() —
        // avoids all label-related IL2CPP work when the label is disabled.
        public static bool IsLabelEnabled  => _cfgShowLocationLabel;
        // Read by ZoneAreaTracker.BuildLabel() to avoid a redundant
        // GetLocalPlayerAgent() IL2CPP call — MinimapManager already caches this.
        public static PlayerAgent LocalPlayerAgent => _localPlayerAgent;


        // Set by the LiveEdit file-watcher callback (background thread) and consumed
        // by MinimapToggler.Update() (main thread). volatile ensures the write is
        // visible across threads without a full lock.
        private static volatile bool _configDirty = false;
        public  static void MarkConfigDirty()    => _configDirty = true;
        // Atomically reads and clears the flag. Returns true once per file-change event.
        public  static bool ConsumeConfigDirty() {
            if (!_configDirty) return false;
            _configDirty = false;
            return true;
        }


        // Cached directly from CM_PageMap.Setup(__instance) so FindMapPage()
        // works before Tab has ever been pressed. CM_PageMap_CellUI(Clone) is
        // inactive until the first Tab press, so GameObject.Find can never
        // return it; the __instance reference bypasses the active constraint.
        private static CM_PageMap _cachedMapPage;

        public static void CacheMapPage(CM_PageMap page) => _cachedMapPage = page;

        // Called by MinimapToggler.RefreshLayerCaches() when PlayerLayer is (re)found.
        // Passing null is safe — CheckToggle() guards with a null check before reading activeSelf.
        public static void SetChatBoxActive(GameObject go) => _chatBoxActive = go;


        private static bool          _isVisible     = true;
        private static bool          _isFullMapOpen = false;
        private static bool          _isMenuLayerActive = false;

        // True while the local player is in a non-Reality dimension AND DimensionMaps
        // is not installed. In that state there is no map data for the current
        // dimension, so the minimap overlay is suppressed entirely.
        private static bool _isInNonRealityDimension = false;


        // Tracks whether the camera should be on per PlayerLayer state.
        // Used by SetMinimapCameraForTick to avoid pulsing when the player is dead.
        private static bool _isCameraEnabledByPlayerLayer = false;


        // Guards the deferred ApplyPlayerIconScale() call in TickMapUpdate().
        // CM_MapSyncPlayerGUIItem children are spawned by CM_PageMap.Update() at an
        // indeterminate point after InitFromMapPage, so we can't apply the scale at
        // init time. TickMapUpdate retries until at least one icon is present, then
        // sets this flag so the work is never repeated until the next Cleanup().
        private static bool _playerIconScaleApplied = false;


        // Guards the deferred ApplyObjectIconScale() call in TickMapUpdate().
        // The CM_MapZoneGUIItem → AreaRoot → GUIObjRoot subtree is built by
        // CM_PageMap.Update() after init, so the same deferred pattern applies.
        // CM_MapSign children of GUIObjRoot are always excluded — they have no centered
        // origin so scaling them causes positional drift.
        private static bool _objectIconScaleApplied = false;


        private static Camera        _minimapCamera;
        private static RenderTexture _minimapRT;


        // Remembered zoom levels for each view mode.
        // Initialised once to CM_PageMap's default (2) and never reset by
        // Cleanup() so each mode remembers where the player left it.
        private static float _minimapScale  = 2f;
        private static float _fullmapScale  = 2f;


        private static GameObject _mapHolderHost;
        private static GameObject _mapHolderInstance;

        // Stored so Cleanup() can return MapHolder to its original parent.
        // CM_PageMap holds internal references to MapHolder's children and
        // will NRE if those children are destroyed. We must RESTORE not DESTROY.
        private static Transform  _mapHolderOriginalParent;
        private static int        _mapHolderOriginalLayer = 5; // UI layer default


        // Pre-allocated flat list of every GameObject under MapHolder.
        // Rebuilt only when MapHolder's direct child count changes, then used
        // by SetLayerFlat() instead of a recursive walk on every Tab open/close.
        private static readonly List<GameObject> _mapHolderAllObjects = new List<GameObject>(64);

        // Tracks the direct child count of _mapHolderInstance at the last rebuild.
        // -1 forces a rebuild on the very first tick after each init/cleanup cycle.
        private static int _cachedMapHolderChildCount = -1;


        // Player-centering: MapMover is repositioned every frame so the
        // local player's map marker stays at the center of the minimap.
        private static Transform _mapMover;
        private static Transform _mapMoverElements;
        // Cached once found — the local player marker never changes identity
        // mid-mission, so one successful lookup is enough.
        private static Transform _localPlayerMapItem;
        // Cached once found — player agent identity never changes mid-mission.
        // Read every frame for rotation; caching avoids a repeated IL2CPP call.
        private static PlayerAgent _localPlayerAgent;

        // PlayerLocomotion component on the local player — populated lazily from
        // _localPlayerAgent inside CheckToggle(). Nulled in Cleanup() alongside
        // _localPlayerAgent since both live on the same per-level player object.
        private static PlayerLocomotion _localPlayerLoco;

        // Active sub-object of PUI_GameEventLog_CellUI(Clone): the chat input panel.
        // Set once by MinimapToggler.RefreshLayerCaches() when PlayerLayer is found;
        // re-set if PlayerLayer itself is ever re-cached.
        // activeSelf == true means the player is typing — toggle is suppressed.
        private static GameObject _chatBoxActive;

        // Sentinel for dimension-change detection.
        // Initialised to -1 (never a valid eDimensionIndex) so the first frame
        // after init always triggers SyncActiveDimension, snapping the correct
        // MapDetailsUI(Clone)_X and zone-root pair into the active state even if
        // the player loaded directly into a non-Reality dimension.
        private static eDimensionIndex _lastKnownDimension = (eDimensionIndex)(-1);


        // MapSprite grid-hiding state.
        // We manually instance each sharedMaterial (new Material(sharedMaterial))
        // because IL2CPP does not reliably auto-instance via sr.material, which
        // caused our earlier SetTexture calls to silently no-op on the wrong object.
        //
        // Parallel lists — one entry per MapSprite found under MapHolder.
        // There is always at least one (base game), and one per active dimension
        // when DimensionMaps is running (MapDetailsUI(Clone)_Reality,
        // MapDetailsUI(Clone)_Dimension_1, etc.).
        private static readonly List<SpriteRenderer> _mapSpriteRenderers  = new List<SpriteRenderer>(2);
        private static readonly List<Material>       _mapSpriteMats       = new List<Material>(2);
        private static readonly List<Texture>        _gridTileOriginals   = new List<Texture>(2);

        // Reusable 1×1 transparent texture used to blank _GridTile in minimap mode.
        // Allocated once — contents never change, so there's no reason to recreate
        // it on every map close or PatchMapSpriteMaterial call.
        private static readonly Texture2D _blankGridTile = CreateBlankGridTile();
        private static Texture2D CreateBlankGridTile() {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, Color.clear);
            t.Apply();
            return t;
        }


        // Per-player line renderers. One entry per non-local CM_MapSyncPlayerGUIitem.
        // Rebuilt whenever the live player count changes (join/leave mid-mission).
        private static readonly List<GameObject>   _playerLineObjects   = new List<GameObject>(4);
        // Parallel caches populated at pool-build time — avoids per-frame
        // GetComponent, GetComponentInChildren, Transform.Find, and name-string
        // allocations that would otherwise cross the IL2CPP boundary every frame.
        private static readonly List<Transform>    _cachedPlayerItems   = new List<Transform>(4);
        private static readonly List<LineRenderer> _cachedLineRenderers = new List<LineRenderer>(4);
        // Index into _mapHolderAllObjects where this pool's GOs begin.
        // Recorded just before the first Add so DestroyPlayerLines can truncate
        // the tail in O(1) instead of calling List.Remove (O(n)) per entry.
        // -1 means no entries have been appended yet.
        private static int _playerLineInsertionIndex = -1;

        // Cached once — Shader.Find scans all loaded shaders by name and is
        // non-trivial. Player pool rebuilds are rare but there's no reason to
        // repeat the scan each time.
        private static Shader _spriteDefaultShader = null;

        // Throttle for the player-count poll. The count loop crosses the IL2CPP
        // boundary on every MapMoverElements child every frame, which compounds at
        // high refresh rates. One second is more than responsive enough for a
        // join/leave event, and supports modded player counts beyond the base four.
        // Reset to 0 on any rebuild so a rapid second join is caught immediately.
        private static float _playerCountNextCheckTime = 0f;


        // Label displayed just outside the minimap panel showing current Zone/Area.
        private static Text        _locationLabel;
        private static string      _lastLabelText    = null;                      // dirty-check: avoids canvas invalidation on unchanged text
        private static DRAMA_State _lastDramaState   = DRAMA_State.Exploration;   // the state whose color is currently displayed
        private static DRAMA_State _pendingDramaState = DRAMA_State.Exploration;  // most-recently-seen state awaiting debounce commit
        private static float       _pendingStateTime  = -1f;                      // Time.time when _pendingDramaState was last updated; -1 = no pending change


        // Cached Graphic on BackgroundPanel (Image or mask Image) used to flash the
        // zoom color. Storing the component avoids a GetComponent call every frame.
        private static Graphic _backgroundGraphic = null;

        // Outline Image that sits behind BackgroundPanel's content and expands
        // slightly beyond its edges to form a border. Same zoom-key driven lifecycle.
        private static Graphic _borderGraphic = null;

        // Tracks the last ZoomKey held state so we only write color on transitions.
        private static bool _wasZoomHeld = false;

        // Zoom colors parsed once when first needed and cached — the config cannot
        // change mid-session so re-parsing on every key transition is wasteful.
        // null sentinel means "not yet parsed"; Cleanup() resets them so the next
        // level load re-parses in case the user edited the config between sessions.
        private static Color? _cachedZoomColor   = null;
        private static Color? _cachedBorderColor = null;

        // Circle mask sprite — generated once and reused across level loads.
        // CreateCircleSprite allocates a 256×256 texture and uploads it to the GPU;
        // there's no reason to repeat that work since the shape never changes.
        private static Sprite _circleSprite = null;


        // --------------------------------------------------------
        //  Compass: four cardinal-direction labels (N/S/E/W) orbiting
        //  the minimap edge.
        //
        //  CompassRoot is a RectTransform child of BackgroundPanel (the
        //  overlay Canvas). Its label children are repositioned every
        //  frame by UpdateCompassPositions() using the same playerY
        //  value that drives _mapHolderHost's Z rotation, so N always
        //  points toward true north regardless of player facing — the
        //  same semantic result as parenting CompassRoot to MapHolder
        //  in world-space, but implemented in Canvas space to avoid the
        //  scale/position coupling that world-space TextMesh would require.
        // --------------------------------------------------------
        private static GameObject      _compassRoot       = null;
        private static RectTransform[] _compassLabelRects = null;
        private static float           _compassRadius     = 0f;
        // Last playerY written to the host rotation and compass labels.
        // float.NaN is the sentinel meaning "never written" — Mathf.Approximately
        // returns false when either argument is NaN, so the first frame always writes.
        private static float           _lastCompassY      = float.NaN;


        // Cached hot-path config values — read once per level load via CacheHotConfig().
        // BepInEx ConfigEntry<T>.Value does a dictionary lookup on every read; caching
        // these values avoids that overhead on the several methods called every frame.
        // Defaults match the config defaults so the cache is safe before first init.
        private static KeyCode _cfgToggleKey           = KeyCode.M;
        public  static KeyCode _cfgZoomKey             = KeyCode.LeftAlt; // public: read by scroll/inventory patches
        private static int     _cfgPlayerLineThickness = 5;
        private static bool    _cfgShowLocationLabel   = true;
        private static bool    _cfgDetectCombatState   = true;
        private static bool    _cfgMatchRotation       = true;
        private static bool    _cfgShowCompass         = true;
        public  static bool    _cfgSuppressInventory   = true; // public: read by inventory patch


        // --------------------------------------------------------
        //  Live-config snapshot — one field per watched ConfigEntry.
        //  Populated by SnapshotLiveConfig() at init time (via
        //  CacheHotConfig) and compared by LiveConfigTick() each second.
        //  When a value diverges from its snapshot the change is applied
        //  and the snapshot is updated.
        // --------------------------------------------------------
        // Layout
        private static float   _snapMapScale;
        private static string  _snapMapShape;
        private static string  _snapAnchorX;
        private static string  _snapAnchorY;
        private static float   _snapOffsetX;
        private static float   _snapOffsetY;
        // Zoom color
        private static string  _snapMapBackgroundZoomColor;
        // Keys / input
        private static KeyCode _snapToggleKey;
        private static KeyCode _snapZoomKey;
        private static bool    _snapSuppressInventory;
        private static bool    _snapMatchRotation;
        // Map tick rate — snapshot kept in sync by LiveConfigTick; read by MinimapToggler.Update
        // via the SnapMapUpdateRate property to avoid a BepInEx lookup every frame.
        private static int     _snapMapUpdateRate;
        public  static int     SnapMapUpdateRate => _snapMapUpdateRate;
        // Player display
        private static int     _snapPlayerLineThickness;
        private static float   _snapPlayerIconScale;
        private static float   _snapMinimapObjectIconScale;
        // Zone label
        private static bool    _snapShowLocationLabel;
        private static string  _snapLocationLabelPosition;
        private static int     _snapLocationLabelFontSize;
        private static string  _snapLocationLabelFont;
        private static string  _snapLabelOutlineColor;
        private static float   _snapLabelOutlineThickness;
        // Combat state
        private static bool    _snapDetectCombatState;
        private static string  _snapColorElevatorIdle;
        private static string  _snapColorElevatorGoingDown;
        private static string  _snapColorUndetected;
        private static string  _snapColorEncounter;
        private static string  _snapColorCombat;
        private static string  _snapColorSurvival;
        private static string  _snapColorIntentionalCombat;
        // Pre-parsed Color values for each drama state.
        // Populated by SnapshotLiveConfig() at init and by the dramaDirty branch of
        // LiveConfigTick() on live config changes. GetDramaStateColor() reads these
        // directly, avoiding a BepInEx dictionary lookup + string parse on every
        // drama-state transition.
        private static Color   _cachedColorElevatorIdle;
        private static Color   _cachedColorElevatorGoingDown;
        private static Color   _cachedColorUndetected;
        private static Color   _cachedColorEncounter;
        private static Color   _cachedColorCombat;
        private static Color   _cachedColorSurvival;
        private static Color   _cachedColorIntentionalCombat;
        // Fallback color for unrecognized DRAMA_State values. Allocated once as a
        // static readonly so GetDramaStateColor never heap-allocates on the default branch.
        private static readonly Color _cachedColorDramaDefault = new Color(0.90f, 0.90f, 0.90f, 1f);
        // Compass
        private static bool    _snapShowCompass;
        private static int     _snapCompassFontSize;
        private static string  _snapCompassNorthColor;
        private static string  _snapCompassSouthColor;
        private static string  _snapCompassEastColor;
        private static string  _snapCompassWestColor;

        // Overlay appearance
        private static float   _snapMinimapOpacity;



        // Called from Patch_CM_PageMap_Setup and InitFromMapPage to refresh
        // the above cache at the start of each level load.
        public static void CacheHotConfig() {
            _cfgToggleKey           = MinimapPlugin.ToggleKey.Value;
            _cfgZoomKey             = MinimapPlugin.ZoomKey.Value;
            _cfgPlayerLineThickness = MinimapPlugin.PlayerLineThickness.Value;
            _cfgShowLocationLabel   = MinimapPlugin.ShowLocationLabel.Value;
            _cfgDetectCombatState   = MinimapPlugin.DetectCombatState.Value;
            _cfgMatchRotation       = MinimapPlugin.MapMatchPlayerRotation.Value;
            _cfgShowCompass         = MinimapPlugin.ShowCompass.Value;
            _cfgSuppressInventory   = MinimapPlugin.SuppressInventoryOnZoom.Value;
            // Reset live-config snapshots so LiveConfigTick sees the current values
            // as baseline and doesn't re-apply every entry on the first tick.
            SnapshotLiveConfig();
        }


        // --------------------------------------------------------
        //  Captures the current value of every watched ConfigEntry
        //  into the snapshot fields. Call this whenever a full init
        //  or re-init occurs so LiveConfigTick doesn't fire spuriously
        //  on values that were always valid.
        // --------------------------------------------------------
        private static void SnapshotLiveConfig() {
            _snapMapScale                = MinimapPlugin.MapScale.Value;
            _snapMapShape                = MinimapPlugin.MapShape.Value;
            _snapAnchorX                 = MinimapPlugin.AnchorX.Value;
            _snapAnchorY                 = MinimapPlugin.AnchorY.Value;
            _snapOffsetX                 = MinimapPlugin.OffsetX.Value;
            _snapOffsetY                 = MinimapPlugin.OffsetY.Value;
            _snapMapBackgroundZoomColor  = MinimapPlugin.MapBackgroundZoomColor.Value;
            _snapToggleKey               = MinimapPlugin.ToggleKey.Value;
            _snapZoomKey                 = MinimapPlugin.ZoomKey.Value;
            _snapSuppressInventory       = MinimapPlugin.SuppressInventoryOnZoom.Value;
            _snapMatchRotation           = MinimapPlugin.MapMatchPlayerRotation.Value;
            _snapMapUpdateRate           = MinimapPlugin.MapUpdateRate.Value;
            _snapPlayerLineThickness     = MinimapPlugin.PlayerLineThickness.Value;
            _snapPlayerIconScale         = MinimapPlugin.PlayerIconScale.Value;
            _snapMinimapObjectIconScale  = MinimapPlugin.MinimapObjectIconScale.Value;
            _snapShowLocationLabel       = MinimapPlugin.ShowLocationLabel.Value;
            _snapLocationLabelPosition   = MinimapPlugin.LocationLabelPosition.Value;
            _snapLocationLabelFontSize   = MinimapPlugin.LocationLabelFontSize.Value;
            _snapLocationLabelFont       = MinimapPlugin.LocationLabelFont.Value;
            _snapLabelOutlineColor       = MinimapPlugin.LabelOutlineColor.Value;
            _snapLabelOutlineThickness   = MinimapPlugin.LabelOutlineThickness.Value;
            _snapDetectCombatState       = MinimapPlugin.DetectCombatState.Value;
            _snapColorElevatorIdle       = MinimapPlugin.ColorElevatorIdle.Value;
            _snapColorElevatorGoingDown  = MinimapPlugin.ColorElevatorGoingDown.Value;
            _snapColorUndetected         = MinimapPlugin.ColorUndetected.Value;
            _snapColorEncounter          = MinimapPlugin.ColorEncounter.Value;
            _snapColorCombat             = MinimapPlugin.ColorCombat.Value;
            _snapColorSurvival           = MinimapPlugin.ColorSurvival.Value;
            _snapColorIntentionalCombat  = MinimapPlugin.ColorIntentionalCombat.Value;
            // Parse the drama-state color strings once into the Color cache so that
            // GetDramaStateColor() never has to touch BepInEx or call ParseColor.
            _cachedColorElevatorIdle       = ParseColor(_snapColorElevatorIdle,      new Color(0.75f, 0.75f, 0.75f, 1f), "ColorElevatorIdle");
            _cachedColorElevatorGoingDown  = ParseColor(_snapColorElevatorGoingDown, new Color(0.75f, 0.75f, 0.75f, 1f), "ColorElevatorGoingDown");
            _cachedColorUndetected         = ParseColor(_snapColorUndetected,         new Color(0.10f, 0.88f, 0.55f, 1f), "ColorUndetected");
            _cachedColorEncounter          = ParseColor(_snapColorEncounter,          new Color(1.00f, 0.55f, 0.10f, 1f), "ColorEncounter");
            _cachedColorCombat             = ParseColor(_snapColorCombat,             new Color(1.00f, 1.00f, 0f, 1f), "ColorCombat");
            _cachedColorSurvival           = ParseColor(_snapColorSurvival,           new Color(0.85f, 0.05f, 0.05f, 1f), "ColorSurvival");
            _cachedColorIntentionalCombat  = ParseColor(_snapColorIntentionalCombat,  new Color(1.00f, 0.35f, 0.10f, 1f), "ColorIntentionalCombat");
            _snapShowCompass             = MinimapPlugin.ShowCompass.Value;
            _snapCompassFontSize         = MinimapPlugin.CompassFontSize.Value;
            _snapCompassNorthColor       = MinimapPlugin.CompassNorthColor.Value;
            _snapCompassSouthColor       = MinimapPlugin.CompassSouthColor.Value;
            _snapCompassEastColor        = MinimapPlugin.CompassEastColor.Value;
            _snapCompassWestColor        = MinimapPlugin.CompassWestColor.Value;
            _snapMinimapOpacity          = MinimapPlugin.MinimapOpacity.Value;
        }


        // --------------------------------------------------------
        //  Finds CM_PageMap in the scene without requiring Tab.
        //  Called when PlayerLayer becomes active and a local player
        //  agent exists, enabling auto-initialization on level start.
        //
        //  Priority order:
        //   1. _cachedMapPage — set by Patch_CM_PageMap_Setup via CacheMapPage().
        //      Always valid, even when CM_PageMap_CellUI(Clone) is inactive.
        //   2. GameObject.Find fallbacks — for the case where Tab was opened
        //      before Setup fired (rare) and the object is now active.
        // --------------------------------------------------------
        public static CM_PageMap FindMapPage() {
            // 1. Fast path — live reference cached directly from CM_PageMap.Setup.
            //    CM_PageMap_CellUI(Clone) is inactive until first Tab press, so
            //    GameObject.Find would silently miss it. This bypasses that entirely.
            if (_cachedMapPage != null && _cachedMapPage.Pointer != IntPtr.Zero)
                return _cachedMapPage;

            // 2. Fallback: object may now be active if Tab was already opened.
            var go = GameObject.Find("CM_PageMap_CellUI(Clone)");
            if (go == null)
                go = GameObject.Find("CM_PageMap_CellUI");
            if (go != null) {
                var page = go.GetComponent<CM_PageMap>();
                if (page != null) return page;
            }

            var gui = GameObject.Find("GUI");
            if (gui == null) return null;

            Transform cam = gui.transform.Find("CellUI_Camera(Clone)");
            if (cam == null) cam = gui.transform.Find("CellUI_Camera");
            if (cam == null) return null;

            Transform menuLayer = cam.Find("MainMenuLayer");
            if (menuLayer == null) return null;

            for (int i = 0; i < menuLayer.childCount; i++) {
                var page = menuLayer.GetChild(i).GetComponent<CM_PageMap>();
                if (page != null) return page;
            }

            return null;
        }


        public static void InitFromMapPage(CM_PageMap mapPage) {

            if (mapPage == null || mapPage.Pointer == IntPtr.Zero) {
                Debug.LogWarning("[MinimapMod] mapPage pointer was zero — skipping.");
                return;
            }

            // Refresh hot-path config cache so every frame method reads
            // current values for the new session without per-frame lookups.
            CacheHotConfig();

            OverlayCanvasManager.EnsureCreated();

            if (OverlayCanvasManager.CanvasRoot == null ||
                OverlayCanvasManager.CanvasRoot.Pointer == IntPtr.Zero) {
                Debug.LogError("[MinimapMod] CanvasRoot unavailable.");
                return;
            }

            try {

                // Restore any previous MapHolder before rebuilding
                Cleanup();

                MapPageInstance = mapPage;
                _isFullMapOpen  = false;

                // -- Step 1: Find CellUI_Camera --
                Camera uiCamera = null;
                var cameraGO = GameObject.Find("CellUI_Camera(Clone)");
                if (cameraGO == null)
                    cameraGO = GameObject.Find("CellUI_Camera");
                if (cameraGO != null)
                    uiCamera = cameraGO.GetComponent<Camera>();

                if (uiCamera == null) {
                    foreach (var cam in Camera.allCameras) {
                        if (cam.gameObject.layer == LayerMask.NameToLayer("UI") &&
                            cam.targetTexture != null) {
                            uiCamera = cam;
                            break;
                        }
                    }
                }

                if (uiCamera == null) {
                    Debug.LogError("[MinimapMod] Could not find CellUI_Camera.");
                    return;
                }

                MinimapPlugin.UILayer = LayerMask.NameToLayer("UI");

                // -- Step 2: Find MapHolder --
                Transform pageRoot  = mapPage.transform;
                Transform mapHolder = pageRoot.Find("MapHolder");

                if (mapHolder == null) {
                    Debug.LogError("[MinimapMod] Could not find MapHolder.");
                    return;
                }

                // Store original parent and layer — REQUIRED for safe Cleanup().
                // MapHolder must be returned here on cleanup, never destroyed,
                // because CM_PageMap holds live references to its children.
                _mapHolderOriginalParent = mapHolder.parent;
                _mapHolderOriginalLayer  = mapHolder.gameObject.layer;
                _mapHolderInstance       = mapHolder.gameObject;

                // Cache the MapMover and MapMoverElements transforms used every
                // frame by CenterOnLocalPlayer(). MapMover is the direct child of
                // MapHolder that is repositioned to pan the map; MapMoverElements
                // holds all player/enemy markers as children.
                _mapMover         = mapHolder.Find("MapMover");
                _mapMoverElements = _mapMover != null ? _mapMover.Find("MapMoverElements") : null;
                _localPlayerMapItem = null; // clear stale cache from previous level

                // PatchMapSpriteMaterial() is NOT called here — MapSprite is added to
                // MapHolder by CM_PageMap.Update() at an indeterminate point after init,
                // so calling it now reliably produces a "SpriteRenderer not found" warning
                // every tick until it arrives. The TickMapUpdate retry loop owns this
                // responsibility and will call it as soon as MapSprite is ready.

                if (_mapMover == null)
                    Debug.LogWarning("[MinimapMod] MapMover not found — player centering disabled.");
                else if (_mapMoverElements == null)
                    Debug.LogWarning("[MinimapMod] MapMoverElements not found — player centering disabled.");

                if (_mapHolderHost == null) {
                    _mapHolderHost = new GameObject("MinimapMapHolderHost");
                    GameObject.DontDestroyOnLoad(_mapHolderHost);
                }

                // Move to our persistent host so MainMenuLayer deactivation
                // does not disable MapHolder and blank the minimap
                mapHolder.SetParent(_mapHolderHost.transform, true);
                _mapHolderHost.SetActive(true);

                // Build flat cache of all MapHolder objects once so runtime
                // layer switches (Tab open/close) iterate a pre-built list
                // instead of walking the tree every time.
                _mapHolderAllObjects.Clear();
                CollectAllChildren(_mapHolderInstance, _mapHolderAllObjects);
                SetLayerFlat(MinimapPlugin.MinimapLayer);

                // -- Step 3: Create dedicated RenderTexture --
                int rtW = uiCamera.targetTexture != null ? uiCamera.targetTexture.width  : 1920;
                int rtH = uiCamera.targetTexture != null ? uiCamera.targetTexture.height : 1080;
                _minimapRT = new RenderTexture(rtW, rtH, 16);
                _minimapRT.Create();

                // -- Step 4: Create dedicated minimap camera --
                var minimapCamGO = new GameObject("MinimapCamera");
                GameObject.DontDestroyOnLoad(minimapCamGO);
                minimapCamGO.transform.position = uiCamera.transform.position;
                minimapCamGO.transform.rotation = uiCamera.transform.rotation;

                _minimapCamera = minimapCamGO
                    .AddComponent(Il2CppType.Of<Camera>())
                    .Cast<Camera>();

                _minimapCamera.orthographic     = uiCamera.orthographic;
                _minimapCamera.orthographicSize  = uiCamera.orthographicSize;
                _minimapCamera.nearClipPlane    = uiCamera.nearClipPlane;
                _minimapCamera.farClipPlane     = uiCamera.farClipPlane;
                _minimapCamera.clearFlags       = CameraClearFlags.SolidColor;
                _minimapCamera.backgroundColor  = new Color(0, 0, 0, 0);
                _minimapCamera.cullingMask      = 1 << MinimapPlugin.MinimapLayer;
                _minimapCamera.targetTexture    = _minimapRT;
                _minimapCamera.depth            = uiCamera.depth + 1;
                _minimapCamera.aspect           = 1f;
                _minimapCamera.enabled          = true;
                // Cleanup() resets _isCameraEnabledByPlayerLayer to false. If PlayerLayer
                // became active before gameStateReady, OnPlayerLayerStateChanged(true)
                // already fired — setting _wasPlayerLayerOn = true before init ran — so
                // no transition is detected post-Cleanup and the flag stays false.
                // Restore it here: InitFromMapPage is only called when playerLayerActive
                // is true (enforced by the Update() gate), so this is always correct.
                _isCameraEnabledByPlayerLayer   = true;

                // -- Step 5: Build UI --
                BuildUI();

                // -- Step 6: Apply initial minimap scale --
                // _minimapScale persists across level loads so the player's last zoom
                // is remembered, but the scale is never applied to the new MapHolder
                // instance or to m_scaleCurrent until explicitly set here.
                // Without this, MapHolder retains whatever localScale CM_PageMap left
                // on it (typically 1), so the map renders at the wrong zoom until the
                // player manually scrolls.
                _mapHolderInstance.transform.localScale = new Vector3(_minimapScale, _minimapScale, 1f);
                MapPageInstance.m_scaleCurrent = _minimapScale;

                // -- Step 7: Sync label color to current drama state --
                // _lastDramaState is reset to Exploration by Cleanup(). On subsequent
                // level loads the label component is reused (DDOL) and retains the
                // color from the previous session. UpdateLocationLabel's dirty-check
                // only writes when currentState != _lastDramaState, so if the current
                // state is Exploration the label never updates; any other state is
                // silently wrong until the 2-second debounce commits.
                // Snap both fields and write the color now so the label is correct
                // from the very first visible frame — identical to the pattern used
                // in LiveConfigTick when DetectCombatState is toggled on.
                if (_cfgDetectCombatState &&
                    _locationLabel != null && _locationLabel.Pointer != IntPtr.Zero) {
                    DRAMA_State cur = DramaManager.CurrentStateEnum;
                    _locationLabel.color = GetDramaStateColor(cur);
                    _lastDramaState    = cur;
                    _pendingDramaState = cur;
                    _pendingStateTime  = -1f;
                }

                // Evaluate full visibility now that the camera and panel are both live.
                // On subsequent level loads BuildUI() takes the fast path (BackgroundPanel
                // already exists) and returns without touching its active state.
                // Cleanup() ran at the top of this method and set the panel inactive;
                // without this call the panel would stay hidden indefinitely after the
                // first level load.
                RefreshPanelVisibility();

            } catch (Exception ex) {
                Debug.LogError($"[MinimapMod] Exception in InitFromMapPage: {ex}");
                Cleanup();
            }
        }


        // Restores MapHolder to its original parent and layer, then
        // destroys only the objects we created (camera, RT, UI panel).
        // MapHolder is NEVER destroyed because CM_PageMap holds live
        // references to its CM_MapDrawPixel children — destroying them
        // causes CM_PageMap.OnEnable() to NRE on the next level load.
        public static void Cleanup() {

            // Restore MapHolder to original parent and layer FIRST,
            // before anything else is torn down
            if (_mapHolderInstance != null &&
                _mapHolderInstance.Pointer != IntPtr.Zero &&
                _mapHolderOriginalParent != null) {
                _mapHolderInstance.transform.SetParent(_mapHolderOriginalParent, true);
                // Use flat list if populated, fall back to recursive for safety
                // (flat list may be empty if Cleanup fires before init completes)
                if (_mapHolderAllObjects.Count > 0)
                    SetLayerFlat(_mapHolderOriginalLayer);
                else
                    SetLayerRecursively(_mapHolderInstance, _mapHolderOriginalLayer);
            }
            _mapHolderAllObjects.Clear();
            _cachedMapHolderChildCount = -1;
            _mapHolderInstance       = null;
            _mapHolderOriginalParent = null;

            // Restore the original sharedMaterial (with its _GridTile intact) to
            // every renderer we instanced before releasing our material objects.
            // This ensures the next level load sees unmodified shared materials.
            // _mapSpriteRenderers and _mapSpriteMats are always populated together in
            // PatchMapSpriteMaterial, so their counts are always in sync.
            for (int i = 0; i < _mapSpriteRenderers.Count; i++) {
                var sr   = _mapSpriteRenderers[i];
                var mat  = _mapSpriteMats[i];
                var orig = _gridTileOriginals[i];
                if (sr  != null && sr.Pointer  != IntPtr.Zero &&
                    mat != null && mat.Pointer != IntPtr.Zero &&
                    orig != null)
                    mat.SetTexture("_GridTile", orig);
            }
            _mapSpriteMats.Clear();
            _mapSpriteRenderers.Clear();
            _gridTileOriginals.Clear();

            // Destroy player lines before clearing centering refs —
            // DestroyPlayerLines removes entries from _mapHolderAllObjects
            // which was already cleared above, so Remove() is a no-op but safe.
            DestroyPlayerLines();

            // Clear player-centering references — they point into MapHolder's
            // subtree which we've just unlinked; stale pointers would crash.
            _mapMover           = null;
            _mapMoverElements   = null;
            _localPlayerMapItem = null;
            _localPlayerAgent   = null;
            _localPlayerLoco    = null; // derived from _localPlayerAgent; clear together
            _lastKnownDimension = (eDimensionIndex)(-1); // force re-sync on next level load
            _isInNonRealityDimension = false;
            _lastCompassY = float.NaN; // force rotation re-apply on next level's first frame

            MapPageInstance = null;
            _cachedMapPage  = null;
            _isFullMapOpen  = false;
            _isMenuLayerActive = false;
            _isCameraEnabledByPlayerLayer = false;
            _playerIconScaleApplied = false;
            _objectIconScaleApplied = false;

            // BackgroundPanel and all its children (MinimapDisplay, MinimapBorder,
            // MinimapLocationLabel, optional MinimapCircleMask) are config-driven and
            // level-agnostic — nothing in their structure depends on which level is
            // loaded. CanvasRoot is DontDestroyOnLoad so BackgroundPanel naturally
            // survives scene transitions as its child.
            //
            // The only per-level dependency is _minimapRT: it is released and
            // recreated in InitFromMapPage, so we null the RawImage.texture here to
            // drop the stale reference. BuildUI's fast path will rewire it to the
            // new RT before the panel is shown again.
            //
            // _backgroundGraphic, _borderGraphic, _locationLabel, MinimapDisplay, and
            // BackgroundPanel are intentionally kept alive — they are reused as-is.
            if (MinimapDisplay != null && MinimapDisplay.Pointer != IntPtr.Zero) {
                var ri = MinimapDisplay.GetComponent<RawImage>();
                if (ri != null && ri.Pointer != IntPtr.Zero) ri.texture = null;
            }
            _lastLabelText     = null;
            _lastDramaState    = DRAMA_State.Exploration; // reset so color re-applies on next level
            _pendingDramaState = DRAMA_State.Exploration;
            _pendingStateTime  = -1f;
            _wasZoomHeld    = false;
            _cachedZoomColor   = null;
            _cachedBorderColor = null;
            if (_minimapCamera != null) {
                // DestroyImmediate — deferred Destroy leaves the old camera enabled and
                // culling layer 31 alongside the new one, causing both to render to their
                // respective RTs simultaneously and corrupting the minimap output.
                GameObject.DestroyImmediate(_minimapCamera.gameObject);
                _minimapCamera = null;
            }
            if (_minimapRT != null) {
                _minimapRT.Release();
                _minimapRT = null;
            }

            // BackgroundPanel is preserved across level loads (DDOL, config-driven,
            // level-agnostic) but must be explicitly hidden here so it is never
            // visible during GS_Generating on the next load.
            //
            // RefreshPanelVisibility() would hide it via cameraOn=false, but is
            // never called during cleanup — calling it now would also be safe, but
            // explicit SetActive(false) calls are clearer about intent and avoid
            // any subtle interaction with the other shouldShow conditions while the
            // manager is in a half-torn-down state.
            if (BackgroundPanel != null && BackgroundPanel.Pointer != IntPtr.Zero)
                BackgroundPanel.SetActive(false);
            // MapHolderHost is similarly hidden — MapHolder has already been returned
            // to its original parent, so the host has no live occupant and should not
            // remain active across the inter-level gap.
            if (_mapHolderHost != null && _mapHolderHost.Pointer != IntPtr.Zero)
                _mapHolderHost.SetActive(false);
        }


        private static void BuildUI() {

            // Fast path — BackgroundPanel survived from a previous level load.
            // The panel's structure is config-driven and level-agnostic, so all
            // GameObjects, components, and layout are still valid. The only thing
            // that changed is _minimapRT (released and recreated in InitFromMapPage),
            // so we just rewire MinimapDisplay to the new RT and return.
            if (BackgroundPanel != null && BackgroundPanel.Pointer != IntPtr.Zero) {
                if (MinimapDisplay != null && MinimapDisplay.Pointer != IntPtr.Zero) {
                    var ri = MinimapDisplay.GetComponent<RawImage>();
                    if (ri != null && ri.Pointer != IntPtr.Zero)
                        ri.texture = _minimapRT;
                }
                if (_locationLabel != null && _locationLabel.Pointer != IntPtr.Zero)
                    _locationLabel.gameObject.SetActive(MinimapPlugin.ShowLocationLabel.Value);
                if (_compassRoot != null && _compassRoot.Pointer != IntPtr.Zero)
                    _compassRoot.SetActive(MinimapPlugin.MapMatchPlayerRotation.Value && MinimapPlugin.ShowCompass.Value);
                return;
            }

            string shape = MinimapPlugin.MapShape.Value;
            float  scale = MinimapPlugin.MapScale.Value;

            float side   = 1080f * scale;
            float panelW = side;
            float panelH = side;

            bool anchorRight  = !string.Equals(MinimapPlugin.AnchorX.Value, "Left",
                                    System.StringComparison.OrdinalIgnoreCase);
            bool anchorTop    =  string.Equals(MinimapPlugin.AnchorY.Value, "Top",
                                    System.StringComparison.OrdinalIgnoreCase);

            float anchorXVal  = anchorRight ? 1f : 0f;
            float anchorYVal  = anchorTop   ? 1f : 0f;

            float posX = anchorRight ? -MinimapPlugin.OffsetX.Value :  MinimapPlugin.OffsetX.Value;
            float posY = anchorTop   ? -MinimapPlugin.OffsetY.Value :  MinimapPlugin.OffsetY.Value;

            Vector2 anchor   = new Vector2(anchorXVal, anchorYVal);
            Vector2 pivot    = new Vector2(anchorXVal, anchorYVal);
            Vector2 position = new Vector2(posX, posY);

            BackgroundPanel = new GameObject("MinimapBackground");
            BackgroundPanel.transform.SetParent(OverlayCanvasManager.CanvasRoot.transform, false);

            var bgRect = BackgroundPanel
                .AddComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            bgRect.anchorMin        = anchor;
            bgRect.anchorMax        = anchor;
            bgRect.pivot            = pivot;
            bgRect.anchoredPosition = position;
            bgRect.sizeDelta        = new Vector2(panelW, panelH);

            Transform displayParent = BackgroundPanel.transform;

            if (shape == "Circle") {
                var maskGO = new GameObject("MinimapCircleMask");
                maskGO.transform.SetParent(BackgroundPanel.transform, false);

                var maskRect = maskGO
                    .AddComponent(Il2CppType.Of<RectTransform>())
                    .Cast<RectTransform>();
                maskRect.anchorMin        = Vector2.zero;
                maskRect.anchorMax        = Vector2.one;
                maskRect.sizeDelta        = Vector2.zero;
                maskRect.anchoredPosition = Vector2.zero;

                // The mask Image must stay white/opaque — Unity's Mask component uses
                // this Image's alpha to define the clip region. Pointing _backgroundGraphic
                // here would cause UpdateZoomBackground's Color.clear to collapse the mask
                // and make MinimapDisplay invisible whenever zoom isn't held.
                var maskImg = maskGO
                    .AddComponent(Il2CppType.Of<Image>())
                    .Cast<Image>();
                maskImg.sprite = _circleSprite ??= CreateCircleSprite(256);
                maskImg.color  = Color.white;

                var mask = maskGO
                    .AddComponent(Il2CppType.Of<Mask>())
                    .Cast<Mask>();
                mask.showMaskGraphic = false; // clip only; don't render the white circle

                // Separate background color layer inside the mask — starts transparent,
                // receives the zoom color from UpdateZoomBackground(). This is what
                // _backgroundGraphic points to, keeping zoom color and mask shape independent.
                var bgColorGO = new GameObject("MinimapCircleBackground");
                bgColorGO.transform.SetParent(maskGO.transform, false);

                var bgColorRect = bgColorGO
                    .AddComponent(Il2CppType.Of<RectTransform>())
                    .Cast<RectTransform>();
                bgColorRect.anchorMin        = Vector2.zero;
                bgColorRect.anchorMax        = Vector2.one;
                bgColorRect.sizeDelta        = Vector2.zero;
                bgColorRect.anchoredPosition = Vector2.zero;

                var bgColorImg = bgColorGO
                    .AddComponent(Il2CppType.Of<Image>())
                    .Cast<Image>();
                bgColorImg.color = Color.clear;

                bgColorGO.transform.SetAsFirstSibling(); // behind MinimapDisplay

                displayParent = maskGO.transform;
                _backgroundGraphic = bgColorImg.Cast<Graphic>();
            } else {
                var bgImg = BackgroundPanel
                    .AddComponent(Il2CppType.Of<Image>())
                    .Cast<Image>();
                bgImg.color = Color.clear;
                _backgroundGraphic = bgImg.Cast<Graphic>();
            }

            MinimapDisplay = new GameObject("MinimapDisplay");
            MinimapDisplay.transform.SetParent(displayParent, false);

            var displayRect = MinimapDisplay
                .AddComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            displayRect.anchorMin        = Vector2.zero;
            displayRect.anchorMax        = Vector2.one;
            displayRect.sizeDelta        = Vector2.zero;
            displayRect.anchoredPosition = Vector2.zero;

            var rawImage = MinimapDisplay
                .AddComponent(Il2CppType.Of<RawImage>())
                .Cast<RawImage>();
            rawImage.texture = _minimapRT;

            // -- Zone / Area label --
            // Always anchored to the top edge of BackgroundPanel — label floats above
            // regardless of which screen corner the minimap is pinned to.
            BuildLocationLabel();

            // -- Zoom border --
            // A single Image that stretches to cover BackgroundPanel and expands by
            // borderSize on every side, sitting behind all other children.
            // Starts transparent; UpdateZoomBackground() drives its color.
            const float borderSize = 4f;
            var borderGO = new GameObject("MinimapBorder");
            borderGO.transform.SetParent(BackgroundPanel.transform, false);

            var borderRect = borderGO
                .AddComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            borderRect.anchorMin        = Vector2.zero;
            borderRect.anchorMax        = Vector2.one;
            borderRect.sizeDelta        = new Vector2(borderSize * 2f, borderSize * 2f);
            borderRect.anchoredPosition = Vector2.zero;

            var borderImg = borderGO
                .AddComponent(Il2CppType.Of<Image>())
                .Cast<Image>();
            // In Circle mode use the same sprite as the mask so the border ring
            // matches the circular map shape rather than rendering as a square frame.
            if (shape == "Circle")
                borderImg.sprite = _circleSprite ??= CreateCircleSprite(256);
            borderImg.color = Color.clear;

            _borderGraphic = borderImg.Cast<Graphic>();

            // Push behind all other children so it doesn't occlude the map display.
            borderGO.transform.SetAsFirstSibling();

            // -- Compass --
            // Only meaningful when the map rotates with the player.
            if (MinimapPlugin.MapMatchPlayerRotation.Value)
                BuildCompass();
        }


        private static void BuildLocationLabel() {
            var labelGO = new GameObject("MinimapLocationLabel");
            labelGO.transform.SetParent(BackgroundPanel.transform, false);

            // Add the RectTransform first; ApplyLabelPosition() will configure it.
            labelGO
                .AddComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();

            _locationLabel = labelGO
                .AddComponent(Il2CppType.Of<Text>())
                .Cast<Text>();

            // Attempt to load the configured font; fall back to Arial if not found.
            string fontName = MinimapPlugin.LocationLabelFont.Value.Trim();
            string fontRes  = fontName.EndsWith(".ttf", System.StringComparison.OrdinalIgnoreCase)
                              ? fontName : fontName + ".ttf";
            Font resolvedFont = Resources.GetBuiltinResource<Font>(fontRes);
            if (resolvedFont == null) {
                Debug.LogWarning($"[MinimapMod] Font '{fontRes}' not found — falling back to Arial.");
                resolvedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
            }
            _locationLabel.font      = resolvedFont;
            _locationLabel.fontSize  = MinimapPlugin.LocationLabelFontSize.Value;
            _locationLabel.alignment = TextAnchor.MiddleCenter;
            _locationLabel.text      = "";

            // Position the label above or below the minimap per config.
            // Must be called AFTER _locationLabel is assigned so fontSize is readable.
            ApplyLabelPosition(MinimapPlugin.LocationLabelPosition.Value);

            // Set initial color from the current drama state so the label is
            // correctly colored even before the first UpdateLocationLabel tick.
            // Also sync pending fields so the debounce starts clean (no ghost timer).
            _lastDramaState    = DramaManager.CurrentStateEnum;
            _pendingDramaState = _lastDramaState;
            _pendingStateTime  = -1f;
            _locationLabel.color = MinimapPlugin.DetectCombatState.Value
                ? GetDramaStateColor(_lastDramaState)
                : Color.white;

            // Outline produces 4 directional copies of the glyph (N/S/E/W) giving
            // a proper stroke — significantly more legible than a single Shadow over
            // bright or multi-colored map tiles.
            // Color and thickness are read once here; changing them requires a restart.
            float  outlineThickness = MinimapPlugin.LabelOutlineThickness.Value;
            Color  outlineColor     = ParseColor(
                MinimapPlugin.LabelOutlineColor.Value,
                new Color(0f, 0f, 0f, 1f),
                "LabelOutlineColor");

            var outline = labelGO
                .AddComponent(Il2CppType.Of<Outline>())
                .Cast<Outline>();
            outline.effectColor    = outlineColor;
            outline.effectDistance = new Vector2(outlineThickness, -outlineThickness);

            // Honour the config toggle from the start.
            labelGO.SetActive(MinimapPlugin.ShowLocationLabel.Value);
        }


        // --------------------------------------------------------
        //  Repositions the zone label RectTransform above or below
        //  BackgroundPanel depending on the LabelPosition config value.
        //
        //  Top (default):
        //    Anchored to the top edge. Pivot sits at the label's bottom
        //    center so its floor meets the anchor, then offset +gap
        //    upward so it clears the panel edge.
        //
        //  Bottom:
        //    Anchored to the bottom edge. Pivot sits at the label's top
        //    center so its ceiling meets the anchor, then offset -gap
        //    downward so it clears the panel edge.
        //
        //  Called from BuildLocationLabel() on first build and from
        //  LiveConfigTick() when LabelPosition changes at runtime.
        // --------------------------------------------------------
        private static void ApplyLabelPosition(string position) {
            if (_locationLabel == null || _locationLabel.Pointer == IntPtr.Zero) return;
            var labelRect = _locationLabel.gameObject
                .GetComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            if (labelRect == null || labelRect.Pointer == IntPtr.Zero) return;

            const float gap = 6f;
            float labelH = _locationLabel.fontSize + 8f; // padding around text baseline

            bool atBottom = string.Equals(position, "Bottom",
                                System.StringComparison.OrdinalIgnoreCase);

            if (atBottom) {
                // Floats below: anchor bottom edge, pivot top-center, offset downward.
                labelRect.anchorMin        = new Vector2(0f, 0f);
                labelRect.anchorMax        = new Vector2(1f, 0f);
                labelRect.pivot            = new Vector2(0.5f, 1f);
                labelRect.anchoredPosition = new Vector2(0f, -gap);
            } else {
                // Floats above: anchor top edge, pivot bottom-center, offset upward.
                labelRect.anchorMin        = new Vector2(0f, 1f);
                labelRect.anchorMax        = new Vector2(1f, 1f);
                labelRect.pivot            = new Vector2(0.5f, 0f);
                labelRect.anchoredPosition = new Vector2(0f, gap);
            }
            labelRect.sizeDelta = new Vector2(0f, labelH);
        }


        // --------------------------------------------------------
        //  Builds CompassRoot and four cardinal-direction labels
        //  (N, S, E, W) on the overlay Canvas.
        //
        //  CompassRoot fills BackgroundPanel with a centerd pivot.
        //  The four labels have no fixed anchor — their anchoredPosition
        //  is updated every frame by UpdateCompassPositions() using the
        //  same rotation maths that drives _mapHolderHost, so N always
        //  points toward true north on the (possibly rotating) minimap.
        //
        //  Each label has its own config-backed color (default white)
        //  and an Outline component for legibility over any map tile.
        //
        //  Called once during the full BuildUI() path; the fast-path
        //  skips it because CompassRoot persists under BackgroundPanel
        //  across level loads.
        // --------------------------------------------------------
        private static void BuildCompass() {

            _compassRoot = new GameObject("CompassRoot");
            _compassRoot.transform.SetParent(BackgroundPanel.transform, false);

            var rootRect = _compassRoot
                .AddComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            rootRect.anchorMin        = Vector2.zero;
            rootRect.anchorMax        = Vector2.one;
            rootRect.pivot            = new Vector2(0.5f, 0.5f);
            rootRect.sizeDelta        = Vector2.zero;
            rootRect.anchoredPosition = Vector2.zero;

            // Compute the orbit radius from the panel's shorter axis.
            var bgRect = BackgroundPanel
                .GetComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            float halfSize  = Mathf.Min(bgRect.sizeDelta.x, bgRect.sizeDelta.y) * 0.5f;
            _compassRadius  = halfSize * 0.88f;   // 88 % → just inside the panel edge

            // Font — same resolution path as the location label.
            Font compassFont = Resources.GetBuiltinResource<Font>("Arial.ttf");

            int fontSize = MinimapPlugin.CompassFontSize.Value;

            // N=0  S=1  E=2  W=3  — order used consistently throughout.
            string[] cardinals = { "N", "S", "E", "W" };
            Color[]  colors    = {
                ParseColor(MinimapPlugin.CompassNorthColor.Value, Color.white, "CompassNorthColor"),
                ParseColor(MinimapPlugin.CompassSouthColor.Value, Color.white, "CompassSouthColor"),
                ParseColor(MinimapPlugin.CompassEastColor.Value,  Color.white, "CompassEastColor"),
                ParseColor(MinimapPlugin.CompassWestColor.Value,  Color.white, "CompassWestColor"),
            };

            _compassLabelRects = new RectTransform[4];

            for (int i = 0; i < 4; i++) {
                var go = new GameObject("CompassLabel_" + cardinals[i]);
                go.transform.SetParent(_compassRoot.transform, false);

                float labelBox = fontSize * 1.8f;

                var labelRect = go
                    .AddComponent(Il2CppType.Of<RectTransform>())
                    .Cast<RectTransform>();
                labelRect.anchorMin        = new Vector2(0.5f, 0.5f);
                labelRect.anchorMax        = new Vector2(0.5f, 0.5f);
                labelRect.pivot            = new Vector2(0.5f, 0.5f);
                labelRect.sizeDelta        = new Vector2(labelBox, labelBox);
                labelRect.anchoredPosition = Vector2.zero; // set each frame by UpdateCompassPositions

                var text = go
                    .AddComponent(Il2CppType.Of<Text>())
                    .Cast<Text>();
                text.text      = cardinals[i];
                text.color     = colors[i];
                text.font      = compassFont;
                text.fontSize  = fontSize;
                text.fontStyle = FontStyle.Bold;
                text.alignment = TextAnchor.MiddleCenter;

                // Outline for legibility over any map tile colour.
                var outline = go
                    .AddComponent(Il2CppType.Of<Outline>())
                    .Cast<Outline>();
                outline.effectColor    = new Color(0f, 0f, 0f, 0.85f);
                outline.effectDistance = new Vector2(2f, -2f);

                _compassLabelRects[i] = labelRect;
            }

            _compassRoot.SetActive(MinimapPlugin.ShowCompass.Value);
        }


        private static Sprite CreateCircleSprite(int size) {
            var tex    = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var pixels = new Color[size * size];
            float center  = (size - 1) / 2f;
            float radius  = size / 2f;
            float radiusSq = radius * radius; // squared threshold — avoids sqrt for fully-transparent pixels
            for (int y = 0; y < size; y++) {
                for (int x = 0; x < size; x++) {
                    float dx   = x - center;
                    float dy   = y - center;
                    float distSq = dx * dx + dy * dy;
                    // Fast reject: pixel is fully outside the circle — skip sqrt entirely.
                    float alpha = distSq > radiusSq
                        ? 0f
                        : Mathf.Clamp01(radius - Mathf.Sqrt(distSq)); // 1-pixel AA fringe
                    pixels[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
        }


        // --------------------------------------------------------
        //  Reapplies panel size, anchor, and offset to the existing
        //  BackgroundPanel RectTransform. Used by LiveConfigTick when
        //  any layout config entry changes between ticks.
        // --------------------------------------------------------
        private static void ApplyPanelLayout() {
            if (BackgroundPanel == null || BackgroundPanel.Pointer == IntPtr.Zero) return;

            float scale  = MinimapPlugin.MapScale.Value;
            float side   = 1080f * scale;
            float panelW = side;
            float panelH = side;

            bool anchorRight = !string.Equals(MinimapPlugin.AnchorX.Value, "Left",
                                   System.StringComparison.OrdinalIgnoreCase);
            bool anchorTop   =  string.Equals(MinimapPlugin.AnchorY.Value, "Top",
                                   System.StringComparison.OrdinalIgnoreCase);

            float anchorXVal = anchorRight ? 1f : 0f;
            float anchorYVal = anchorTop   ? 1f : 0f;
            float posX = anchorRight ? -MinimapPlugin.OffsetX.Value :  MinimapPlugin.OffsetX.Value;
            float posY = anchorTop   ? -MinimapPlugin.OffsetY.Value :  MinimapPlugin.OffsetY.Value;

            Vector2 anchor = new Vector2(anchorXVal, anchorYVal);

            var bgRect = BackgroundPanel
                .GetComponent(Il2CppType.Of<RectTransform>())
                .Cast<RectTransform>();
            if (bgRect != null && bgRect.Pointer != IntPtr.Zero) {
                bgRect.anchorMin        = anchor;
                bgRect.anchorMax        = anchor;
                bgRect.pivot            = anchor;
                bgRect.anchoredPosition = new Vector2(posX, posY);
                bgRect.sizeDelta        = new Vector2(panelW, panelH);

                // Recalculate compass orbit radius to match the new panel size.
                if (_compassRoot != null && _compassRoot.Pointer != IntPtr.Zero) {
                    float halfSize = Mathf.Min(panelW, panelH) * 0.5f;
                    _compassRadius = halfSize * 0.88f;
                }
            }
        }


        // --------------------------------------------------------
        //  Destroys BackgroundPanel and all its children, nulls every
        //  panel-derived cached reference, then calls BuildUI() to
        //  reconstruct the hierarchy from the current config values.
        //
        //  Used when a config change (e.g. MapShape) alters the panel
        //  structure in a way that cannot be patched in-place.
        //  _minimapRT and the minimap camera are left untouched — only
        //  the overlay canvas subtree is rebuilt.
        // --------------------------------------------------------
        private static void RebuildPanel() {
            if (BackgroundPanel != null && BackgroundPanel.Pointer != IntPtr.Zero)
                GameObject.Destroy(BackgroundPanel);

            // Null every reference that pointed into the old hierarchy.
            // BuildUI() will repopulate all of these via its full-build path.
            BackgroundPanel    = null;
            MinimapDisplay     = null;
            _backgroundGraphic = null;
            _borderGraphic     = null;
            _locationLabel     = null;
            _compassRoot       = null;
            _compassLabelRects = null;

            // Snapshot layout so the fresh BuildUI() doesn't trigger a redundant
            // ApplyPanelLayout() call on the very next LiveConfigTick.
            _snapMapScale = MinimapPlugin.MapScale.Value;
            _snapAnchorX  = MinimapPlugin.AnchorX.Value;
            _snapAnchorY  = MinimapPlugin.AnchorY.Value;
            _snapOffsetX  = MinimapPlugin.OffsetX.Value;
            _snapOffsetY  = MinimapPlugin.OffsetY.Value;

            BuildUI();

            // Reset icon-scale applied flags so ApplyPlayerIconScale /
            // ApplyMinimapObjectIconScale re-run on the fresh hierarchy.
            _playerIconScaleApplied = false;
            _objectIconScaleApplied = false;

            // Null the cached label text so UpdateLocationLabel writes to the
            // fresh Text component on its next tick rather than skipping on equality.
            _lastLabelText = null;

            // Re-evaluate panel and label visibility against the current game state.
            // BuildLocationLabel sets the label active only from the raw config value;
            // RefreshPanelVisibility applies the full shouldShow logic (camera, menus,
            // toggle state) so the label and panel match actual runtime conditions.
            RefreshPanelVisibility();
        }

        // "Are the structural prerequisites for the minimap met?"
        // Does NOT include _isVisible — used by CheckToggle() as its entry guard so
        // the toggle key remains readable regardless of the current visible state.
        private static bool CanToggle(bool gameStateReady) {
            if (BackgroundPanel == null) return false;
            // _isCameraEnabledByPlayerLayer is the managed mirror of _minimapCamera.enabled —
            // it is set in OnPlayerLayerStateChanged and guards SetMinimapCameraForTick.
            // Using it here avoids an IL2CPP property crossing every frame.
            return _isCameraEnabledByPlayerLayer && !_isFullMapOpen && !_isMenuLayerActive
                   && !_isInNonRealityDimension && gameStateReady;
        }

        // "Should the minimap panel actually be shown right now?"
        // Combines the structural gate with the user-controlled visibility flag.
        // Used by RefreshPanelVisibility() to drive SetActive calls.
        // RefreshPanelVisibility is event-driven (never per-frame), so reading
        // GameStateManager.CurrentStateName here is fine — it is not the hot path.
        private static bool ShouldShow() {
            bool gameStateReady = GameStateManager.CurrentStateName >= eGameStateName.StopElevatorRide;
            return CanToggle(gameStateReady) && _isVisible;
        }

        public static void CheckToggle(bool gameStateReady) {
            if (!CanToggle(gameStateReady)) return;

            // Suppress toggle while the local player is using a terminal.
            // PlayerLocomotion.CurrentState returns PLOC_Base directly — the StateMachine
            // is flattened into the component, no separate field traversal needed.
            if (_localPlayerAgent != null && _localPlayerAgent.Pointer != IntPtr.Zero) {
                if (_localPlayerLoco == null || _localPlayerLoco.Pointer == IntPtr.Zero)
                    _localPlayerLoco = _localPlayerAgent.GetComponent<PlayerLocomotion>();
                if (_localPlayerLoco != null && _localPlayerLoco.Pointer != IntPtr.Zero &&
                    (int)_localPlayerLoco.m_currentStateEnum == 9) return; // 9 = PLOC_State.OnTerminal
            }

            // Suppress toggle while the chat input box is open (Active.activeSelf == true).
            // _chatBoxActive is cached by MinimapToggler.RefreshLayerCaches() and
            // is null-guarded here — no search cost when the reference is stale.
            if (_chatBoxActive != null && _chatBoxActive.Pointer != IntPtr.Zero &&
                _chatBoxActive.activeSelf) return;

            if (Input.GetKeyDown(_cfgToggleKey)) {
                _isVisible = !_isVisible;
                RefreshPanelVisibility();
            }
        }


        // Updates BackgroundPanel color based on whether ZoomKey is currently held.
        // Transparent when not zooming; MapBackgroundZoomColor when zooming.
        // Only writes on transitions to avoid dirtying the canvas every frame.
        public static void UpdateZoomBackground() {
            if (_backgroundGraphic == null ||
                _backgroundGraphic.Pointer == IntPtr.Zero) return;

            bool zoomHeld = Input.GetKey(_cfgZoomKey);
            if (zoomHeld == _wasZoomHeld) return;
            _wasZoomHeld = zoomHeld;

            _backgroundGraphic.color = zoomHeld ? ParseZoomColor()   : Color.clear;
            if (_borderGraphic != null && _borderGraphic.Pointer != IntPtr.Zero)
                _borderGraphic.color = zoomHeld ? ParseBorderColor() : Color.clear;
        }


        // --------------------------------------------------------
        //  Player-centering — called every frame from MinimapToggler.
        //
        //  Sets MapMover's local position to the negative X/Y of the
        //  local player's CM_MapSyncPlayerGUIitem so that marker stays
        //  pinned to the center of the minimap viewport at all times.
        //  Unless forced to update, usually because of a config change,
        //  logic is skipped while the full map is open, or if the X/Y 
        //  hasn't changed.
        //  forceMinimapUpdate is only going to be called on _cfg changes,
        //  as it needs to bypass the !Mathf.Approximately() gate.
        // --------------------------------------------------------
        public static void CenterOnLocalPlayer(bool forceMinimapUpdate) {
            if (_isFullMapOpen)           return;
            if (_mapMover         == null) return;
            if (_mapMoverElements == null) return;

            // Use cached item; search again only when cache is stale/missing.
            if (_localPlayerMapItem == null ||
                _localPlayerMapItem.Pointer == IntPtr.Zero) {
                _localPlayerMapItem = FindLocalPlayerMapItem();
            }
            if (_localPlayerMapItem == null) return;

            try {
                Vector3 markerPos = _localPlayerMapItem.localPosition;
                // While we once assumed that the Z was unchanging, in practice, it clearly does change.
                // _mapMover.localPosition.z as a Z is required.
                _mapMover.localPosition = new Vector3(-markerPos.x, -markerPos.y, _mapMover.localPosition.z);

                // Cache the agent here (outside the rotation block) so it is
                // also available for the dimension-sync check below regardless
                // of whether MapMatchPlayerRotation is enabled.
                if (_localPlayerAgent == null || _localPlayerAgent.Pointer == IntPtr.Zero)
                    _localPlayerAgent = PlayerManager.GetLocalPlayerAgent();
                var localAgent = _localPlayerAgent;

                // ---- Dimension sync (DimensionMaps compatibility) ---------------
                // DimensionMaps only calls ShowDimension() from a Postfix on
                // CM_PageMap.UpdatePlayerData, which only runs while the fullscreen
                // map is open. With the map closed the active MapDetailsUI(Clone)_X
                // and dimension zone-root never change, so the minimap keeps
                // rendering whichever dimension was last shown.
                //
                // We replicate the SetActive logic ourselves by watching
                // localAgent.DimensionIndex every frame. When it changes we call
                // SyncActiveDimension(), which mirrors exactly what ShowDimension()
                // does without any DimensionMaps dependency.
                // On base game (no DimensionMaps) there are no suffixed
                // MapDetailsUI or dimension zone-root children under MapMover, so
                // the loop inside SyncActiveDimension is a harmless no-op.
                if (localAgent != null && localAgent.Pointer != IntPtr.Zero) {
                    eDimensionIndex currentDim = ((Agents.Agent)localAgent).DimensionIndex;
                    if (currentDim != _lastKnownDimension) {
                        _lastKnownDimension = currentDim;
                        SyncActiveDimension(currentDim);
                    }
                }

                // Rotate the map so the player's forward direction always points
                // toward the top of the minimap.
                // _mapHolderHost is a world-space root, so localEulerAngles == world eulerAngles.
                // _mapHolderInstance (MapHolder) is its direct child; we keep its local Y at
                // 0 so the two rotations don't compound — the host drives the full visual spin.
                float compassY = 0f;
                if (_cfgMatchRotation) {
                    if (localAgent != null && localAgent.Pointer != IntPtr.Zero) {
                        float playerY = localAgent.transform.eulerAngles.y;
                        compassY = playerY;
                        // Only write transforms and recompute compass trig when the angle
                        // actually changed. eulerAngles.y is stable while standing still,
                        // so skipping identical frames avoids quaternion conversion, child
                        // dirty-marking, and four anchoredPosition canvas invalidations per frame.
                        if (forceMinimapUpdate || !Mathf.Approximately(playerY, _lastCompassY)) {
                            _lastCompassY = playerY;
                            if (_mapHolderHost != null)
                                _mapHolderHost.transform.localEulerAngles     = new Vector3(0f, 0f, playerY);
                            if (_mapHolderInstance != null)
                                _mapHolderInstance.transform.localEulerAngles = new Vector3(0f, 0f, 0f);
                            UpdateCompassPositions(playerY);
                        }
                    }
                }
            } catch (Exception ex) {
                // Invalidate cache so we retry next frame rather than
                // crashing repeatedly if the marker was hot-reloaded.
                _localPlayerMapItem = null;
                Debug.LogWarning($"[MinimapMod] CenterOnLocalPlayer failed: {ex.Message}");
            }
        }


        // Walks MapMoverElements children to find the CM_MapSyncPlayerGUIitem
        // whose "localPlayer" child is active — that one belongs to the local
        // player. Returns null if not yet available (e.g. during level load).
        private static Transform FindLocalPlayerMapItem() {
            if (_mapMoverElements == null) return null;

            for (int i = 0; i < _mapMoverElements.childCount; i++) {
                Transform item = _mapMoverElements.GetChild(i);
                if (item == null) continue;
                if (item.name != "CM_MapSyncPlayerGUIItem(Clone)") continue;

                // "localPlayer" is active only on this client's own marker.
                Transform localPlayerChild = item.Find("localPlayer");
                if (localPlayerChild != null &&
                    localPlayerChild.gameObject.activeSelf) {
                    return item;
                }
            }
            return null;
        }


        // --------------------------------------------------------
        //  Replicates CMapDataManager.ShowDimension() from DimensionMaps
        //  without any hard dependency on that mod.
        //
        //  DimensionMaps places two sets of GameObjects as direct children
        //  of MapMover for each dimension it builds:
        //
        //    MapDetailsUI(Clone)_Reality    — the map-sprite background UI
        //    MapDetailsUI(Clone)_Dimension_1
        //    …
        //
        //    Reality                        — the zone / icon root
        //    Dimension_1
        //    …
        //
        //  ShowDimension() simply deactivates all MapInfo pairs and activates
        //  the one matching the current eDimensionIndex. We do the same thing
        //  by iterating MapMover's direct children and matching by name.
        //
        //  When DimensionMaps is NOT installed those suffixed children do not
        //  exist, so the child-walk is skipped entirely. Instead we track
        //  whether the player is outside Reality and hide the minimap overlay
        //  — there is no map data available for non-Reality dimensions without
        //  DimensionMaps, so showing stale content would be misleading.
        //
        //  Base game (no DimensionMaps), player stays in Reality: this method
        //  resolves to a very cheap flag-check and an early return every call.
        // --------------------------------------------------------
        private static void SyncActiveDimension(eDimensionIndex dim) {
            // eDimensionIndex 0 is Reality (matches DimensionMaps' own check:
            // `if ((int)dimensionIndex == 0)` in CMapDataManager.BuildMap).
            bool inNonReality = (int)dim != 0;

            if (!MinimapPlugin.DimensionMapsInstalled) {
                // No DimensionMaps → no map data for non-Reality dimensions.
                // Only update the suppression flag when it actually changes to
                // avoid dirtying RefreshPanelVisibility on every frame.
                if (inNonReality != _isInNonRealityDimension) {
                    _isInNonRealityDimension = inNonReality;
                    RefreshPanelVisibility();
                }
                return; // suffixed MapDetailsUI(Clone) children don't exist — skip walk
            }

            // DimensionMaps is installed: it provides map data for every dimension,
            // so the minimap is always allowed to show. Clear any suppression that
            // might have been set before DimensionMaps was confirmed present.
            _isInNonRealityDimension = false;

            if (_mapMover == null) return;
            try {
                // e.g. "Reality", "Dimension_1", "Dimension_2", …
                string dimStr    = dim.ToString();
                // suffix appended to MapDetailsUI names by DimensionMaps
                string uiSuffix  = "_" + dimStr;

                for (int i = 0; i < _mapMover.childCount; i++) {
                    Transform child = _mapMover.GetChild(i);
                    if (child == null) continue;
                    string name = child.name;

                    // MapDetailsUI(Clone) — only the suffixed variants from
                    // DimensionMaps are toggled.  The base-game unsuffixed one
                    // ("MapDetailsUI(Clone)") is never touched.
                    if (name.StartsWith("MapDetailsUI(Clone)_")) {
                        child.gameObject.SetActive(name.EndsWith(uiSuffix));
                        continue;
                    }

                    // Dimension zone-roots — direct children of MapMover whose
                    // names are the string representations of eDimensionIndex
                    // values (e.g. "Reality", "Dimension_1").  Only these are
                    // created by DimensionMaps; MapMoverElements and any other
                    // standard children are not named this way.
                    if (IsDimensionRootName(name)) {
                        child.gameObject.SetActive(name == dimStr);
                    }
                }
            } catch (Exception ex) {
                Debug.LogWarning($"[MinimapMod] SyncActiveDimension failed: {ex.Message}");
            }
        }

        // Returns true for names that DimensionMaps uses for dimension zone-roots
        // (direct MapMover children holding CM_MapZoneGUIItem instances).
        // "Reality" is the base dimension; "Dimension_N" is any numbered one.
        // This guards against accidentally toggling unrelated MapMover children
        // such as MapMoverElements.
        private static bool IsDimensionRootName(string name) {
            if (name == "Reality") return true;
            if (name.StartsWith("Dimension_") && name.Length > "Dimension_".Length) return true;
            return false;
        }


        // --------------------------------------------------------
        //  Repositions the four compass labels around the minimap
        //  center based on the player's current world Y rotation.
        //
        //  Cardinal initial positions (playerY = 0):
        //    N → top    (0,  +R)
        //    S → bottom (0,  -R)
        //    E → right  (+R,  0)
        //    W → left   (-R,  0)
        //
        //  With MapMatchPlayerRotation enabled the map rotates by
        //  playerY (CCW). Applying the same CCW rotation to the label
        //  positions means N always tracks toward true north on the
        //  rotating map:
        //    N_x = -R·sin(playerY)   N_y = R·cos(playerY)
        //    S_x =  R·sin(playerY)   S_y = -R·cos(playerY)
        //    E_x =  R·cos(playerY)   E_y =  R·sin(playerY)
        //    W_x = -R·cos(playerY)   W_y = -R·sin(playerY)
        //
        //  When MapMatchPlayerRotation is disabled the map is static
        //  and the labels stay at their default cardinal positions.
        //
        //  Called every frame from CenterOnLocalPlayer().
        // --------------------------------------------------------
        private static void UpdateCompassPositions(float playerY) {

            if (_compassRoot       == null ||
                _compassRoot.Pointer == IntPtr.Zero ||
                _compassLabelRects == null) return;

            float rad  = Mathf.Deg2Rad * playerY;
            float cosY = Mathf.Cos(rad);
            float sinY = Mathf.Sin(rad);
            float R    = _compassRadius;

            _compassLabelRects[0].anchoredPosition = new Vector2(-R * sinY,  R * cosY); // N
            _compassLabelRects[1].anchoredPosition = new Vector2( R * sinY, -R * cosY); // S
            _compassLabelRects[2].anchoredPosition = new Vector2( R * cosY,  R * sinY); // E
            _compassLabelRects[3].anchoredPosition = new Vector2(-R * cosY, -R * sinY); // W
        }


        // --------------------------------------------------------
        //  Pushes the latest ZoneAreaTracker.CachedLabel to the
        //  Text component and updates its color to reflect the
        //  current DRAMA_State.
        //
        //  Text and color are dirty-checked independently:
        //  - CachedLabel changes every ~30 frames (zone crossing).
        //  - Drama state can change at any time, including while
        //    the player stays in the same zone.
        //  Both checks are always evaluated; neither short-circuits
        //  the other.
        // --------------------------------------------------------
        public static void UpdateLocationLabel() {
            if (_locationLabel == null || _locationLabel.Pointer == IntPtr.Zero) return;
            if (!_cfgShowLocationLabel) return;

            // -- Text dirty-check --
            string label = ZoneAreaTracker.CachedLabel;
            if (label != _lastLabelText) {
                _lastLabelText      = label;
                _locationLabel.text = label;
            }

            // -- Drama state color dirty-check (debounced) --
            // DramaManager.CurrentStateEnum is a cheap property read; the
            // color write is the expensive part (canvas dirty), so we guard it.
            //
            // Changes are debounced by 2 seconds: when a new state is detected
            // the timer starts. If the state changes again before the 2 seconds
            // elapses the timer resets. Only once the pending state has been
            // stable for the full 2 seconds is the color written to the label.
            if (_cfgDetectCombatState) {
                DRAMA_State currentState = DramaManager.CurrentStateEnum;
                if (currentState != _lastDramaState) {
                    if (currentState != _pendingDramaState) {
                        // New target (or bounced to a third state) — reset the timer.
                        _pendingDramaState = currentState;
                        _pendingStateTime  = Time.time;
                    } else if (Time.time - _pendingStateTime >= 2f) {
                        // Pending state has been stable for the 2 second delay — commit it.
                        _lastDramaState      = _pendingDramaState;
                        _locationLabel.color = GetDramaStateColor(_lastDramaState);
                    }
                }
            }
        }


        // --------------------------------------------------------
        //  Maps each DRAMA_State to its configured HUD color.
        //  Reads from config on every state transition — cheap
        //  because the call is guarded by the _lastDramaState
        //  dirty-check above. ParseColor falls back to the
        //  hardcoded default if the config string is malformed.
        // --------------------------------------------------------
        // Returns the pre-parsed Color for the given drama state.
        // Colors are cached in _cachedColor* fields by SnapshotLiveConfig() at init
        // and refreshed by the dramaDirty branch of LiveConfigTick() on config change.
        // No BepInEx lookup or string parsing occurs here.
        private static Color GetDramaStateColor(DRAMA_State state) {
            switch (state) {
                case DRAMA_State.ElevatorIdle:       return _cachedColorElevatorIdle;
                case DRAMA_State.ElevatorGoingDown:  return _cachedColorElevatorGoingDown;
                case DRAMA_State.Exploration:
                case DRAMA_State.Sneaking:
                case DRAMA_State.Alert:              return _cachedColorUndetected;
                case DRAMA_State.Encounter:          return _cachedColorEncounter;
                case DRAMA_State.Combat:             return _cachedColorCombat;
                case DRAMA_State.Survival:           return _cachedColorSurvival;
                case DRAMA_State.IntentionalCombat:  return _cachedColorIntentionalCombat;
                default:                             return _cachedColorDramaDefault;
            }
        }


        //  the local player's marker each frame.
        //
        //  Lines are LineRenderer GameObjects parented to _mapHolderHost
        //  and added to _mapHolderAllObjects so SetLayerFlat() switches
        //  them between MinimapLayer and UILayer automatically alongside
        //  the rest of MapHolder on Tab open/close.
        //
        //  Color: sampled from the first Image on the source player item,
        //         falling back to SpriteRenderer, then white.
        //  Width: PlayerLineThickness config value (world units).
        //
        //  Disconnect/reconnect: lr.enabled is toggled every frame to
        //  mirror CM_MapSyncPlayerGUIItem(Clone).activeSelf — the game
        //  deactivates the item when a player leaves, so the line hides
        //  immediately rather than hanging frozen at its last position.
        //  The 1-second count poll handles actual slot addition/removal.
        // --------------------------------------------------------
        public static void UpdatePlayerLines() {
            // Thickness <= 0 means lines are disabled. Clean up any that
            // were previously created (e.g. config changed mid-session).
            if (_cfgPlayerLineThickness <= 0) {
                if (_playerLineObjects.Count > 0) DestroyPlayerLines();
                return;
            }

            // Skip all IL2CPP work while the minimap is not live — covers both the
            // user-hidden state (_isVisible=false) and the player-dead state
            // (PlayerLayer inactive). _isVisible alone would miss the latter.
            if (!_isCameraEnabledByPlayerLayer) return;

            if (_isFullMapOpen)    return;
            if (_mapMoverElements == null) return;
            if (_localPlayerMapItem == null ||
                _localPlayerMapItem.Pointer == IntPtr.Zero) return;

            // Count active non-local CM_MapSyncPlayerGUIItem children.
            // Gated behind a 1-second timer — the IL2CPP boundary crossings
            // (GetChild, .name, Find, .activeSelf) on every child every frame
            // add up at high refresh rates. One second is more than responsive
            // enough for a join/leave event. Reset to 0 on any rebuild so a
            // rapid second change is caught on the very next check.
            int nonLocalCount = _playerLineObjects.Count; // assume unchanged
            if (Time.time >= _playerCountNextCheckTime) {
                nonLocalCount = 0;
                for (int i = 0; i < _mapMoverElements.childCount; i++) {
                    var t = _mapMoverElements.GetChild(i);
                    if (t == null || t == _localPlayerMapItem) continue;
                    if (t.name != "CM_MapSyncPlayerGUIItem(Clone)") continue;
                    // A disconnecting player deactivates the item itself, not just
                    // syncPlayer — so check both levels to get an accurate count.
                    if (!t.gameObject.activeSelf) continue;
                    Transform tSync = t.Find("syncPlayer");
                    if (tSync != null && tSync.gameObject.activeSelf) nonLocalCount++;
                }
                _playerCountNextCheckTime = Time.time + 1f;
            }

            // Rebuild pool whenever the count changes, populating all parallel
            // caches so the per-frame update path below needs no GetComponent calls.
            if (_playerLineObjects.Count != nonLocalCount) {
                _playerCountNextCheckTime = 0f; // recheck immediately after any change
                DestroyPlayerLines();
                float width = (float)_cfgPlayerLineThickness;
                _spriteDefaultShader ??= Shader.Find("Sprites/Default");
                var mat = new Material(_spriteDefaultShader);

                for (int i = 0; i < _mapMoverElements.childCount; i++) {
                    Transform item = _mapMoverElements.GetChild(i);
                    if (item == null || item == _localPlayerMapItem) continue;
                    if (item.name != "CM_MapSyncPlayerGUIItem(Clone)") continue;
                    Transform syncChild = item.Find("syncPlayer");
                    if (syncChild == null || !syncChild.gameObject.activeSelf) continue;

                    var go = new GameObject($"MinimapPlayerLine_{_playerLineObjects.Count}");
                    go.layer = MinimapPlugin.MinimapLayer;
                    if (_mapHolderHost != null)
                        go.transform.SetParent(_mapHolderHost.transform, false);

                    var lr = go.AddComponent(Il2CppType.Of<LineRenderer>())
                               .Cast<LineRenderer>();
                    lr.positionCount = 2;
                    lr.useWorldSpace = true;
                    lr.startWidth    = width;
                    lr.endWidth      = width;
                    lr.material      = mat;

                    // Sample color once at build time — player colors are fixed
                    // for the duration of a session so per-frame sampling is wasteful.
                    Color col = Color.white;
                    var img = item.GetComponentInChildren<Image>();
                    if (img != null) {
                        col = img.color;
                    } else {
                        var sr = item.GetComponentInChildren<SpriteRenderer>();
                        if (sr != null) col = sr.color;
                    }
                    lr.startColor = col;
                    lr.endColor   = col;

                    // Populate all parallel caches in lock-step.
                    _playerLineObjects.Add(go);
                    _cachedPlayerItems.Add(item);
                    _cachedLineRenderers.Add(lr);

                    // Record where this pool's entries begin in _mapHolderAllObjects on
                    // the first iteration so DestroyPlayerLines can truncate in O(1).
                    if (_playerLineInsertionIndex < 0)
                        _playerLineInsertionIndex = _mapHolderAllObjects.Count;
                    _mapHolderAllObjects.Add(go);
                }
            }

            // Per-frame update: positions are refreshed every frame.
            // Color is re-sampled only on the disabled→enabled transition.
            //
            // lr.enabled mirrors CM_MapSyncPlayerGUIItem(Clone).activeSelf so
            // the line disappears the moment a player disconnects and reappears
            // the moment they reconnect — no rebuild needed for that transition.
            // The 1-second count poll still handles true join/leave (slot added
            // or permanently removed), but active-state flips are instant here.
            //
            // Color re-sample on re-enable: the 1-second count poll means lr.enabled
            // can flip back to true up to a second before the pool rebuild fires.
            // During that window the line would render with a stale cached color
            // (e.g. wrong slot after a reconnect). Re-sampling on the false→true
            // edge costs one GetComponentInChildren call per reconnect — zero cost
            // in steady state.
            Vector3 localPos = _localPlayerMapItem.position;
            for (int i = 0; i < _cachedLineRenderers.Count; i++) {
                var item = _cachedPlayerItems[i];
                var lr   = _cachedLineRenderers[i];
                if (lr == null) continue;

                bool itemActive = item != null && item.Pointer != IntPtr.Zero
                                  && item.gameObject.activeSelf;

                if (!lr.enabled && itemActive) {
                    // Transitioning disabled → enabled: re-sample the player color
                    // so any slot reassignment that happened during the disconnect
                    // is picked up before the line becomes visible again.
                    Color col = Color.white;
                    var img = item.GetComponentInChildren<Image>();
                    if (img != null) {
                        col = img.color;
                    } else {
                        var sr = item.GetComponentInChildren<SpriteRenderer>();
                        if (sr != null) col = sr.color;
                    }
                    lr.startColor = col;
                    lr.endColor   = col;
                    lr.enabled    = true;
                } else if (lr.enabled != itemActive) {
                    lr.enabled = itemActive;
                }

                if (!itemActive) continue;

                lr.SetPosition(0, item.position);
                lr.SetPosition(1, localPos);
            }
        }


        public static void TickMapUpdate() {
            if (MapPageInstance == null || _minimapCamera == null ||
                !_isCameraEnabledByPlayerLayer) return;

            IsTickingUpdate = true;
            try {
                MapPageInstance.Update();
            } catch (Exception ex) {
                Debug.LogWarning($"[MinimapMod] Map tick failed: {ex.Message}");
            } finally {
                IsTickingUpdate = false;
            }

            // Snap _minimapScale to the actual current scale every tick while in
            // minimap mode. CM_PageMap.Update() (called above) modifies localScale
            // and m_scaleCurrent directly when the player scrolls with ZoomKey held,
            // but _minimapScale is only written in OnFullMapOpened — which only fires
            // when the full map is opened. If the player zooms the minimap and then
            // opens a non-map menu (objectives, comms, etc.) before ever pressing Tab,
            // _minimapScale is stale. Any code path that applies _minimapScale to
            // localScale/m_scaleCurrent (OnFullMapClosed, InitFromMapPage) would then
            // silently snap the map to the wrong zoom level.
            // Keeping _minimapScale current here eliminates every staleness window.
            if (!_isFullMapOpen && _mapHolderInstance != null &&
                _mapHolderInstance.Pointer != IntPtr.Zero) {
                _minimapScale = _mapHolderInstance.transform.localScale.x;
            }

            // PatchMapSpriteMaterial is deferred to here rather than called at init
            // time because MapDetailsUI(Clone) and MapSprite are added to MapHolder
            // by CM_PageMap.Update() at an indeterminate point after init — calling
            // it earlier produces a spurious "SpriteRenderer not found" warning every
            // tick until MapSprite arrives. Once at least one renderer is tracked all
            // children are present and correctly layered, so the call becomes a fast
            // no-op (existing renderers are skipped via the alreadyOwned pointer check;
            // new ones added by DimensionMaps mid-level are picked up automatically).
            //
            // CollectAllChildren + SetLayerFlat are gated on the direct child count of
            // MapHolder changing. Under normal play the hierarchy is static, so this
            // turns a 1300+ object recursive walk + IL2CPP layer-write loop (previously
            // running every tick) into a cheap integer comparison every tick.
            // The count changes when DimensionMaps injects a new MapDetailsUI(Clone)_X
            // child or MapMover spawns a new zone-root, which is the only situation
            // that actually requires a rebuild. _cachedMapHolderChildCount is reset to
            // -1 by Cleanup() so the very first tick after each level load always
            // forces a full rebuild regardless.
            if (_mapHolderInstance != null && !_isFullMapOpen) {
                int currentChildCount = _mapHolderInstance.transform.childCount;
                if (currentChildCount != _cachedMapHolderChildCount) {
                    _cachedMapHolderChildCount = currentChildCount;
                    _mapHolderAllObjects.Clear();
                    CollectAllChildren(_mapHolderInstance, _mapHolderAllObjects);
                    SetLayerFlat(MinimapPlugin.MinimapLayer);
                    // PatchMapSpriteMaterial is gated here because new MapSprite renderers
                    // only appear when MapHolder gains a new direct child (CM_PageMap.Update
                    // adding MapDetailsUI(Clone), or DimensionMaps injecting a dimension root).
                    // Both events change childCount, so running the scan only on that change
                    // avoids a full GetComponentsInChildren<Transform> allocation every tick.
                    PatchMapSpriteMaterial();
                }
            }

            // ApplyPlayerIconScale is also deferred: CM_MapSyncPlayerGUIItem(Clone)
            // children are added to MapMoverElements by CM_PageMap.Update() after
            // InitFromMapPage returns, so any call at init time silently iterates zero
            // children. We retry here until at least one icon is present, then apply
            // once and latch the flag so it is not repeated every tick.
            if (!_playerIconScaleApplied && _mapMoverElements != null && !_isFullMapOpen) {
                for (int i = 0; i < _mapMoverElements.childCount; i++) {
                    Transform child = _mapMoverElements.GetChild(i);
                    if (child != null &&
                        child.name == "CM_MapSyncPlayerGUIItem(Clone)") {
                        ApplyPlayerIconScale();
                        _playerIconScaleApplied = true;
                        break;
                    }
                }
            }

            // ApplyObjectIconScale is deferred for the same reason: the
            // CM_MapZoneGUIItem → AreaRoot → GUIObjRoot subtree is built by
            // CM_PageMap.Update() after init. We probe for the first populated
            // GUIObjRoot before applying so we never silently iterate zero objects.
            // The search mirrors SetObjectIconScale — all direct children of MapMover
            // are checked so the probe works regardless of whether DimensionMaps
            // places zones under MapMoverElements, Reality, or Dimension_X.
            if (!_objectIconScaleApplied && _mapMover != null && !_isFullMapOpen) {
                bool found = false;
                for (int p = 0; p < _mapMover.childCount && !found; p++) {
                    Transform container = _mapMover.GetChild(p);
                    if (container == null) continue;
                    for (int z = 0; z < container.childCount && !found; z++) {
                        Transform zone = container.GetChild(z);
                        if (zone == null || !zone.name.StartsWith("CM_MapZoneGUIItem")) continue;
                        Transform areaRoot = zone.Find("AreaRoot");
                        if (areaRoot == null) continue;
                        for (int a = 0; a < areaRoot.childCount && !found; a++) {
                            Transform area = areaRoot.GetChild(a);
                            if (area == null || !area.name.StartsWith("CM_MapAreaGUIItem")) continue;
                            Transform guiObjRoot = area.Find("GUIObjRoot");
                            if (guiObjRoot != null && guiObjRoot.childCount > 0)
                                found = true;
                        }
                    }
                }
                if (found) {
                    ApplyObjectIconScale();
                    _objectIconScaleApplied = true;
                }
            }
        }


        public static void OnFullMapOpened() {
            if (IsTickingUpdate) return;
            _isFullMapOpen = true;
            // Ensure the host is active regardless of menu-suppression state —
            // MapHolder lives inside it and must be enabled for the full map to render.
            if (_mapHolderHost != null)
                _mapHolderHost.SetActive(true);
            // Reset host rotation so the fullscreen map always opens with North up,
            // regardless of the player's current facing direction.
            // CenterOnLocalPlayer() will reapply player rotation on the first minimap
            // frame after the map is closed.
            if (_mapHolderHost != null)
                _mapHolderHost.transform.localEulerAngles = Vector3.zero;
            if (_mapHolderInstance != null)
                SetLayerFlat(MinimapPlugin.UILayer);
            RestorePlayerIconScale();
            RestoreObjectIconScale();
            SetGridVisible(true);   // restore grid for full-screen map
            if (BackgroundPanel != null)
                BackgroundPanel.SetActive(false);

            // Switch to the fullscreen zoom. _minimapScale is already current
            // (TickMapUpdate snaps it every frame in minimap mode), so we don't
            // need to read it from localScale here — just apply _fullmapScale.
            if (_mapHolderInstance != null) {
                _mapHolderInstance.transform.localScale = new Vector3(_fullmapScale, _fullmapScale, 1f);
                if (MapPageInstance != null)
                    MapPageInstance.m_scaleCurrent = _fullmapScale;
            }
        }


        public static void OnFullMapClosed() {
            if (IsTickingUpdate) return;
            _isFullMapOpen = false;
            if (_mapHolderInstance != null)
                SetLayerFlat(MinimapPlugin.MinimapLayer);
            ApplyPlayerIconScale();
            ApplyObjectIconScale();
            SetGridVisible(false);  // hide grid on minimap
            RefreshPanelVisibility();

            // Remember the current fullscreen zoom, then switch to the minimap zoom.
            if (_mapHolderInstance != null) {
                _fullmapScale = _mapHolderInstance.transform.localScale.x;
                _mapHolderInstance.transform.localScale = new Vector3(_minimapScale, _minimapScale, 1f);
                if (MapPageInstance != null)
                    MapPageInstance.m_scaleCurrent = _minimapScale;
            }
        }


        public static void OnPlayerLayerStateChanged(bool playerLayerActive) {
            if (_minimapCamera == null) return;
            _isCameraEnabledByPlayerLayer = playerLayerActive;
            _minimapCamera.enabled = playerLayerActive;
            RefreshPanelVisibility();
        }


        // Called when MainMenuLayer's active state changes.
        // MainMenuLayer is active during all non-gameplay menus (lobby, loadout,
        // rundown, etc.) so we suppress the minimap whenever it's on.
        public static void OnMenuLayerStateChanged(bool menuLayerActive) {
            _isMenuLayerActive = menuLayerActive;
            RefreshPanelVisibility();
        }


        // Called by MinimapToggler when MapUpdateRate > 0 to pulse the camera
        // enabled state exactly on tick frames. Guards against the camera being
        // off due to PlayerLayer state (e.g. player dead).
        public static void SetMinimapCameraForTick(bool enable) {
            if (_minimapCamera == null) return;
            // Only pulse on; never force on if PlayerLayer says camera should be off
            if (enable && !_minimapCamera.enabled) {
                // Only re-enable if the player layer is currently active
                // (i.e. camera was ticked off by us, not by OnPlayerLayerStateChanged)
                _minimapCamera.enabled = _isCameraEnabledByPlayerLayer;
            } else if (!enable && _isCameraEnabledByPlayerLayer) {
                _minimapCamera.enabled = false;
            }
        }

        private static void RefreshPanelVisibility() {
            if (BackgroundPanel == null) return;
            bool show = ShouldShow();

            BackgroundPanel.SetActive(show);
            // Host must be active whenever MapHolder needs to render — either for
            // the minimap (show) OR for the full map (_isFullMapOpen).
            // Tying it to show alone would disable MapHolder while the full
            // map is open, making it invisible.
            if (_mapHolderHost != null)
                _mapHolderHost.SetActive(show || _isFullMapOpen);
            // Lines follow the same visibility as the minimap panel.
            foreach (var go in _playerLineObjects)
                if (go != null && go.Pointer != IntPtr.Zero)
                    go.SetActive(show);
            // Label follows panel visibility and the ShowLocationLabel toggle.
            if (_locationLabel != null && _locationLabel.Pointer != IntPtr.Zero)
                _locationLabel.gameObject.SetActive(show && _cfgShowLocationLabel);
            // Compass follows panel visibility, MapMatchPlayerRotation, and the ShowCompass toggle.
            if (_compassRoot != null && _compassRoot.Pointer != IntPtr.Zero)
                _compassRoot.SetActive(show && _cfgMatchRotation && _cfgShowCompass);
        }


        // Falls back gracefully if the cache is empty.
        private static void SetLayerFlat(int layer) {
            foreach (var go in _mapHolderAllObjects)
                if (go != null) go.layer = layer;
        }


        // Recursive tree walk used ONCE at init to populate _mapHolderAllObjects.
        // Also kept for the Cleanup fallback when init did not complete.
        private static void CollectAllChildren(GameObject go, List<GameObject> result) {
            if (go == null) return;
            result.Add(go);
            for (int i = 0; i < go.transform.childCount; i++)
                CollectAllChildren(go.transform.GetChild(i).gameObject, result);
        }


        // Kept only for the Cleanup() safety fallback.
        private static void SetLayerRecursively(GameObject go, int layer) {
            if (go == null) return;
            go.layer = layer;
            for (int i = 0; i < go.transform.childCount; i++)
                SetLayerRecursively(go.transform.GetChild(i).gameObject, layer);
        }


        // Called once after MapHolder is available. Finds every MapSprite under
        // MapHolder and instances its material so we can blank/restore _GridTile
        // per-sprite without touching the game's shared material.
        //
        // There is one MapSprite in the base game (MapDetailsUI(Clone)/MapSprite)
        // and one per active dimension when DimensionMaps is running
        // (MapDetailsUI(Clone)_Reality/MapSprite, MapDetailsUI(Clone)_Dimension_1/MapSprite, …).
        // All must be treated identically; the lists grow incrementally so repeated
        // calls safely add newly-spawned sprites without double-instancing existing ones.
        private static void PatchMapSpriteMaterial() {
            try {
                // Collect every transform named "MapSprite" under MapHolder.
                foreach (var t in _mapHolderInstance
                    .GetComponentsInChildren<Transform>(true)) {
                    if (t.name != "MapSprite") continue;

                    var sr = t.GetComponent<SpriteRenderer>();
                    if (sr == null) continue;

                    // Skip if we already own this renderer's material instance.
                    bool alreadyOwned = false;
                    for (int i = 0; i < _mapSpriteRenderers.Count; i++) {
                        if (_mapSpriteRenderers[i] != null &&
                            _mapSpriteRenderers[i].Pointer == sr.Pointer) {
                            alreadyOwned = true;
                            break;
                        }
                    }
                    if (alreadyOwned) continue;

                    var orig = sr.sharedMaterial.GetTexture("_GridTile");
                    var mat  = new Material(sr.sharedMaterial);
                    // Assign our instance AFTER caching the original texture so
                    // Cleanup() can restore it to the correct sharedMaterial.
                    sr.sharedMaterial = mat;

                    _mapSpriteRenderers.Add(sr);
                    _mapSpriteMats.Add(mat);
                    _gridTileOriginals.Add(orig);

                    Debug.Log($"[Minimap] Instanced MapSprite material '{mat.name}' " +
                              $"(#{_mapSpriteRenderers.Count}, parent: {t.parent?.name ?? "?"}). " +
                              $"_GridTile = {(orig != null ? orig.name : "null")}");
                }

                if (_mapSpriteRenderers.Count == 0) return;

                // Apply blank immediately — we start in minimap mode.
                SetGridVisible(false);

            } catch (Exception ex) {
                Debug.LogWarning($"[Minimap] PatchMapSpriteMaterial failed: {ex.Message}");
            }
        }


        // Toggles _GridTile on every instanced MapSprite material.
        // visible=true  → restore original texture (full map mode)
        // visible=false → assign _blankGridTile (minimap mode)
        // No-ops if PatchMapSpriteMaterial hasn't run yet.
        private static void SetGridVisible(bool visible) {
            if (_mapSpriteMats.Count == 0) return;
            for (int i = 0; i < _mapSpriteMats.Count; i++) {
                var mat = _mapSpriteMats[i];
                if (mat == null || mat.Pointer == IntPtr.Zero) continue;
                mat.SetTexture("_GridTile", visible ? _gridTileOriginals[i] : _blankGridTile);
            }
        }


        // --------------------------------------------------------
        //  Scales every CM_MapSyncPlayerGUIItem in MapMoverElements.
        //  Vector3.one is the baseline — scale is never read from the
        //  item itself to avoid compounding across open/close cycles.
        //  A multiplier of 1.0 is a no-op.
        // --------------------------------------------------------
        private static void SetPlayerIconScale(float mult) {
            if (_mapMoverElements == null) return;
            Vector3 scale = Vector3.one * mult;
            for (int i = 0; i < _mapMoverElements.childCount; i++) {
                Transform item = _mapMoverElements.GetChild(i);
                if (item == null) continue;
                if (item.name != "CM_MapSyncPlayerGUIItem(Clone)") continue;
                item.localScale = scale;
            }
        }

        public static void ApplyPlayerIconScale()   => SetPlayerIconScale(MinimapPlugin.PlayerIconScale.Value);
        public static void RestorePlayerIconScale()  => SetPlayerIconScale(1f);


        // --------------------------------------------------------
        //  Scales direct children of every GUIObjRoot found under any
        //  CM_MapZoneGUIItem(Clone) anywhere beneath MapMover.
        //
        //  The parent that holds CM_MapZoneGUIItem(Clone) items varies:
        //    Base game:      MapMover → MapMoverElements → CM_MapZoneGUIItem(Clone)
        //    DimensionMaps:  MapMover → Reality          → CM_MapZoneGUIItem(Clone)
        //                    MapMover → Dimension_X      → CM_MapZoneGUIItem(Clone)
        //
        //  Iterating ALL direct children of MapMover (one level up from the
        //  zone containers) covers every layout without coupling to either mod.
        //
        //  CM_MapSign children are always skipped — their pivot is not centered
        //  so any scale change shifts their position.
        //  Vector3.one is the baseline to prevent compounding.
        // --------------------------------------------------------
        private static void SetObjectIconScale(float mult) {
            if (_mapMover == null) return;
            Vector3 scale = Vector3.one * mult;

            for (int p = 0; p < _mapMover.childCount; p++) {
                Transform container = _mapMover.GetChild(p);
                if (container == null) continue;

                for (int z = 0; z < container.childCount; z++) {
                    Transform zone = container.GetChild(z);
                    if (zone == null) continue;
                    if (!zone.name.StartsWith("CM_MapZoneGUIItem")) continue;

                    Transform areaRoot = zone.Find("AreaRoot");
                    if (areaRoot == null) continue;

                    for (int a = 0; a < areaRoot.childCount; a++) {
                        Transform area = areaRoot.GetChild(a);
                        if (area == null) continue;
                        if (!area.name.StartsWith("CM_MapAreaGUIItem")) continue;

                        Transform guiObjRoot = area.Find("GUIObjRoot");
                        if (guiObjRoot == null) continue;

                        for (int i = 0; i < guiObjRoot.childCount; i++) {
                            Transform icon = guiObjRoot.GetChild(i);
                            if (icon == null) continue;
                            if (icon.name.StartsWith("CM_MapSign")) continue;
                            icon.localScale = scale;
                        }
                    }
                }
            }
        }

        public static void ApplyObjectIconScale()   => SetObjectIconScale(MinimapPlugin.MinimapObjectIconScale.Value);
        public static void RestoreObjectIconScale()  => SetObjectIconScale(1f);


        public static void DestroyPlayerLines() {
            foreach (var go in _playerLineObjects) {
                if (go != null && go.Pointer != IntPtr.Zero)
                    GameObject.Destroy(go);
            }
            // Player line GOs are always appended as a contiguous tail of
            // _mapHolderAllObjects. RemoveRange from the recorded insertion
            // index is O(1) vs O(n * list_size) for per-entry List.Remove.
            if (_playerLineInsertionIndex >= 0 &&
                _playerLineInsertionIndex < _mapHolderAllObjects.Count) {
                _mapHolderAllObjects.RemoveRange(
                    _playerLineInsertionIndex,
                    _mapHolderAllObjects.Count - _playerLineInsertionIndex);
            }
            _playerLineInsertionIndex = -1;
            _playerLineObjects.Clear();
            _cachedPlayerItems.Clear();
            _cachedLineRenderers.Clear();
            _playerCountNextCheckTime = 0f; // ensure fresh check after next init
        }


        // --------------------------------------------------------
        //  Updates the font size and box dimensions on every compass
        //  direction label. Recalculates the orbit radius to keep the
        //  labels properly spaced relative to the panel after the change.
        // --------------------------------------------------------
        private static void ApplyCompassFontSize(int fontSize) {
            if (_compassLabelRects == null ||
                _compassRoot       == null ||
                _compassRoot.Pointer == IntPtr.Zero) return;

            for (int i = 0; i < _compassLabelRects.Length; i++) {
                var rect = _compassLabelRects[i];
                if (rect == null || rect.Pointer == IntPtr.Zero) continue;
                float labelBox = fontSize * 1.8f;
                rect.sizeDelta = new Vector2(labelBox, labelBox);
                var text = rect.gameObject
                    .GetComponent(Il2CppType.Of<Text>())
                    ?.Cast<Text>();
                if (text != null && text.Pointer != IntPtr.Zero)
                    text.fontSize = fontSize;
            }

            // Recompute orbit radius from the current panel size.
            if (BackgroundPanel != null && BackgroundPanel.Pointer != IntPtr.Zero) {
                var bgRect = BackgroundPanel
                    .GetComponent(Il2CppType.Of<RectTransform>())
                    .Cast<RectTransform>();
                if (bgRect != null && bgRect.Pointer != IntPtr.Zero) {
                    float halfSize = Mathf.Min(bgRect.sizeDelta.x, bgRect.sizeDelta.y) * 0.5f;
                    _compassRadius = halfSize * 0.88f;
                }
            }
        }


        // --------------------------------------------------------
        //  Reads the four compass color config entries and writes
        //  them directly to the Text components on the label objects.
        // --------------------------------------------------------
        private static void ApplyCompassColors() {
            if (_compassLabelRects == null ||
                _compassRoot       == null ||
                _compassRoot.Pointer == IntPtr.Zero) return;

            Color[] colors = {
                ParseColor(MinimapPlugin.CompassNorthColor.Value, Color.white, "CompassNorthColor"),
                ParseColor(MinimapPlugin.CompassSouthColor.Value, Color.white, "CompassSouthColor"),
                ParseColor(MinimapPlugin.CompassEastColor.Value,  Color.white, "CompassEastColor"),
                ParseColor(MinimapPlugin.CompassWestColor.Value,  Color.white, "CompassWestColor"),
            };

            for (int i = 0; i < _compassLabelRects.Length; i++) {
                var rect = _compassLabelRects[i];
                if (rect == null || rect.Pointer == IntPtr.Zero) continue;
                var text = rect.gameObject
                    .GetComponent(Il2CppType.Of<Text>())
                    ?.Cast<Text>();
                if (text != null && text.Pointer != IntPtr.Zero)
                    text.color = colors[i];
            }
        }


        // Accepts two formats:
        //   • Hex:    #rrggbb  (e.g. "#ff9933")  — alpha is always 1.0
        //   • Legacy: R G B A  (e.g. "1 0.6 0.2 1", components 0.0–1.0)
        // Returns fallback and logs a warning if parsing fails.
        private static Color ParseColor(string raw, Color fallback, string configName = "") {
            try {
                string trimmed = raw.Trim();

                // --- Hex format: #rrggbb ---
                if (trimmed.StartsWith("#") && trimmed.Length == 7) {
                    int r = Convert.ToInt32(trimmed.Substring(1, 2), 16);
                    int g = Convert.ToInt32(trimmed.Substring(3, 2), 16);
                    int b = Convert.ToInt32(trimmed.Substring(5, 2), 16);
                    return new Color(r / 255f, g / 255f, b / 255f, 1f);
                }

                // --- Legacy format: R G B A (each component 0.0–1.0) ---
                string[] parts = trimmed.Split(' ');
                if (parts.Length == 4 &&
                    float.TryParse(parts[0], out float fr) &&
                    float.TryParse(parts[1], out float fg) &&
                    float.TryParse(parts[2], out float fb) &&
                    float.TryParse(parts[3], out float fa))
                    return new Color(fr, fg, fb, fa);
            } catch { }
            string label = string.IsNullOrEmpty(configName) ? raw : configName;
            Debug.LogWarning($"[MinimapMod] Color parse failed for '{label}' — using fallback.");
            return fallback;
        }


        // Parses "R G B A" from MapBackgroundZoomColor config. Falls back to a
        // visible orange (1 0.6 0.2 1) if the value is malformed so the feature
        // still works even if the user enters an invalid string.
        // Result is cached — the config cannot change mid-session.
        private static Color ParseZoomColor() {
            _cachedZoomColor ??= ParseColor(MinimapPlugin.MapBackgroundZoomColor.Value,
                                            new Color(1f, 0.6f, 0.2f, 1f), "MapBackgroundZoomColor");
            return _cachedZoomColor.Value;
        }


        // Derives the border color from the zoom color by adding 0.15 to the green
        // channel (clamped to 1). This keeps the border in the same hue family as
        // the background flash without any additional config entry.
        // Result is cached alongside the zoom color.
        private static Color ParseBorderColor() {
            if (_cachedBorderColor == null) {
                Color c = ParseZoomColor();
                _cachedBorderColor = new Color(c.r, Mathf.Min(c.g + 0.15f, 1f), c.b, c.a);
            }
            return _cachedBorderColor.Value;
        }


        // --------------------------------------------------------
        //  Writes the new opacity value to the CanvasGroup that sits
        //  on CanvasRoot.  CanvasGroup.alpha uniformly fades all
        //  children without modifying any individual Graphic color —
        //  the zoom-color flash and drama-state label colors are
        //  therefore completely unaffected.
        //
        //  Called once at init (via EnsureCreated's initial alpha set)
        //  and again by LiveConfigTick whenever the snapshot diverges.
        //  Not a per-frame path: no _cfg cache is needed.
        // --------------------------------------------------------
        private static void ApplyMinimapOpacity(float opacity) {
            var cg = OverlayCanvasManager.CanvasGroup;
            if (cg == null || cg.Pointer == IntPtr.Zero) return;
            cg.alpha = opacity; // already clamped to [0,1] by AcceptableValueRange
        }


        // --------------------------------------------------------
        //  Called once per second from MinimapToggler.Update() to
        //  detect config changes made by an external tool (e.g. the
        //  Gale Mod Manager) and apply them without a restart.
        //
        //  Each watched ConfigEntry is compared against its snapshot.
        //  On a mismatch the snapshot is updated and the minimal
        //  side-effect needed to honour the new value is triggered.
        //  All logic is guarded so no-ops when the UI isn't built yet.
        // --------------------------------------------------------
        public static void LiveConfigTick() {

            // Nothing to do if the minimap hasn't been initialised yet.
            if (BackgroundPanel == null || BackgroundPanel.Pointer == IntPtr.Zero) return;

            // Config.Reload() was already called on the background thread by the
            // LiveEdit file-watcher callback. All ConfigEntry<T>.Value reads below
            // now reflect the updated values written by the external manager.
            try {
                // ---- MapShape --------------------------------------------------
                // Check this first — it destroys and recreates the entire panel
                // hierarchy, so any layout or compass work below would be wasted
                // if shape changed in the same save as other values.
                if (MinimapPlugin.MapShape.Value != _snapMapShape) {
                    _snapMapShape = MinimapPlugin.MapShape.Value;
                    RebuildPanel();
                    if (_cfgMatchRotation && _cfgShowCompass)
                    {
                        CenterOnLocalPlayer(true);
                    }
                    return; // RebuildPanel calls BuildUI which re-snapshots layout too
                }

                // ---- Layout (MapScale / Anchor / Offset) -------------------
                bool layoutDirty =
                    MinimapPlugin.MapScale.Value  != _snapMapScale  ||
                    MinimapPlugin.AnchorX.Value   != _snapAnchorX   ||
                    MinimapPlugin.AnchorY.Value   != _snapAnchorY   ||
                    MinimapPlugin.OffsetX.Value   != _snapOffsetX   ||
                    MinimapPlugin.OffsetY.Value   != _snapOffsetY;
                if (layoutDirty) {
                    _snapMapScale = MinimapPlugin.MapScale.Value;
                    _snapAnchorX  = MinimapPlugin.AnchorX.Value;
                    _snapAnchorY  = MinimapPlugin.AnchorY.Value;
                    _snapOffsetX  = MinimapPlugin.OffsetX.Value;
                    _snapOffsetY  = MinimapPlugin.OffsetY.Value;
                    ApplyPanelLayout();
                }

                // ---- Zoom background color ---------------------------------
                if (MinimapPlugin.MapBackgroundZoomColor.Value != _snapMapBackgroundZoomColor) {
                    _snapMapBackgroundZoomColor = MinimapPlugin.MapBackgroundZoomColor.Value;
                    _cachedZoomColor   = null;
                    _cachedBorderColor = null;
                    // Flip _wasZoomHeld so UpdateZoomBackground() triggers a re-draw
                    // on the very next frame regardless of current key state.
                    _wasZoomHeld = !Input.GetKey(_cfgZoomKey);
                }

                // ---- Keys --------------------------------------------------
                if (MinimapPlugin.ToggleKey.Value != _snapToggleKey) {
                    _snapToggleKey = MinimapPlugin.ToggleKey.Value;
                    _cfgToggleKey  = _snapToggleKey;
                }
                if (MinimapPlugin.ZoomKey.Value != _snapZoomKey) {
                    _snapZoomKey = MinimapPlugin.ZoomKey.Value;
                    _cfgZoomKey  = _snapZoomKey;
                }
                if (MinimapPlugin.SuppressInventoryOnZoom.Value != _snapSuppressInventory) {
                    _snapSuppressInventory = MinimapPlugin.SuppressInventoryOnZoom.Value;
                    _cfgSuppressInventory  = _snapSuppressInventory;
                }

                // ---- MapMatchPlayerRotation ------------------------------------
                if (MinimapPlugin.MapMatchPlayerRotation.Value != _snapMatchRotation) {
                    _snapMatchRotation = MinimapPlugin.MapMatchPlayerRotation.Value;
                    _cfgMatchRotation  = _snapMatchRotation;

                    if (_cfgMatchRotation) {
                        // Rotation just enabled — build the compass if it doesn't exist yet.
                        if (_compassRoot == null || _compassRoot.Pointer == IntPtr.Zero)
                            BuildCompass();
                            CenterOnLocalPlayer(true);
                    } else {
                        // Rotation just disabled — snap the map back to a fixed orientation
                        // and hide the compass (RefreshPanelVisibility handles the latter).
                        if (_mapHolderHost != null)
                            _mapHolderHost.transform.localEulerAngles = Vector3.zero;
                    }
                    RefreshPanelVisibility();
                }

                // ---- MapUpdateRate -----------------------------------------
                // No side-effect needed — MinimapToggler.Update reads SnapMapUpdateRate.
                if (MinimapPlugin.MapUpdateRate.Value != _snapMapUpdateRate)
                    _snapMapUpdateRate = MinimapPlugin.MapUpdateRate.Value;

                // ---- Player lines ------------------------------------------
                if (MinimapPlugin.PlayerLineThickness.Value != _snapPlayerLineThickness) {
                    _snapPlayerLineThickness = MinimapPlugin.PlayerLineThickness.Value;
                    _cfgPlayerLineThickness  = _snapPlayerLineThickness;
                    // Destroy pool so UpdatePlayerLines() rebuilds it with new width.
                    DestroyPlayerLines();
                }

                // ---- Icon scales -------------------------------------------
                if (MinimapPlugin.PlayerIconScale.Value != _snapPlayerIconScale) {
                    _snapPlayerIconScale = MinimapPlugin.PlayerIconScale.Value;
                    if (!_isFullMapOpen) ApplyPlayerIconScale();
                }
                if (MinimapPlugin.MinimapObjectIconScale.Value != _snapMinimapObjectIconScale) {
                    _snapMinimapObjectIconScale = MinimapPlugin.MinimapObjectIconScale.Value;
                    if (!_isFullMapOpen) ApplyObjectIconScale();
                }

                // ---- ShowLocationLabel -------------------------------------
                if (MinimapPlugin.ShowLocationLabel.Value != _snapShowLocationLabel) {
                    _snapShowLocationLabel = MinimapPlugin.ShowLocationLabel.Value;
                    _cfgShowLocationLabel  = _snapShowLocationLabel;
                    RefreshPanelVisibility();
                }

                // ---- Label font size ---------------------------------------
                if (MinimapPlugin.LocationLabelFontSize.Value != _snapLocationLabelFontSize) {
                    _snapLocationLabelFontSize = MinimapPlugin.LocationLabelFontSize.Value;
                    if (_locationLabel != null && _locationLabel.Pointer != IntPtr.Zero) {
                        _locationLabel.fontSize = _snapLocationLabelFontSize;
                        // Re-apply position so sizeDelta (height = fontSize + 8) is recalculated.
                        ApplyLabelPosition(MinimapPlugin.LocationLabelPosition.Value);
                    }
                }

                // ---- Label position (Top / Bottom) -------------------------
                if (MinimapPlugin.LocationLabelPosition.Value != _snapLocationLabelPosition) {
                    _snapLocationLabelPosition = MinimapPlugin.LocationLabelPosition.Value;
                    ApplyLabelPosition(_snapLocationLabelPosition);
                }

                // ---- Label font family -------------------------------------
                if (MinimapPlugin.LocationLabelFont.Value != _snapLocationLabelFont) {
                    _snapLocationLabelFont = MinimapPlugin.LocationLabelFont.Value;
                    if (_locationLabel != null && _locationLabel.Pointer != IntPtr.Zero) {
                        string fontName = _snapLocationLabelFont.Trim();
                        string fontRes  = fontName.EndsWith(".ttf",
                                              System.StringComparison.OrdinalIgnoreCase)
                                          ? fontName : fontName + ".ttf";
                        Font resolvedFont = Resources.GetBuiltinResource<Font>(fontRes);
                        if (resolvedFont == null) {
                            Debug.LogWarning($"[MinimapMod] Font '{fontRes}' not found — falling back to Arial.");
                            resolvedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
                        }
                        _locationLabel.font = resolvedFont;
                    }
                }

                // ---- Label outline -----------------------------------------
                bool outlineDirty =
                    MinimapPlugin.LabelOutlineColor.Value     != _snapLabelOutlineColor ||
                    MinimapPlugin.LabelOutlineThickness.Value != _snapLabelOutlineThickness;
                if (outlineDirty) {
                    _snapLabelOutlineColor     = MinimapPlugin.LabelOutlineColor.Value;
                    _snapLabelOutlineThickness = MinimapPlugin.LabelOutlineThickness.Value;
                    if (_locationLabel != null && _locationLabel.Pointer != IntPtr.Zero) {
                        var outline = _locationLabel.gameObject
                            .GetComponent(Il2CppType.Of<Outline>())
                            ?.Cast<Outline>();
                        if (outline != null && outline.Pointer != IntPtr.Zero) {
                            outline.effectColor    = ParseColor(_snapLabelOutlineColor,
                                                        new Color(0f, 0f, 0f, 1f), "LabelOutlineColor");
                            outline.effectDistance = new Vector2(_snapLabelOutlineThickness,
                                                                -_snapLabelOutlineThickness);
                        }
                    }
                }

                // ---- DetectCombatState toggle ------------------------------
                if (MinimapPlugin.DetectCombatState.Value != _snapDetectCombatState) {
                    _snapDetectCombatState = MinimapPlugin.DetectCombatState.Value;
                    _cfgDetectCombatState  = _snapDetectCombatState;
                    if (_locationLabel != null && _locationLabel.Pointer != IntPtr.Zero) {
                        if (_cfgDetectCombatState) {
                            // Enabled — immediately apply the current drama-state color
                            // and sync all debounce fields so UpdateLocationLabel starts clean.
                            DRAMA_State cur = DramaManager.CurrentStateEnum;
                            _locationLabel.color = GetDramaStateColor(cur);
                            _lastDramaState    = cur;
                            _pendingDramaState = cur;
                            _pendingStateTime  = -1f;
                        } else {
                            // Disabled — revert label to plain white.
                            _locationLabel.color = Color.white;
                            _lastDramaState = DramaManager.CurrentStateEnum;
                        }
                    }
                }

                // ---- Drama-state colors ------------------------------------
                bool dramaDirty =
                    MinimapPlugin.ColorElevatorIdle.Value      != _snapColorElevatorIdle      ||
                    MinimapPlugin.ColorElevatorGoingDown.Value != _snapColorElevatorGoingDown  ||
                    MinimapPlugin.ColorUndetected.Value        != _snapColorUndetected         ||
                    MinimapPlugin.ColorEncounter.Value         != _snapColorEncounter          ||
                    MinimapPlugin.ColorCombat.Value            != _snapColorCombat             ||
                    MinimapPlugin.ColorSurvival.Value          != _snapColorSurvival           ||
                    MinimapPlugin.ColorIntentionalCombat.Value != _snapColorIntentionalCombat;
                if (dramaDirty) {
                    _snapColorElevatorIdle      = MinimapPlugin.ColorElevatorIdle.Value;
                    _snapColorElevatorGoingDown = MinimapPlugin.ColorElevatorGoingDown.Value;
                    _snapColorUndetected        = MinimapPlugin.ColorUndetected.Value;
                    _snapColorEncounter         = MinimapPlugin.ColorEncounter.Value;
                    _snapColorCombat            = MinimapPlugin.ColorCombat.Value;
                    _snapColorSurvival          = MinimapPlugin.ColorSurvival.Value;
                    _snapColorIntentionalCombat = MinimapPlugin.ColorIntentionalCombat.Value;
                    // Re-parse into the Color cache so GetDramaStateColor() picks up
                    // the new values immediately on the next state transition.
                    _cachedColorElevatorIdle      = ParseColor(_snapColorElevatorIdle,      new Color(0.75f, 0.75f, 0.75f, 1f), "ColorElevatorIdle");
                    _cachedColorElevatorGoingDown = ParseColor(_snapColorElevatorGoingDown, new Color(0.75f, 0.75f, 0.75f, 1f), "ColorElevatorGoingDown");
                    _cachedColorUndetected        = ParseColor(_snapColorUndetected,         new Color(0.10f, 0.88f, 0.55f, 1f), "ColorUndetected");
                    _cachedColorEncounter         = ParseColor(_snapColorEncounter,          new Color(1.00f, 0.55f, 0.10f, 1f), "ColorEncounter");
                    _cachedColorCombat            = ParseColor(_snapColorCombat,             new Color(1.00f, 1.00f, 0f, 1f), "ColorCombat");
                    _cachedColorSurvival          = ParseColor(_snapColorSurvival,           new Color(0.85f, 0.05f, 0.05f, 1f), "ColorSurvival");
                    _cachedColorIntentionalCombat = ParseColor(_snapColorIntentionalCombat,  new Color(1.00f, 0.35f, 0.10f, 1f), "ColorIntentionalCombat");
                    // Re-apply current drama color immediately so the change is visible
                    // without waiting for the next state transition.
                    if (_cfgDetectCombatState &&
                        _locationLabel != null && _locationLabel.Pointer != IntPtr.Zero) {
                        DRAMA_State cur = DramaManager.CurrentStateEnum;
                        _locationLabel.color = GetDramaStateColor(cur);
                        _lastDramaState    = cur;
                        _pendingDramaState = cur;
                        _pendingStateTime  = -1f;
                    }
                }

                // ---- ShowCompass -------------------------------------------
                if (MinimapPlugin.ShowCompass.Value != _snapShowCompass) {
                    _snapShowCompass = MinimapPlugin.ShowCompass.Value;
                    _cfgShowCompass  = _snapShowCompass;
                    RefreshPanelVisibility();
                }

                // ---- Compass font size -------------------------------------
                if (MinimapPlugin.CompassFontSize.Value != _snapCompassFontSize) {
                    _snapCompassFontSize = MinimapPlugin.CompassFontSize.Value;
                    ApplyCompassFontSize(_snapCompassFontSize);
                }

                // ---- Compass cardinal colors --------------------------------
                bool compassColorDirty =
                    MinimapPlugin.CompassNorthColor.Value != _snapCompassNorthColor ||
                    MinimapPlugin.CompassSouthColor.Value != _snapCompassSouthColor ||
                    MinimapPlugin.CompassEastColor.Value  != _snapCompassEastColor  ||
                    MinimapPlugin.CompassWestColor.Value  != _snapCompassWestColor;
                if (compassColorDirty) {
                    _snapCompassNorthColor = MinimapPlugin.CompassNorthColor.Value;
                    _snapCompassSouthColor = MinimapPlugin.CompassSouthColor.Value;
                    _snapCompassEastColor  = MinimapPlugin.CompassEastColor.Value;
                    _snapCompassWestColor  = MinimapPlugin.CompassWestColor.Value;
                    ApplyCompassColors();
                }

                // ---- Opacity -----------------------------------------------
                // CanvasGroup.alpha fades the whole overlay uniformly without
                // touching any individual Graphic color. Zoom-color and drama-
                // state color channels are therefore entirely unaffected.
                if (MinimapPlugin.MinimapOpacity.Value != _snapMinimapOpacity) {
                    _snapMinimapOpacity = MinimapPlugin.MinimapOpacity.Value;
                    ApplyMinimapOpacity(_snapMinimapOpacity);
                }

            } catch (Exception ex) {
                Debug.LogWarning($"[MinimapMod] LiveConfigTick failed: {ex.Message}");
            }
        }


    }


    // --------------------------------------------------------
    //  Harmony patch — CM_PageMap.Setup()
    //  Fires at the start of each new level load, during normal
    //  Unity operation (not inside BasePlugin.Load), so MonoBehaviours
    //  added here are correctly registered for Update().
    //
    //  Responsibilities:
    //   1. Add MinimapToggler to CanvasRoot the first time — doing this
    //      here (not in Load) ensures Unity's component scheduler picks
    //      it up and its Update() ticks every frame.
    //   2. Cleanup the previous level's minimap state.
    //   3. Cache the live __instance reference so FindMapPage() works
    //      before Tab has ever been pressed.  CM_PageMap_CellUI(Clone)
    //      is inactive until first Tab, so GameObject.Find cannot reach
    //      it; __instance bypasses the active/inactive constraint.
    // --------------------------------------------------------
    [HarmonyPatch(typeof(CM_PageMap), nameof(CM_PageMap.Setup))]
    public static class Patch_CM_PageMap_Setup {
        public static void Postfix(CM_PageMap __instance) {

            // 1. Ensure the overlay canvas exists.
            OverlayCanvasManager.EnsureCreated();

            // 1a. Refresh hot-path config cache — must happen before Update() runs
            //     so CheckToggle, UpdateZoomBackground, etc. see correct values.
            MinimapManager.CacheHotConfig();

            // 2. Add MinimapToggler once — the null check prevents duplicates
            //    across level-to-level transitions (DontDestroyOnLoad keeps the
            //    CanvasRoot alive, so the component persists between levels).
            if (OverlayCanvasManager.CanvasRoot != null &&
                OverlayCanvasManager.CanvasRoot.GetComponent<MinimapToggler>() == null) {
                OverlayCanvasManager.CanvasRoot
                    .AddComponent(Il2CppType.Of<MinimapToggler>())
                    .Cast<MinimapToggler>();
            }

            // 3. Tear down previous level state.
            MinimapManager.Cleanup();
            MinimapToggler.ResetInitialized();
            ZoneAreaTracker.Reset();

            // 4. Cache the map page AFTER Cleanup — Cleanup nulls _cachedMapPage.
            //    This gives FindMapPage() a valid reference immediately, so the
            //    MinimapToggler's Update loop can auto-init as soon as the local
            //    player agent spawns without needing Tab to be opened first.
            MinimapManager.CacheMapPage(__instance);
        }
    }


    // --------------------------------------------------------
    //  Harmony patch — LocalPlayerAgent.InitManuallySpawned(int)
    //
    //  Fires when the local player is fully spawned into the level —
    //  which can happen BEFORE GS_StopElevatorRide (e.g. during level
    //  generation / elevator descent), causing the minimap to render
    //  against a half-built map on the loading screen.
    //
    //  Guard logic:
    //    < GS_StopElevatorRide  →  Cleanup + Reset only.  MinimapToggler.Update()
    //                               will auto-init once the elevator lands and both
    //                               the player-layer and game-state gates are satisfied.
    //    ≥ GS_StopElevatorRide  →  Direct init (covers mid-level respawns where
    //                               GS_InLevel is already active and the Update loop
    //                               may have already set _minimapInitialized = true).
    // --------------------------------------------------------
    [HarmonyPatch(typeof(LocalPlayerAgent), nameof(LocalPlayerAgent.InitManuallySpawned))]
    public static class Patch_LocalPlayerAgent_InitManuallySpawned {
        public static void Postfix() {
            try {
                MinimapManager.Cleanup();
                MinimapToggler.ResetInitialized();
                ZoneAreaTracker.Reset();

                // Elevator has not yet landed — map data is still being built.
                // Defer initialization to MinimapToggler.Update(), which will
                // auto-init once GS_StopElevatorRide is reached.
                if (GameStateManager.CurrentStateName < eGameStateName.StopElevatorRide) {
                    Debug.Log("[MinimapMod] InitManuallySpawned: pre-elevator spawn — deferring init to Update loop.");
                    return;
                }

                // GS_StopElevatorRide or later (e.g. mid-level respawn in GS_InLevel).
                // Note: Cleanup() nulls _cachedMapPage. We deliberately do NOT
                // re-cache it here because InitManuallySpawned fires AFTER
                // Patch_CM_PageMap_Setup (which already cached the live reference
                // and ran its own Cleanup+cache cycle). Re-caching would require a
                // FindMapPage() call that may return stale results at this point.
                var mapPage = MinimapManager.FindMapPage();
                if (mapPage != null) {
                    MinimapManager.InitFromMapPage(mapPage);
                    MinimapToggler.ResetInitialized(); // already initialized — prevent double-init
                    Debug.Log("[MinimapMod] InitManuallySpawned: minimap re-initialized.");
                } else {
                    Debug.LogWarning("[MinimapMod] InitManuallySpawned: FindMapPage returned null.");
                }
            } catch (Exception ex) {
                Debug.LogWarning($"[MinimapMod] InitManuallySpawned patch failed: {ex.Message}");
            }
        }
    }



    // --------------------------------------------------------
    //  Harmony patch — CM_PageMap.OnEnable()
    //  Fires when Tab is opened.
    //  Falls back to initializing here if the auto-init path has
    //  not fired yet (e.g. player opens Tab very quickly after spawn).
    //  MapPageInstance == null is sufficient: it is set by InitFromMapPage
    //  and cleared by Cleanup(), so the two always agree.
    // --------------------------------------------------------
    [HarmonyPatch(typeof(CM_PageMap), nameof(CM_PageMap.OnEnable))]
    public static class Patch_CM_PageMap_OnEnable {
        public static void Postfix(CM_PageMap __instance) {
            if (MinimapManager.IsTickingUpdate) return;

            if (MinimapManager.MapPageInstance == null)
                MinimapManager.InitFromMapPage(__instance);

            MinimapManager.OnFullMapOpened();
        }
    }



    // --------------------------------------------------------
    //  Harmony patch — CM_PageMap.OnDisable()
    //  Fires when Tab is closed.
    // --------------------------------------------------------
    [HarmonyPatch(typeof(CM_PageMap), nameof(CM_PageMap.OnDisable))]
    public static class Patch_CM_PageMap_OnDisable {
        public static void Postfix() {
            if (MinimapManager.IsTickingUpdate) return;
            MinimapManager.OnFullMapClosed();
        }
    }



    // --------------------------------------------------------
    //  Harmony patch — CM_PageBase.get_ScrollInput
    //
    //  ScrollInput is a read-only property — we can't assign it.
    //  Patching the getter means every caller (including Update())
    //  reads 0f when we want to suppress zoom, without needing to
    //  touch Update() itself or any field directly.
    //
    //  Suppress when:
    //    - We are inside our artificial tick (IsTickingUpdate), AND
    //    - The full map is not open, AND
    //    - The ZoomKey is not held
    // --------------------------------------------------------
    [HarmonyPatch(typeof(CM_PageBase), nameof(CM_PageBase.ScrollInput), MethodType.Getter)]
    public static class Patch_CM_PageBase_ScrollInput_Getter {
        public static bool Prefix(ref float __result) {
            if (!MinimapManager.IsTickingUpdate) return true;
            if (MinimapManager.IsFullMapOpen)    return true;
            if (Input.GetKey(MinimapManager._cfgZoomKey)) return true;

            __result = 0f;
            return false;
        }
    }



    // --------------------------------------------------------
    //  Harmony patch — PlayerInventoryLocal.Update()
    //
    //  Weapon slot switching via scroll wheel is driven inside
    //  PlayerInventoryLocal.Update(). When the ZoomKey is held
    //  we skip the update entirely so the player can zoom the
    //  minimap without accidentally switching weapons.
    // --------------------------------------------------------
    [HarmonyPatch(typeof(PlayerInventoryLocal), nameof(PlayerInventoryLocal.Update))]
    public static class Patch_PlayerInventoryLocal_Update_ZoomSuppress {
        public static bool Prefix() =>
            !MinimapManager._cfgSuppressInventory ||
            !Input.GetKey(MinimapManager._cfgZoomKey);
    }


    // --------------------------------------------------------
    //  Polls each frame for PlayerLayer state, auto-initializes
    //  when player enters gameplay, and ticks map updates.
    //
    //  PlayerLayer.activeSelf is the single source of truth for
    //  whether the player is alive and in gameplay. It is simpler
    //  and more reliable than tracking individual menu pages.
    //
    //  PlayerManager.GetLocalPlayerAgent() != null confirms the
    //  player object is fully spawned before we try to read the
    //  map scene — preventing initialization during loading screens
    //  where the UI exists but the player does not yet.
    //
    //  IntPtr constructor required for all IL2CPP MonoBehaviours.
    // --------------------------------------------------------
    public class MinimapToggler : MonoBehaviour {
        public MinimapToggler(IntPtr value) : base(value) { }

        private int              _tickCounter          = 0;
        private bool             _wasPlayerLayerOn     = false;
        private bool             _wasMenuLayerActive   = false;
        private bool             _minimapInitialized   = false;
        private GameObject       _playerLayer          = null;
        private GameObject       _mainMenuLayer        = null;
        private GameObject       _mapPageGO            = null;

        // Called by Patch_CM_PageMap_Setup on every level load to ensure
        // _minimapInitialized is cleared even if PlayerLayer never deactivated
        // between levels (e.g. direct level-to-level transitions).
        private static MinimapToggler _instance;
        public static void ResetInitialized() {
            if (_instance != null)
                _instance._minimapInitialized = false;
        }

        void Awake() { _instance = this; }

        // Populates both _playerLayer and _mainMenuLayer in a single GUI scene
        // search. Called only when at least one cache is stale — avoids doing
        // two independent GameObject.Find("GUI") + CellUI_Camera walks per frame.
        private void RefreshLayerCaches() {
            var gui = GameObject.Find("GUI");
            if (gui == null) return;
            Transform cam = gui.transform.Find("CellUI_Camera(Clone)")
                         ?? gui.transform.Find("CellUI_Camera");
            if (cam == null) return;

            if (_playerLayer == null || _playerLayer.Pointer == IntPtr.Zero) {
                Transform t = cam.Find("PlayerLayer");
                _playerLayer = t != null ? t.gameObject : null;

                // When PlayerLayer is (re)found, walk to the chat input's Active child
                // and hand it to MinimapManager in the same search pass.
                // Path: PlayerLayer → MovementRoot → PUI_GameEventLog_CellUI(Clone) → Active
                // This runs at most once per PlayerLayer lifetime — zero extra searches
                // on frames where the cache is already valid.
                if (_playerLayer != null) {
                    Transform movRoot = _playerLayer.transform.Find("MovementRoot");
                    Transform pui     = movRoot?.Find("PUI_GameEventLog_CellUI(Clone)");
                    Transform activeT = pui?.Find("Active");
                    MinimapManager.SetChatBoxActive(activeT?.gameObject);
                }
            }
            if (_mainMenuLayer == null || _mainMenuLayer.Pointer == IntPtr.Zero) {
                Transform t = cam.Find("MainMenuLayer");
                _mainMenuLayer = t != null ? t.gameObject : null;
            }
        }

        private GameObject FindMapPageGO() {
            if (_mainMenuLayer == null) return null;
            Transform t = _mainMenuLayer.transform.Find("CM_PageMap_CellUI(Clone)");
            if (t == null) t = _mainMenuLayer.transform.Find("CM_PageMap_CellUI");
            return t != null ? t.gameObject : null;
        }

        void Update() {

            bool gameStateReady = GameStateManager.CurrentStateName >= eGameStateName.StopElevatorRide;

            MinimapManager.CheckToggle(gameStateReady);
            MinimapManager.UpdateZoomBackground();
            MinimapManager.CenterOnLocalPlayer(false);
            MinimapManager.UpdatePlayerLines();
            // ZoneAreaTracker and UpdateLocationLabel both cross the IL2CPP boundary
            // on every tick. Skip both entirely when the label is disabled — there
            // is no consumer for CachedLabel in that state.
            if (MinimapManager.IsLabelEnabled) {
                ZoneAreaTracker.Tick();
                MinimapManager.UpdateLocationLabel();
            }

            // Apply any config changes that were detected by the LiveEdit file-watcher.
            // The watcher callback runs on a background thread and only sets the dirty
            // flag + calls Config.Reload(); all Unity API work happens here on the main thread.
            if (MinimapManager.ConsumeConfigDirty())
                MinimapManager.LiveConfigTick();

            // Refresh both layer caches in a single GUI scene search if either is stale.
            if (_playerLayer   == null || _playerLayer.Pointer   == IntPtr.Zero ||
                _mainMenuLayer == null || _mainMenuLayer.Pointer == IntPtr.Zero)
                RefreshLayerCaches();

            // Cache the map page GO — only findable once MainMenuLayer is known.
            if (_mapPageGO == null || _mapPageGO.Pointer == IntPtr.Zero)
                _mapPageGO = FindMapPageGO();

            bool playerLayerActive = _playerLayer != null && _playerLayer.activeSelf;

            // Suppress minimap when MainMenuLayer is active, UNLESS CM_PageMap is
            // the active page — the full map should still be reachable from gameplay.
            bool mapPageOpen     = _mapPageGO    != null && _mapPageGO.activeSelf;
            bool menuLayerActive = _mainMenuLayer != null && _mainMenuLayer.activeSelf
                                   && !mapPageOpen;

            // Notify on MainMenuLayer transitions — suppress minimap while any
            // non-gameplay menu (lobby, loadout, rundown, etc.) is on screen.
            if (menuLayerActive != _wasMenuLayerActive) {
                MinimapManager.OnMenuLayerStateChanged(menuLayerActive);
                _wasMenuLayerActive = menuLayerActive;
            }

            // -- Auto-initialize on level entry --
            // Requires THREE conditions to all be true simultaneously:
            //   1. PlayerLayer active     — player is alive and in gameplay UI.
            //   2. Local player agent     — agent is fully spawned (not just a menu transition).
            //   3. GS_StopElevatorRide+  — elevator has landed; map data is final.
            //      Checking >= StopElevatorRide also covers GS_InLevel so respawn
            //      re-inits (driven by InitManuallySpawned) are handled correctly there.
            //      Without this gate, InitManuallySpawned fires during level generation
            //      and the minimap bootstraps against a half-built map on the loading screen.
            if (playerLayerActive && gameStateReady && !_minimapInitialized) {
                try {
                    var localAgent = PlayerManager.GetLocalPlayerAgent();
                    if (localAgent != null && localAgent.Pointer != IntPtr.Zero) {
                        var mapPage = MinimapManager.FindMapPage();
                        if (mapPage != null) {
                            MinimapManager.InitFromMapPage(mapPage);
                            _minimapInitialized = true;
                        }
                    }
                } catch (Exception ex) {
                    Debug.LogWarning($"[MinimapMod] Auto-init check failed: {ex.Message}");
                }
            }

            if (!playerLayerActive && _minimapInitialized) {
                _minimapInitialized = false;
            }

            // Notify on state transitions only — not every frame
            if (playerLayerActive != _wasPlayerLayerOn) {
                MinimapManager.OnPlayerLayerStateChanged(playerLayerActive);
                _wasPlayerLayerOn = playerLayerActive;
            }

            // -- Map data tick --
            // _snapMapUpdateRate is kept in sync by LiveConfigTick — using it here
            // avoids a BepInEx dictionary lookup every frame.
            int rate = MinimapManager.SnapMapUpdateRate;
            if (rate <= 0) {
                MinimapManager.TickMapUpdate();
            } else {
                _tickCounter++;
                if (_tickCounter >= rate) {
                    _tickCounter = 0;
                    // Re-enable camera for this tick so the RT renders fresh,
                    // then disable it — no point rendering identical pixels each
                    // skipped frame when the map data hasn't changed.
                    MinimapManager.SetMinimapCameraForTick(true);
                    MinimapManager.TickMapUpdate();
                    MinimapManager.SetMinimapCameraForTick(false);
                }
            }
        }
    }

}
