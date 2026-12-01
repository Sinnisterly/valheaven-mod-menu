using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using Image = UnityEngine.UI.Image;
using RawImage = UnityEngine.UI.RawImage;

namespace ValheimAdminMenu
{
    /// <summary>
    /// Movable map panel with ESP dots. North is up, like the game's minimap. Only reads the game: the map is drawn
    /// with our own copy of the minimap material, so fog and pins are never changed.
    /// </summary>
    internal sealed class Radar
    {
        internal const float MinRange = 20f, MaxRange = 500f, DefaultRange = 100f;
        internal const float MinSize = 160f, MaxSize = 520f, DefaultSize = 260f;
        internal const float DefaultX = 12f, DefaultY = 8f;
        private const float Inset = 5f, EdgeMargin = 5f, DotSize = 9f, BossDotSize = 15f;
        // Above the menu's full-screen input shield (32760) so the panel can be dragged; low otherwise.
        private const int MenuOrder = 32761, GameOrder = 1;
        private static readonly FieldInfo Generated = AccessTools.Field(typeof(Minimap), "m_hasGenerated");

        private readonly Plugin app;
        private readonly List<Image> dots = new List<Image>();
        private GameObject root;
        private Canvas canvas;
        private UnityEngine.UI.GraphicRaycaster raycaster;
        private RectTransform panel, dotLayer, arrow;
        private RawImage map;
        private Image arrowImage;
        private Material material;
        private Minimap materialSource;
        private Texture2D dotTexture, clearFog;
        private Sprite dotSprite;

        internal Radar(Plugin app) { this.app = app; }

        /// <summary>How far the shared ESP scan must reach to fill the square panel, corners included. 0 when off.</summary>
        internal float ScanRadius => app.Settings.Data.radar ? app.Settings.Data.radarRange * 1.4143f : 0f;

        /// <summary>The part of the map texture (0 to 1) the panel shows. Same math as Minimap.WorldToMapPoint.</summary>
        internal static Rect MapWindow(Vector3 center, float range, float worldSize)
        {
            float size = 2f * range / worldSize;
            return new Rect(center.x / worldSize + .5f - size / 2f, center.z / worldSize + .5f - size / 2f, size, size);
        }

        /// <summary>Dot position from the panel's center. Must use the same range and width as MapWindow.</summary>
        internal static Vector2 DotPosition(Vector3 offset, float range, float half) => new Vector2(offset.x * half / range, offset.z * half / range);

        internal void Tick()
        {
            var d = app.Settings.Data;
            var player = Player.m_localPlayer;
            if (!d.radar || !player || player.IsDead() || player.IsTeleporting() || Minimap.IsOpen() || app.Phase.HideHud || app.Phase.PhotoMode)
            {
                Hide();
                return;
            }
            try
            {
                if (!root) Build();
                if (!root.activeSelf) root.SetActive(true);
                if (raycaster.enabled != app.Open) raycaster.enabled = app.Open;
                int order = app.Open ? MenuOrder : GameOrder;
                if (canvas.sortingOrder != order) canvas.sortingOrder = order;
                panel.sizeDelta = Vector2.one * d.radarSize;
                Place();
                Vector3 center = player.transform.position;
                DrawMap(center);
                DrawArrow();
                DrawDots(center);
            }
            catch (Exception ex)
            {
                // Leave the rest of the menu running. Turning the radar back on tries again.
                d.radar = false;
                Hide();
                AppLog.Error("Radar", "Radar turned off after an error", ex);
                app.Report(L.T("radar.failed"));
            }
        }

        internal void Zoom(float factor)
        {
            var d = app.Settings.Data;
            d.radarRange = Mathf.Clamp(d.radarRange * factor, MinRange, MaxRange);
        }

        internal void ResetPosition()
        {
            app.Settings.Data.radarX = DefaultX;
            app.Settings.Data.radarY = DefaultY;
        }

        internal void Drag(Vector2 delta)
        {
            if (!app.Open || !canvas) return;
            float scale = canvas.scaleFactor > 0f ? canvas.scaleFactor : 1f;
            var d = app.Settings.Data;
            d.radarX -= delta.x / scale;
            d.radarY += delta.y / scale;
            Place();
        }

        private void Hide() { if (root && root.activeSelf) root.SetActive(false); }

        /// <summary>Scene change: the next world has its own minimap and textures.</summary>
        internal void Clear()
        {
            Hide();
            ReleaseMaterial();
        }

        internal void Dispose()
        {
            ReleaseMaterial();
            if (root) UnityEngine.Object.Destroy(root);
            if (dotSprite) UnityEngine.Object.Destroy(dotSprite);
            if (dotTexture) UnityEngine.Object.Destroy(dotTexture);
            if (clearFog) UnityEngine.Object.Destroy(clearFog);
            root = null;
            dots.Clear();
        }

        private void ReleaseMaterial()
        {
            if (map) { map.material = null; map.texture = null; map.enabled = false; }
            if (material) UnityEngine.Object.Destroy(material);
            material = null;
            materialSource = null;
        }

        // Position is the distance from the bottom right corner, kept on screen after drags and resolution changes.
        private void Place()
        {
            var d = app.Settings.Data;
            var screen = ((RectTransform)root.transform).rect.size;
            if (screen.x > d.radarSize && screen.y > d.radarSize)
            {
                d.radarX = Mathf.Clamp(d.radarX, 0f, screen.x - d.radarSize);
                d.radarY = Mathf.Clamp(d.radarY, 0f, screen.y - d.radarSize);
            }
            panel.anchoredPosition = new Vector2(-d.radarX, d.radarY);
        }

        private void DrawMap(Vector3 center)
        {
            var d = app.Settings.Data;
            bool shown = d.radarMap && PrepareMaterial(Minimap.instance);
            if (shown)
            {
                var game = materialSource;
                var window = MapWindow(center, d.radarRange, game.m_textureSize * game.m_pixelSize);
                // Picks up the game's textures and shared-map fade; the values below are then ours.
                material.CopyPropertiesFromMaterial(game.m_mapImageSmall.material);
                material.SetFloat("_zoom", window.width);
                material.SetFloat("_pixelSize", 200f / window.width);
                material.SetVector("_mapCenter", center);
                if (d.radarUnexplored) material.SetTexture("_FogTex", ClearFog());
                map.texture = game.m_mapImageSmall.texture;
                map.uvRect = window;
            }
            if (map.enabled != shown) map.enabled = shown;
        }

        private bool PrepareMaterial(Minimap game)
        {
            string missing = !game ? "no minimap"
                : !game.m_mapImageSmall || !game.m_mapImageSmall.material ? "no minimap image"
                : !game.m_mapTexture || game.m_textureSize <= 0 || game.m_pixelSize <= 0f ? "no map texture"
                : Generated != null && !(bool)Generated.GetValue(game) ? "map not generated yet"
                : null;
            if (missing != null)
            {
                if (AppLog.Once("radar.map." + missing)) AppLog.Info("Radar", "Showing dots without a map: " + missing);
                return false;
            }
            if (material && materialSource == game) return true;
            ReleaseMaterial();
            material = new Material(game.m_mapImageSmall.material);
            materialSource = game;
            map.material = material;
            AppLog.Info("Radar", "Map ready: " + game.m_textureSize + " px, " + game.m_pixelSize + " m per px, shader " + material.shader.name
                + (material.HasProperty("_FogTex") ? "" : " (no fog texture)"));
            return true;
        }

        private void DrawArrow()
        {
            var camera = Utils.GetMainCamera();
            if (camera) arrow.localRotation = Quaternion.Euler(0f, 0f, -camera.transform.eulerAngles.y);
            if (arrowImage.sprite != dotSprite || !Minimap.instance || !Minimap.instance.m_smallMarker) return;
            // Use the game's own player arrow once it exists; a plain dot until then.
            var marker = Minimap.instance.m_smallMarker.GetComponentInChildren<Image>(true);
            if (marker && marker.sprite) arrowImage.sprite = marker.sprite;
        }

        private void DrawDots(Vector3 center)
        {
            var d = app.Settings.Data;
            var overlay = app.Overlay;
            float half = d.radarSize / 2f - Inset;
            float edge = half - EdgeMargin;
            int used = 0;
            foreach (var entry in overlay.Entries)
            {
                if (!entry.Object || !overlay.OnRadar(entry)) continue;
                var pos = DotPosition(entry.Object.transform.position - center, d.radarRange, half);
                if (Mathf.Abs(pos.x) > edge || Mathf.Abs(pos.y) > edge) continue;
                var dot = DotAt(used++);
                dot.rectTransform.anchoredPosition = pos;
                dot.rectTransform.sizeDelta = Vector2.one * (entry.Boss ? BossDotSize : DotSize);
                dot.color = d.colors[(int)entry.Category];
                if (!dot.gameObject.activeSelf) dot.gameObject.SetActive(true);
            }
            for (int i = used; i < dots.Count; i++)
                if (dots[i].gameObject.activeSelf) dots[i].gameObject.SetActive(false);
        }

        private Image DotAt(int index)
        {
            while (dots.Count <= index)
            {
                var dot = NewImage("Dot", dotLayer, Color.white);
                dot.sprite = dotSprite;
                var outline = dot.gameObject.AddComponent<UnityEngine.UI.Outline>();
                outline.effectColor = new Color(0f, 0f, 0f, .8f);
                outline.effectDistance = new Vector2(1f, -1f);
                dots.Add(dot);
            }
            return dots[index];
        }

        private void Build()
        {
            dots.Clear();
            if (!dotSprite) dotSprite = MakeDot();
            root = new GameObject("ValheavenRadar", typeof(RectTransform), typeof(Canvas), typeof(UnityEngine.UI.CanvasScaler), typeof(UnityEngine.UI.GraphicRaycaster));
            UnityEngine.Object.DontDestroyOnLoad(root);
            canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = GameOrder;
            var scaler = root.GetComponent<UnityEngine.UI.CanvasScaler>();
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 1f;
            raycaster = root.GetComponent<UnityEngine.UI.GraphicRaycaster>();
            raycaster.enabled = false;

            var frame = NewImage("Panel", root.transform, new Color(.55f, .46f, .3f, .9f));
            frame.raycastTarget = true;
            frame.gameObject.AddComponent<RadarDrag>().Radar = this;
            panel = frame.rectTransform;
            panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(1f, 0f);

            var back = NewImage("Back", panel, new Color(.06f, .06f, .055f, .9f)).rectTransform;
            Fill(back, Inset);
            map = new GameObject("Map", typeof(RectTransform)).AddComponent<RawImage>();
            map.transform.SetParent(back, false);
            map.raycastTarget = false;
            map.enabled = false;
            Fill(map.rectTransform, 0f);
            dotLayer = (RectTransform)new GameObject("Dots", typeof(RectTransform)).transform;
            dotLayer.SetParent(back, false);
            Fill(dotLayer, 0f);
            arrowImage = NewImage("You", back, Color.white);
            arrowImage.sprite = dotSprite;
            arrowImage.preserveAspect = true;
            arrow = arrowImage.rectTransform;
            arrow.sizeDelta = new Vector2(20f, 20f);
            // A rebuilt panel needs the material set on its new map image.
            ReleaseMaterial();
        }

        private static Image NewImage(string name, Transform parent, Color color)
        {
            var image = new GameObject(name, typeof(RectTransform)).AddComponent<Image>();
            image.transform.SetParent(parent, false);
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        private static void Fill(RectTransform rect, float inset)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.one * inset;
            rect.offsetMax = Vector2.one * -inset;
        }

        private Sprite MakeDot()
        {
            const int size = 32;
            dotTexture = new Texture2D(size, size, TextureFormat.RGBA32, false) { name = "ValheavenRadarDot", wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float fromCenter = Vector2.Distance(new Vector2(x + .5f, y + .5f), Vector2.one * (size / 2f));
                    pixels[y * size + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(size / 2f - fromCenter));
                }
            dotTexture.SetPixels(pixels);
            dotTexture.Apply();
            return Sprite.Create(dotTexture, new Rect(0, 0, size, size), Vector2.one * .5f);
        }

        // The game stores unexplored areas as 1 in the fog texture (red for you, green for shared maps), so black is clear.
        private Texture2D ClearFog()
        {
            if (clearFog) return clearFog;
            clearFog = new Texture2D(1, 1, TextureFormat.RGBA32, false, true) { name = "ValheavenRadarNoFog", wrapMode = TextureWrapMode.Clamp };
            clearFog.SetPixel(0, 0, Color.black);
            clearFog.Apply();
            return clearFog;
        }
    }

    public sealed class RadarDrag : MonoBehaviour, IBeginDragHandler, IDragHandler
    {
        internal Radar Radar;
        public void OnBeginDrag(PointerEventData e) { }
        public void OnDrag(PointerEventData e) { Radar?.Drag(e.delta); }
    }
}
