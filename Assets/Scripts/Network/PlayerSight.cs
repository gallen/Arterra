using System;
using System.Collections.Generic;
using Arterra.Configuration;
using Arterra.Core.Storage;
using Arterra.Data.Entity;
using Arterra.Data.Entity.Behavior;
using Arterra.Engine.Rendering;
using Arterra.Engine.Terrain;
using Arterra.GamePlay;
using Newtonsoft.Json;
using Unity.Mathematics;
using UnityEngine;

namespace Arterra.Core.Network {
    // One main-thread snapshot. Do not retain scene objects or map references between calls.
    internal sealed class PlayerSight {
        // The game's save serializer otherwise emits CLR type names for object-typed results.
        private static readonly JsonSerializerSettings Wire = new() { TypeNameHandling = TypeNameHandling.None };
#if UNITY_EDITOR
        private static double nextEmptyReport;
        private readonly Dictionary<string, int> reasons = new();
        private void Count(string reason) => reasons[reason] = reasons.TryGetValue(reason, out int n) ? n + 1 : 1;

        private void ReportEmpty(string gate) {
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < nextEmptyReport) return;
            nextEmptyReport = now + 5;
            Debug.Log("[MCP] Empty observation: " + (gate ?? string.Join(", ", reasons)));
        }
#endif
        private readonly Camera camera;
        private readonly float3 eye;
        private readonly Guid owner;
        internal const int EntityRange = 48;
        private const int MeshBudget = 96;
        private readonly HashSet<Renderer> unsupported = new();
        private readonly Dictionary<Renderer, (Vector3[] vertices, int[] indices)> geometry = new();
        private readonly float iso = Config.CURRENT.Quality.Terrain.value.IsoLevel * 255.9f;

        private PlayerSight(Camera camera, float3 eye, Guid owner) {
            this.camera = camera;
            this.eye = eye;
            this.owner = owner;
        }

        internal static string ReadInventory(BehaviorEntity.Animal player) {
            if (!player.Is(out PlayerInventoriesBehavior inventory)) return null;
            var registry = Config.CURRENT.Generation.Items;
            return InventorySnapshot(inventory, index => registry.Contains(index) ? registry.Retrieve(index).Name : null);
        }

        internal static string InventorySnapshot(PlayerInventoriesBehavior inventory, Func<int, string> nameOf) {
            static bool Valid(Data.Item.Inventory bag) =>
                bag?.Info != null && bag.Info.Length == bag.Capacity && bag.Capacity <= 256;
            int selected_index = inventory.SelectedIndex;
            if (!Valid(inventory.Primary) || !Valid(inventory.Secondary)
                || (uint)selected_index >= inventory.Primary.Capacity) return null;

            object[] Slots(Data.Item.Inventory bag) {
                var slots = new object[bag.Capacity];
                for (int i = 0; i < slots.Length; i++) {
                    var item = bag.Info[i];
                    if (item == null) continue;
                    string name = nameOf(item.Index);
                    int amount_raw = item.AmountRaw, unit_size = item.UnitSize;
                    if (string.IsNullOrEmpty(name) || name.Length > 128 || amount_raw < 0 || unit_size <= 0) return null;
                    slots[i] = new { name, amount = (double)amount_raw / unit_size, amount_raw, unit_size };
                }
                return slots;
            }

            var hotbar = Slots(inventory.Primary);
            var backpack = Slots(inventory.Secondary);
            if (hotbar == null || backpack == null) return null;
            string json = JsonConvert.SerializeObject(new { selected_index, hotbar, backpack }, Wire);
            return System.Text.Encoding.UTF8.GetByteCount(json) <= 512 * 1024 ? json : null;
        }

        internal static string Read(BehaviorEntity.Animal player, float3? target) {
            float3 position = player.position, eye = player.head, forward = player.Forward;
            if (!math.all(math.isfinite(position) & math.isfinite(eye) & math.isfinite(forward))) return null;
            var camera = Camera.main;
            var sight = new PlayerSight(camera, eye, player.info.rtEntityId);
            string gate = sight.ViewGate(forward, target.HasValue, out bool limited);
            if (target.HasValue) {
                object hit = gate == null ? sight.Inspect(target.Value) : null;
                return JsonConvert.SerializeObject(new { surface = hit }, Wire);
            }

            var surfaces = new List<object>(25);
            var visible = new VisibleAnimals();
            int entityRange = 0;
            if (gate == null) {
                // Mild dizziness allows only entity hits; the terrain fan and inspect retain their original gate.
                if (!limited) foreach (float y in new[] { .5f, .25f, .05f, .7f, .9f }) {
                    for (int x = 0; x < 5; x++) {
                        float3 direction = camera.ViewportPointToRay(new Vector3(.1f + .2f * x, y)).direction;
                        object surface = sight.Cast(direction, null);
                        if (surface != null) surfaces.Add(surface);
                    }
                }
                float reach = FoliageReach();
                if (reach <= 6f) {
                    entityRange = sight.EffectiveRange(limited, (int)math.ceil(reach));
                    if (entityRange > 0) sight.FindAnimals(entityRange, visible, reach);
                    else gate = "mesh not ready";
                } else gate = "unsupported foliage";
            }
#if UNITY_EDITOR
            if (surfaces.Count == 0 && visible.Items.Count == 0) sight.ReportEmpty(gate);
#endif
            return JsonConvert.SerializeObject(new {
                position = Triple(position), eye = Triple(eye), forward = Triple(forward), surfaces, entities = visible.Items,
                perception = new { status = Status(gate, entityRange), entity_range = entityRange, truncated = visible.Truncated }
            }, Wire);
        }

        internal static string Status(string gate, int range) => gate switch {
            null when range == 0 => "unavailable",
            null => range == EntityRange ? "normal" : "limited",
            "outside daylight window" => "night",
            "visual effect" => "visual_effect",
            "eye mismatch" or "direction mismatch" => "camera_mismatch",
            "mesh not ready" => "terrain_not_ready",
            _ => "unavailable"
        };

        private int EffectiveRange(bool limited, int overhang) {
            float far = CPUMapManager.WSToGSScale(Vector3.forward * camera.farClipPlane).z;
            int range = (int)math.floor(math.min(far, limited ? TerrainSight.Range : EntityRange));
            int3 center = (int3)math.floor(eye);
            bool Ready(int radius) {
                // Cover every ray including sampled corners and a guard cell for transition faces.
                int3 lo = CPUMapManager.GSToCS(center - (radius + overhang + 2));
                int3 hi = CPUMapManager.GSToCS(center + (radius + overhang + 2));
                return Covered(lo, hi, LiveChunk);
            }
            if (range <= 0 || !(Config.CURRENT.Quality.Terrain.value.transitionWidth is >= 0 and <= 1)) return 0;
            if (Ready(range)) return range;
            return range > TerrainSight.Range && Ready((int)TerrainSight.Range) ? (int)TerrainSight.Range : 0;
        }

        // A minimum status of Finished also describes an empty octree region. Require positive
        // coverage from the local renderer for every coordinate, even in the near fallback.
        private static uint? LiveChunk(int3 coordinate) {
            if (!CPUMapManager.TryGetChunkInfo(coordinate, out var map) || !map.HasMap || math.any(map.CCoord != coordinate)
                || !CPUMapManager.MapChanges.PendingChanges.TryGetValue(coordinate, out var changes)
                || changes.HasPendingMapChanges) return null;
            foreach (var sub in map.Generation.Subscribers) {
                if (sub.Driver == ChunkGenerationDriver.Local && sub.Owner is TerrainChunk.RealChunk chunk
                    && chunk.MatchesLiveMap(coordinate, map)) return OctreeTerrain.octree.GetNeighborDepths(chunk.index);
            }
            return null;
        }

        internal static bool Covered(int3 lo, int3 hi, Func<int3, uint?> rendered) {
            if (math.any(hi < lo) || math.any(hi - lo > 4)) return false;
            for (int x = lo.x; x <= hi.x; x++)
            for (int y = lo.y; y <= hi.y; y++)
            for (int z = lo.z; z <= hi.z; z++) {
                var coord = new int3(x, y, z);
                uint? seams = rendered(coord);
                if (!seams.HasValue) return false;
                // Only outward seams beyond the guard cells are harmless.
                for (int axis = 0; axis < 3; axis++) {
                    uint face = seams.Value >> (8 * axis);
                    if ((face & 0x7f) != 0 && coord[axis] != ((face & 0x80) != 0 ? hi[axis] : lo[axis])) return false;
                }
            }
            return true;
        }

        // Dizziness only blends history at the same UV. At .65 the current frame still contributes >60%.
        internal static bool Mild(float strength) => strength >= 0 && strength <= .65f;

        private string ViewGate(float3 forward, bool inspecting, out bool limited) {
            limited = DizzinessPass.IsActive();
            if (!camera || camera.orthographic || !camera.isActiveAndEnabled || !PlayerHandler.Camera
                || !camera.transform.IsChildOf(PlayerHandler.Camera)) return "camera unavailable";
            if (!math.all(math.abs(eye) < 1000000f)) return "coordinate range";
            string mismatch = PoseMismatch(eye, forward, CPUMapManager.WSToGS(camera.transform.position), camera.transform.forward);
            if (mismatch != null) return mismatch;
            if (BlindnessPass.IsActive() || NauseaPass.IsActive()
                || (limited && (inspecting || !Mild(DizzinessPass.SightStrength)))) return "visual effect";
            // Daytime is not a local light test: the cave light map is GPU-only.
            float day = WorldDataHandler.GetDayProgress(WorldDataHandler.CurrentTime.TimeOfDay);
            if (!(day >= .05f && day <= .45f)) return "outside daylight window";
            int3 center = (int3)math.floor(eye);
            var status = OctreeTerrain.GetRegionMinimalStatus(center - 14, center + 14);
            return status.UpdateMesh == TerrainChunk.Status.State.Finished ? null : "mesh not ready";
        }

        internal static string PoseMismatch(float3 eye, float3 forward, float3 cameraEye, float3 cameraForward) {
            if (!(math.distance(cameraEye, eye) <= .025f)) return "eye mismatch";
            if (!(math.dot(forward, cameraForward) >= .9999f)) return "direction mismatch";
            return null;
        }

        private object Inspect(float3 point) {
            float3 delta = point - eye;
            float distance = math.length(delta);
            if (!(distance > 0 && distance <= TerrainSight.Range + TerrainSight.Tolerance) || !InView(point)) return null;
            return Cast(delta / distance, point);
        }

        private bool InView(float3 point) {
            Vector3 screen = camera.WorldToViewportPoint(CPUMapManager.GSToWS(point));
            return OnScreen(screen, camera.nearClipPlane, camera.farClipPlane);
        }

        internal static bool OnScreen(Vector3 screen, float near, float far) {
            return screen.x > 0 && screen.x < 1 && screen.y > 0 && screen.y < 1
                && screen.z > near && screen.z < far;
        }

        private object Cast(float3 direction, float3? target) {
            if (!math.all(math.isfinite(direction)) || math.abs(math.lengthsq(direction) - 1) > .001f) return Miss("invalid ray");
            var result = TerrainSight.Trace(eye, direction, TerrainSight.Range, iso, CPUMapManager.SampleMap, Classify,
                out float distance, out float slope, out int material, out var reason);
            if (distance > 0 && Occluded(direction, distance)) return Miss("entity occlusion or uncertainty");
            if (result != TerrainSight.Result.Surface) return Miss(reason);
            float3 hit = eye + direction * distance;
            if (!InView(hit) || (target.HasValue && !TerrainSight.Matches(hit, target.Value))) return Miss("outside view");
            string name = material < 0 ? null : Config.CURRENT.Generation.Materials.value.MaterialDictionary.RetrieveName(material);
            return new { position = Triple(hit), distance, slope, material = Label(name) };
        }

        private object Miss(string reason) {
#if UNITY_EDITOR
            Count(reason);
#endif
            return null;
        }

        private static TerrainSight.Geometry Classify(int index) {
            var materials = Config.CURRENT.Generation.Materials.value.MaterialDictionary;
            if (index >= materials.Reg.Count) return TerrainSight.Geometry.Unsupported;
            var material = materials.Retrieve(index);
            var terrain = material.terrainData;
            // Resolve local name references just like GenerationPreset.MaterialHandle.
            var models = Config.CURRENT.Generation.Models;
            string model = material.RetrieveKey((int)terrain.ModelIndex);
            int modelIndex = model != null && models.Contains(model) ? models.RetrieveIndex(model) : (int)terrain.ModelIndex;
            if (modelIndex == 1) return TerrainSight.Geometry.Unsupported; // Flipped terrain swaps solid/liquid rendering.
            if (modelIndex > 1) return TerrainSight.Geometry.CustomModel;
            var geo = terrain.GeoShaderIndex;
            if (!geo.HasGeoShader) return TerrainSight.Geometry.Terrain;
            // Ground shells coat terrain. Foliage quads and procedural meshes have no CPU triangles.
            var shaders = Config.CURRENT.Quality.GeoShaders.value.Categories;
            string shader = material.RetrieveKey((int)geo.MajorIndex);
            return shader != null && shaders.Contains(shader) && shaders.Retrieve(shader) is ProceduralShellTexturer
                ? TerrainSight.Geometry.Terrain : TerrainSight.Geometry.Decorated;
        }

        private static float[] Triple(float3 v) => new[] { v.x, v.y, v.z };
        private static string Label(string name) => string.IsNullOrWhiteSpace(name) || name.Length > 64 ? null : name;

        // Bounds are broad phase only. An oversized collider can extend through an intact wall.
        private bool Occluded(float3 direction, float limit) {
            var ray = new Ray(CPUMapManager.GSToWS(eye), direction);
            float worldLimit = math.distance(ray.origin, CPUMapManager.GSToWS(eye + direction * limit));
            float nearest = worldLimit;
            bool uncertain = false;
            EntityManager.ESTree.QueryRay(new Ray(eye, direction), limit, candidate => {
                if (uncertain || candidate == null || candidate.info.rtEntityId == owner || !candidate.active) return;
                if (candidate is not BehaviorEntity.Animal animal) { uncertain = true; return; }
                if (!animal.VisualActive) return;
                foreach (var renderer in animal.controller.gameObject.GetComponentsInChildren<Renderer>()) {
                    if (!renderer.enabled || !renderer.isVisible || renderer.forceRenderingOff
                        || renderer.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly
                        || (camera.cullingMask & (1 << renderer.gameObject.layer)) == 0
                        || !renderer.bounds.IntersectRay(ray, out float near) || near >= worldLimit) continue;
                    if (!Geometry(renderer, out var data)) { uncertain = true; return; }
                    nearest = math.min(nearest, MeshDistance(data.vertices, data.indices, renderer.worldToLocalMatrix, ray));
                }
            });
            return uncertain || nearest < worldLimit;
        }

        private bool Geometry(Renderer renderer, out (Vector3[] vertices, int[] indices) data) {
            if (geometry.TryGetValue(renderer, out data)) return true;
            if (geometry.Count + unsupported.Count >= MeshBudget || unsupported.Contains(renderer)) return false;
            if (!ReadMesh(renderer, out data)) { unsupported.Add(renderer); return false; }
            geometry.Add(renderer, data);
            return true;
        }

        // rtEntityId survives saves. Only expose a process-local pseudonym, never the shared key.
        private static readonly System.Security.Cryptography.HMACSHA256 Names = new();
        internal static string RuntimeId(Guid id) => Convert.ToBase64String(Names.ComputeHash(id.ToByteArray()));

        internal sealed class VisibleAnimals {
            internal readonly List<object> Items = new();
            private readonly HashSet<Guid> seen = new();
            internal bool Truncated { get; private set; }
            internal bool Contains(Guid id) => seen.Contains(id);

            internal void Add(Guid animal, string name, float3 point, float distance) {
                if (animal == Guid.Empty || name == null || !seen.Add(animal)) return;
                if (Items.Count == 32) { Truncated = true; return; }
                Items.Add(new { id = RuntimeId(animal), name, position = Triple(point), distance });
            }
        }

        // FoliageQuads.compute emits quads at a triangle centroid, at most one cell
        // diagonal from its source corner. Include half-diagonal, normal extrusion and wind.
        private static float FoliageReach() {
            float reach = 0;
            foreach (var shader in Config.CURRENT.Quality.GeoShaders.value.Categories.Reg) {
                // shortcut: guard nearby MiniMesh plants in the same corridor; oversized
                // custom variants need per-mesh bounds if wider coverage is required.
                if (shader is ProceduralMiniMesh plants && plants.settings.Reg.Count > 0)
                    reach = math.max(reach, 4f);
                if (shader is not ProceduralInsetQuads quads || quads.settings.Reg.Count == 0) continue;
                var mat = quads.GetMaterial();
                if (!mat || !mat.HasProperty("_WindAmplitude") || quads.detailLevels.value.Count == 0)
                    return float.PositiveInfinity;
                float wind = math.abs(CPUMapManager.WSToGSScale(Vector3.up * mat.GetFloat("_WindAmplitude")).y);
                float scale = 0;
                foreach (var level in quads.detailLevels.value) scale = math.max(scale, math.abs(level.sizeInflate));
                foreach (var variant in quads.settings.Reg) {
                    var info = variant.info;
                    reach = math.max(reach, 1.75f + wind + math.abs(info.Inflation) + .708f * scale * math.abs(info.QuadSize));
                }
            }
            return reach;
        }

        private static bool FoliageSource(int index) {
            var materials = Config.CURRENT.Generation.Materials.value.MaterialDictionary;
            if ((uint)index >= materials.Reg.Count) return true;
            var material = materials.Retrieve(index);
            var geo = material.terrainData.GeoShaderIndex;
            if (!geo.HasGeoShader) return false;
            string key = material.RetrieveKey((int)geo.MajorIndex);
            var shaders = Config.CURRENT.Quality.GeoShaders.value.Categories;
            return key == null || !shaders.Contains(key) || shaders.Retrieve(key) is ProceduralInsetQuads or ProceduralMiniMesh;
        }

        // Cache 4³ tiles only along otherwise proven sight lines. No GPU alpha or wind
        // readback: if a source could reach the segment, do not identify the animal.
        internal sealed class Overhang {
            private readonly Dictionary<int3, List<int3>> tiles = new();
            private readonly Dictionary<int, bool> sources = new();

            internal bool Clear(float3 eye, float3 hit, float reach, float iso, Func<int3, MapData> sample, Func<int, bool> source) {
                if (reach == 0) return true;
                float3 delta = hit - eye;
                float sq = math.lengthsq(delta);
                float Separation(float3 p) {
                    float3 v = p - eye;
                    return math.lengthsq(v - delta * math.saturate(math.dot(v, delta) / sq));
                }
                int3 lo = (int3)math.floor((math.min(eye, hit) - reach) / 4);
                int3 hi = (int3)math.floor((math.max(eye, hit) + reach) / 4);
                for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                for (int z = lo.z; z <= hi.z; z++) {
                    int3 start = new int3(x, y, z) * 4;
                    if (Separation((float3)start + 1.5f) > (reach + 2.6f) * (reach + 2.6f)) continue;
                    if (!tiles.TryGetValue(start, out var points)) {
                        if (tiles.Count >= 1024) return false;
                        for (int i = 0; i < 64; i++) {
                            int3 p = start + new int3(i & 3, (i >> 2) & 3, i >> 4);
                            var cell = sample(p);
                            if (!cell.IsNull) {
                                if (cell.viscosity < iso) continue;
                                if (!sources.TryGetValue(cell.material, out bool foliage))
                                    sources[cell.material] = foliage = source(cell.material);
                                if (!foliage) continue;
                            }
                            (points ??= new()).Add(p);
                        }
                        tiles.Add(start, points);
                    }
                    if (points != null) foreach (var p in points) if (Separation(p) <= reach * reach) return false;
                }
                return true;
            }
        }

        private void FindAnimals(int range, VisibleAnimals visible, float reach) {
            var overhang = new Overhang();
            var planes = GeometryUtility.CalculateFrustumPlanes(camera);
            var origin = (Vector3)CPUMapManager.GSToWS(eye);
            float radius = math.distance((float3)origin, CPUMapManager.GSToWS(eye + new float3(range, 0, 0)));
            var renderers = new List<(Entity animal, Renderer renderer, Bounds bounds)>();
            var children = new List<Renderer>();
            // Collider extents do not bound animated silhouettes. Use the registered local
            // visuals, not a padded body query or a scene-wide object search.
            var registry = EntityManager.EntityReg;
            if (registry == null || registry.Count > 10000) return;
            int remaining = 4096;
            foreach (var candidate in registry) {
                if (candidate == null || !candidate.active || candidate.info.rtEntityId == owner || !candidate.VisualActive) continue;
                if (candidate is not BehaviorEntity.Animal animal || --remaining < 0) return;
                var root = animal.controller.gameObject;
                if (!root) return;
                root.GetComponentsInChildren(false, children);
                if ((remaining -= children.Count) < 0) return;
                bool? uncertain = null;
                foreach (var r in children) {
                    if (!r.enabled || r.forceRenderingOff || r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly
                        || (camera.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                    var bounds = r.bounds;
                    if (!GeometryUtility.TestPlanesAABB(planes, bounds) || bounds.SqrDistance(origin) > radius * radius) continue;
                    if (renderers.Count >= 256) return; // Incomplete blocker set: no entity is proven.
                    // Only inspect LOD ownership for camera-relevant visuals. isVisible cannot tell
                    // which level this camera drew; ambiguous bounds can block but not identify.
                    uncertain ??= root.GetComponentInChildren<LODGroup>(true) || root.GetComponentInParent<LODGroup>();
                    renderers.Add((animal, uncertain.Value ? null : r, bounds));
                }
            }
            renderers.Sort((a, b) => a.bounds.SqrDistance(origin).CompareTo(b.bounds.SqrDistance(origin)));
            int probes = 320, triangles = 1500000;
            var types = Config.CURRENT.Generation.Entities;
            foreach (var (animal, renderer, bounds) in renderers) {
                if (visible.Truncated || probes <= 0 || triangles <= 0) break;
                if (!renderer || !renderer.isVisible || visible.Contains(animal.info.rtEntityId)
                    || animal.info.entityType >= types.Reg.Count || !renderer.sharedMaterial
                    || renderer.sharedMaterial.GetTag("RenderType", false) != "Opaque"
                    || !Geometry(renderer, out var mesh)) continue;
                string name = Label(types.RetrieveName((int)animal.info.entityType));
                if (name == null) continue;
                var matrix = renderer.worldToLocalMatrix;
                var toWorld = renderer.localToWorldMatrix;
                for (int i = 0; i <= 8 && mesh.indices.Length > 0; i++) {
                    if (--probes < 0 || (triangles -= mesh.indices.Length / 3) < 0) return;
                    // Sample actual triangle interiors as well as the bounds centre (often empty).
                    Vector3 aim = i == 0 ? bounds.center : toWorld.MultiplyPoint3x4(TriangleSample(mesh.vertices, mesh.indices, i - 1));
                    if ((aim - origin).sqrMagnitude < 1e-8f) continue;
                    var ray = new Ray(origin, aim - origin);
                    float depth = MeshDistance(mesh.vertices, mesh.indices, matrix, ray);
                    if (!(depth > 0 && depth <= radius)) continue;
                    float3 point = CPUMapManager.WSToGS(ray.GetPoint(depth));
                    float distance = math.distance(eye, point);
                    if (!(distance > 0 && distance <= range) || !InView(point)) continue;
                    bool blocked = false;
                    foreach (var other in renderers) {
                        if (other.renderer == renderer || (!other.bounds.Contains(origin)
                            && (!other.bounds.IntersectRay(ray, out float near) || near > depth))) continue;
                        if (!other.renderer || !Geometry(other.renderer, out var blocker)
                            || (triangles -= blocker.indices.Length / 3) < 0
                            || MeshDistance(blocker.vertices, blocker.indices, other.renderer.worldToLocalMatrix, ray, true) <= depth) {
                            blocked = true;
                            break;
                        }
                    }
                    if (blocked || !ClearPath(eye, point, range, iso, CPUMapManager.SampleMap, Classify)) continue;
                    if (!overhang.Clear(eye, point, reach, iso, CPUMapManager.SampleMap, FoliageSource)) continue;
                    visible.Add(animal.info.rtEntityId, name, point, distance);
                    break;
                }
            }
        }

        internal static Vector3 TriangleSample(Vector3[] vertices, int[] indices, int sample) {
            int i = 3 * ((indices.Length / 3) * (2 * sample + 1) / 16);
            return (vertices[indices[i]] + vertices[indices[i + 1]] + vertices[indices[i + 2]]) / 3f;
        }

        internal static bool ClearPath(float3 eye, float3 point, int range, float iso,
            Func<int3, MapData> sample, Func<int, TerrainSight.Geometry> classify) {
            float distance = math.distance(eye, point);
            return distance > 0 && distance <= range && TerrainSight.Trace(eye, (point - eye) / distance,
                distance, iso, sample, classify, out _, out _, out _, out _) == TerrainSight.Result.Clear;
        }

        private static bool ReadMesh(Renderer renderer, out (Vector3[] vertices, int[] indices) data) {
            data = default;
            var skin = renderer as SkinnedMeshRenderer;
            var mesh = skin ? skin.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;
            if (!mesh || mesh.subMeshCount != 1 || mesh.vertexCount > 10000 || mesh.GetIndexCount(0) is 0 or > 30000
                || mesh.GetTopology(0) != MeshTopology.Triangles || (!skin && !mesh.isReadable)) return false;
            Mesh baked = null;
            try {
                if (skin) {
                    baked = new Mesh();
                    skin.BakeMesh(baked);
                    mesh = baked;
                }
                data = (mesh.vertices, mesh.triangles);
                return true;
            } finally {
                if (baked) UnityEngine.Object.Destroy(baked);
            }
        }

        internal static float MeshDistance(Vector3[] vertices, int[] triangles, Matrix4x4 matrix, Ray ray, bool twoSided = false) {
            float3 origin = matrix.MultiplyPoint3x4(ray.origin), dir = matrix.MultiplyVector(ray.direction);
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < triangles.Length; i += 3) {
                float3 a = vertices[triangles[i]];
                float3 b = (float3)vertices[triangles[i + 1]] - a, c = (float3)vertices[triangles[i + 2]] - a;
                float3 p = math.cross(dir, c), s = origin - a, q = math.cross(s, b);
                float det = math.dot(b, p);
                if (twoSided && det < 0) { det = -det; p = -p; q = -q; }
                if (det <= 1e-7f) continue;
                float u = math.dot(s, p), v = math.dot(dir, q);
                if (u < 0 || v < 0 || u + v > det) continue;
                float t = math.dot(c, q) / det;
                if (t > 0 && t < nearest) nearest = t;
            }
            return nearest;
        }
    }
}
