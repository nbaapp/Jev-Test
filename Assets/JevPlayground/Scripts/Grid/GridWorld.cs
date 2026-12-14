using System.Collections.Generic;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>One kind of tile: its state name, what it means (shown to Jev as the choice's criterion) and its color.</summary>
    [System.Serializable]
    public class TileType
    {
        public string name;
        [TextArea(1, 3)] public string description;
        public Color color;

        public TileType() { }

        public TileType(string name, Color color, string description)
        {
            this.name = name;
            this.color = color;
            this.description = description;
        }
    }

    /// <summary>
    /// A grid of tiles drawn as one point-filtered sprite, one world unit per tile. Each tile's state
    /// is a string naming one of <see cref="tileTypes"/>. Column 0 is the left edge and row 0 the top
    /// edge. This holds the tiles and what Jev last said about each one; GridBrain changes them.
    /// </summary>
    [RequireComponent(typeof(SpriteRenderer))]
    public class GridWorld : MonoBehaviour
    {
        public enum View { States, Confidence }

        /// <summary>The eight neighbors, named from the tile's point of view as seen on screen.</summary>
        public static readonly (string name, int dc, int dr)[] Neighborhood =
        {
            ("above_left", -1, -1), ("above", 0, -1), ("above_right", 1, -1),
            ("left", -1, 0), ("right", 1, 0),
            ("below_left", -1, 1), ("below", 0, 1), ("below_right", 1, 1),
        };

        public const string Outside = "edge of the world";

        [Header("Grid")]
        [Range(4, 64)] public int columns = 16;
        [Range(4, 64)] public int rows = 16;
        [Tooltip("If on, the grid wraps around (a torus), so edge tiles see the opposite edge as neighbors.")]
        public bool wrapEdges;

        [Header("Tile types")]
        [Tooltip("Every state a tile can be in. The first one is the blank ground used by Clear and Scatter.")]
        public List<TileType> tileTypes = new()
        {
            new TileType("Plains", new Color(0.55f, 0.68f, 0.35f), "Open grassland with nothing on it."),
            new TileType("Forest", new Color(0.13f, 0.4f, 0.2f), "Dense trees."),
            new TileType("Fire", new Color(0.98f, 0.45f, 0.1f), "Burning flames."),
            new TileType("Ash", new Color(0.33f, 0.31f, 0.3f), "Burnt, barren ground left after a fire."),
            new TileType("Water", new Color(0.2f, 0.45f, 0.85f), "A lake or river."),
            new TileType("Farm", new Color(0.88f, 0.78f, 0.32f), "Cultivated fields of crops."),
            new TileType("Town", new Color(0.72f, 0.42f, 0.32f), "Houses and buildings where people live."),
            new TileType("Person", new Color(0.97f, 0.93f, 0.85f), "A single person standing here."),
            new TileType("Monster", new Color(0.62f, 0.16f, 0.66f), "A dangerous monster standing here."),
        };

        [Header("Rendering")]
        public Material cellMaterial;
        [Tooltip("Texture pixels per tile; one of them is the grid line.")]
        [Range(4, 32)] public int pixelsPerCell = 12;
        public Color unknownColor = new(0.5f, 0.5f, 0.5f);
        public Color lineColor = new(0.1f, 0.11f, 0.14f);
        public Color errorColor = new(0.85f, 0.25f, 0.25f);
        public Color pendingColor = new(0.3f, 0.32f, 0.45f);
        public View view = View.States;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Count => Width * Height;
        public int Generation { get; set; }
        public int HoverIndex { get; set; } = -1;
        public string Ground => tileTypes.Count > 0 ? tileTypes[0].name : "Empty";

        string[] states;
        float[] lastConfidence; // confidence of Jev's last answer for this tile; NaN = never asked
        string[] lastAnswer;    // Jev's last probability distribution, formatted for the inspector
        bool[] error;           // the last request for this tile failed, so it kept its state
        bool[] pending;         // waiting on Jev this tick
        string[] lastState;     // the state JSON Jev saw for this tile, for the inspector

        SpriteRenderer sr;
        Texture2D tex;
        Color32[] pixels;
        bool dirty = true;
        int drawnHover = -1;

        void Awake()
        {
            sr = GetComponent<SpriteRenderer>();
            if (cellMaterial != null) sr.sharedMaterial = cellMaterial;
            Resize(columns, rows);
        }

        // ------------------------------------------------------------------
        // Tile types

        public TileType Type(string name) => tileTypes.Find(t => t.name == name);

        public Color ColorOf(string name) => Type(name)?.color ?? unknownColor;

        public void MarkDirty() => dirty = true;

        // ------------------------------------------------------------------
        // Tiles

        public void Resize(int newColumns, int newRows)
        {
            columns = Width = Mathf.Clamp(newColumns, 4, 64);
            rows = Height = Mathf.Clamp(newRows, 4, 64);
            states = new string[Count];
            lastConfidence = new float[Count];
            lastAnswer = new string[Count];
            error = new bool[Count];
            pending = new bool[Count];
            lastState = new string[Count];
            HoverIndex = -1;
            Clear();
            RebuildTexture();
        }

        public int Index(int c, int r) => r * Width + c;
        public int Column(int i) => i % Width;
        public int Row(int i) => i / Width;

        public string StateOf(int i) => states[i];
        public float LastConfidence(int i) => lastConfidence[i];
        public string LastAnswer(int i) => lastAnswer[i];
        public bool HadError(int i) => error[i];
        public string LastState(int i) => lastState[i];

        public string[] CopyCells() => (string[])states.Clone();

        public void Set(int i, string value)
        {
            if (states[i] == value) return;
            states[i] = value;
            dirty = true;
        }

        public void Clear() => Fill(_ => Ground);

        /// <summary>Ground everywhere, with each tile replaced by a random other type with probability <paramref name="density"/>.</summary>
        public void Scatter(float density)
        {
            Fill(_ => tileTypes.Count > 1 && Random.value < density
                ? tileTypes[Random.Range(1, tileTypes.Count)].name
                : Ground);
        }

        public void Fill(System.Func<int, string> rule)
        {
            for (int i = 0; i < Count; i++)
            {
                states[i] = rule(i);
                lastConfidence[i] = float.NaN;
                lastAnswer[i] = null;
                error[i] = false;
                lastState[i] = null;
            }
            Generation = 0;
            dirty = true;
        }

        /// <summary>Neighbor index in a direction, or -1 if it's off the grid (only possible without wrapping).</summary>
        public int Neighbor(int i, int dc, int dr)
        {
            int c = Column(i) + dc, r = Row(i) + dr;
            if (wrapEdges)
            {
                c = (c + Width) % Width;
                r = (r + Height) % Height;
            }
            else if (c < 0 || c >= Width || r < 0 || r >= Height) return -1;
            return Index(c, r);
        }

        /// <summary>How many of the eight neighbors are in each state, most common first, then by name.</summary>
        public List<KeyValuePair<string, int>> NeighborCounts(string[] cells, int i)
        {
            var counts = new Dictionary<string, int>();
            foreach (var (_, dc, dr) in Neighborhood)
            {
                int j = Neighbor(i, dc, dr);
                string s = j < 0 ? Outside : cells[j];
                counts[s] = counts.TryGetValue(s, out int n) ? n + 1 : 1;
            }
            var list = new List<KeyValuePair<string, int>>(counts);
            list.Sort((a, b) => a.Value != b.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
            return list;
        }

        /// <summary>How many tiles are in each state.</summary>
        public Dictionary<string, int> StateCounts()
        {
            var counts = new Dictionary<string, int>();
            foreach (var s in states) counts[s] = counts.TryGetValue(s, out int n) ? n + 1 : 1;
            return counts;
        }

        public void MarkPending(int i, bool value) { pending[i] = value; dirty = true; }
        public void SetLastState(int i, string json) => lastState[i] = json;

        /// <summary>Applies a finished tick. Returns how many tiles changed.</summary>
        public int ApplyGeneration(string[] next, float[] confidence, string[] answers, bool[] failed)
        {
            int changed = 0;
            for (int i = 0; i < Count; i++)
            {
                if (states[i] != next[i]) changed++;
                states[i] = next[i];
                pending[i] = false;
                lastConfidence[i] = confidence[i];
                if (!failed[i]) lastAnswer[i] = answers[i];
                error[i] = failed[i];
            }
            Generation++;
            dirty = true;
            return changed;
        }

        // ------------------------------------------------------------------
        // Screen <-> tile

        public Vector2 WorldSize => new(Width, Height);
        public Vector3 WorldCenter => transform.position + new Vector3(Width * 0.5f, Height * 0.5f, 0f);

        /// <summary>Tile under a world point, or -1.</summary>
        public int CellAt(Vector3 world)
        {
            Vector3 local = world - transform.position;
            int c = Mathf.FloorToInt(local.x);
            int rFromBottom = Mathf.FloorToInt(local.y);
            if (c < 0 || c >= Width || rFromBottom < 0 || rFromBottom >= Height) return -1;
            return Index(c, Height - 1 - rFromBottom);
        }

        // ------------------------------------------------------------------
        // Drawing

        void LateUpdate()
        {
            if (view != lastView) { lastView = view; dirty = true; }
            if (HoverIndex != drawnHover) dirty = true;
            if (dirty) Redraw();
        }
        View lastView;

        void RebuildTexture()
        {
            int p = pixelsPerCell;
            int w = Width * p + 1, h = Height * p + 1;
            if (tex != null) Destroy(tex);
            tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                name = "GridCells",
            };
            pixels = new Color32[w * h];
            if (sr == null) sr = GetComponent<SpriteRenderer>();
            sr.sprite = Sprite.Create(tex, new Rect(0, 0, w, h), Vector2.zero, p, 0, SpriteMeshType.FullRect);
            // Bottom-left corner sits so the grid is centered on the origin.
            transform.position = new Vector3(-Width * 0.5f, -Height * 0.5f, 0f);
            dirty = true;
        }

        Color CellColor(int i)
        {
            Color c = ColorOf(states[i]);
            if (pending[i]) c = Color.Lerp(c, pendingColor, 0.55f);
            else if (view == View.Confidence)
                c = float.IsNaN(lastConfidence[i]) ? Color.Lerp(lineColor, Color.black, 0.3f) : Color.Lerp(Color.black, c, 0.15f + 0.85f * lastConfidence[i]);

            if (error[i] && !pending[i]) c = Color.Lerp(c, errorColor, 0.6f);
            if (i == HoverIndex) c = Color.Lerp(c, Color.white, 0.3f);
            return c;
        }

        void Redraw()
        {
            dirty = false;
            drawnHover = HoverIndex;
            int p = pixelsPerCell;
            int w = tex.width, h = tex.height;

            var cellColors = new Color32[Count];
            for (int i = 0; i < Count; i++) cellColors[i] = CellColor(i);
            Color32 line = lineColor;

            for (int y = 0; y < h; y++)
            {
                int rFromBottom = Mathf.Min(y / p, Height - 1);
                int rowStart = Index(0, Height - 1 - rFromBottom);
                bool yLine = y % p == 0;
                for (int x = 0; x < w; x++)
                {
                    if (yLine || x % p == 0) { pixels[y * w + x] = line; continue; }
                    pixels[y * w + x] = cellColors[rowStart + Mathf.Min(x / p, Width - 1)];
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false);
        }
    }
}
