#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Arterra.Core.Storage;
using Unity.Mathematics;
using UnityEngine;
using static Arterra.Core.Network.TerrainSight;

namespace Arterra.Core.Network {
    internal static class SightChecks {
        private const string TopologyPath = "Assets/Scripts/Network/SightTopology.cs";

        [UnityEditor.MenuItem("Tools/Arterra/Refresh MCP terrain topology")]
        internal static void RefreshTopology() => File.WriteAllText(TopologyPath, TopologySource());

        // Expand the shader's three packed lookups once, not at runtime or by hand.
        private static string TopologySource() {
            string source = File.ReadAllText("Assets/Resources/Compute/TerrainGeneration/BaseGeneration/MarchingTables.hlsl");
            uint[] Table(string name) {
                int start = source.IndexOf(name + "[", StringComparison.Ordinal);
                string body = source.Substring(start, source.IndexOf("};", start, StringComparison.Ordinal) - start);
                return Regex.Matches(body, @"0x[\da-fA-F]+").Cast<Match>()
                    .Select(m => Convert.ToUInt32(m.Value, 16)).ToArray();
            }
            static int Nibble(uint[] data, int i) => (int)(data[i / 8] >> (4 * (i % 8))) & 15;
            var classes = Table("cellClass");
            var counts = Table("geoCounts");
            var vertices = Table("vertices");
            var triangles = Table("triangulation");
            var output = new StringBuilder();
            output.AppendLine("// Generated from MarchingTables.hlsl by Tools/Arterra/Refresh MCP terrain topology.")
                .AppendLine("namespace Arterra.Core.Network {")
                .AppendLine("    internal static class SightTopology {")
                .AppendLine("        internal static readonly Unity.Mathematics.int2[] Edges = {");
            int edges = source.IndexOf("cornerIndexFromEdge[", StringComparison.Ordinal);
            string rows = source.Substring(edges, source.IndexOf("};", edges, StringComparison.Ordinal) - edges);
            foreach (Match edge in Regex.Matches(rows, @"\{\s*([0-7]),\s*([0-7]),"))
                output.AppendLine($"            new({edge.Groups[1].Value}, {edge.Groups[2].Value}),");
            output.AppendLine("        };")
                .AppendLine("        internal static readonly ulong[] Cases = {");
            for (int mask = 0; mask < 256; mask++) {
                int type = Nibble(classes, mask);
                int count = Nibble(counts, 2 * type) * 3;
                ulong packed = 0;
                for (int i = count - 1; i >= 0; i--) {
                    int vertex = Nibble(triangles, 16 * type + i);
                    int edge = Nibble(vertices, 16 * mask + vertex);
                    packed = (packed << 4) | (uint)(edge + 1);
                }
                output.Append(mask % 4 == 0 ? "            " : " ").Append($"0x{packed:X}UL,");
                if (mask % 4 == 3) output.AppendLine();
            }
            return output.AppendLine("        };").AppendLine("    }").AppendLine("}").ToString().Replace("\r\n", "\n");
        }

        [UnityEditor.MenuItem("Tools/Arterra/Check MCP sight")]
        internal static void Run() {
            static void Check(bool ok, string message) {
                if (!ok) throw new InvalidOperationException(message);
            }
            Check(File.ReadAllText(TopologyPath).Replace("\r\n", "\n") == TopologySource(), "MCP terrain topology is stale");
            Check(SightTopology.Edges.Length == 12, "Missing marching edges");
            for (int mask = 1; mask < 255; mask++) {
                int count = 0;
                for (ulong faces = SightTopology.Cases[mask]; faces != 0; faces >>= 4) {
                    int2 edge = SightTopology.Edges[(int)(faces & 15) - 1];
                    Check((((mask >> edge.x) ^ (mask >> edge.y)) & 1) != 0, "Non-crossing edge in case " + mask);
                    count++;
                }
                Check(count > 0 && count <= 15 && count % 3 == 0, "Invalid triangle count in case " + mask);
            }
            static Geometry Classify(int type) => type switch {
                10 => Geometry.Decorated, 11 => Geometry.CustomModel, 12 => Geometry.Unsupported, _ => Geometry.Terrain
            };
            static MapData Stone(int type) => new() { viscosity = 255, material = type };
            float3 eye = new(.25f, 2.5f, -2.5f), forward = new(0, 0, 1);
            // A 2-unit/s step advances the simulated eye by .04 before visual synchronization.
            float3 moved = eye + forward * .04f;
            Check(PlayerSight.PoseMismatch(moved, forward, eye, forward) == "eye mismatch"
                && PlayerSight.PoseMismatch(moved, forward, moved, forward) == null
                && PlayerSight.PoseMismatch(moved, forward, moved, -forward) == "direction mismatch",
                "Moving observations must wait for the matching camera transform");
            Result Cast(Func<int3, MapData> sample, float3 dir, out float distance, out float slope, out int material,
                float range = TerrainSight.Range) => Trace(eye, dir, range, 127.5f, sample, Classify, out distance, out slope, out material, out _);
            Result Look(Func<int3, MapData> sample) => Cast(sample, forward, out _, out _, out _);

            // Synthetic elephant between the legacy viewport columns (.5 and .7), beyond the terrain fan.
            const int reach = PlayerSight.EntityRange;
            Vector3 center = eye + new float3(4, 0, 40);
            Vector3[] body = { center + new Vector3(-1, -1, 0), center + new Vector3(0, 2, 0), center + new Vector3(1, -1, 0) };
            int[] face = { 0, 1, 2 };
            var aim = PlayerSight.TriangleSample(body, face, 0);
            var sightRay = new Ray(eye, aim - (Vector3)eye);
            float Depth(Ray ray) => PlayerSight.MeshDistance(body, face, Matrix4x4.identity, ray);
            for (int x = -2; x <= 2; x++)
                Check(float.IsPositiveInfinity(Depth(new Ray(eye, new Vector3(x * .2f, 0, 1)))), "Off-grid fixture");
            float3 hit = sightRay.GetPoint(Depth(sightRay));
            bool Visible(Func<int3, MapData> map) => PlayerSight.ClearPath(eye, hit, reach, 127.5f, map, Classify);
            Check(reach == 48 && TerrainSight.Range == 12 && math.distance(hit, center) < .001f && Visible(_ => default)
                && !PlayerSight.ClearPath(eye, hit, 12, 127.5f, _ => default, Classify), "Off-ray elephant beyond terrain range");
            Check(!Visible(p => p.z == 25 ? Stone(1) : default) && !Visible(p => p.z == 25 ? MapData.Null : default)
                && !Visible(p => p.z == 25 ? Stone(11) : default) && !Visible(p => p.z == 25 ? Stone(12) : default),
                "Long ray must reject walls, missing map and unsupported cells");
            Check(PlayerSight.ClearPath(eye, eye + forward * 48, reach, 127.5f, _ => default, Classify)
                && !PlayerSight.ClearPath(eye, eye + forward * 48.01f, reach, 127.5f, _ => default, Classify), "Range boundary");
            Check(!PlayerSight.OnScreen(new Vector3(1.1f, .5f, 30), .1f, 100)
                && !PlayerSight.OnScreen(new Vector3(.5f, .5f, -2), .1f, 100)
                && PlayerSight.OnScreen(new Vector3(.6f, .5f, 40), .1f, 100), "Entity frustum");
            Check(PlayerSight.Mild(.63f) && !PlayerSight.Mild(.66f) && !PlayerSight.Mild(float.NaN)
                && PlayerSight.Status(null, 48) == "normal" && PlayerSight.Status(null, 12) == "limited"
                && PlayerSight.Status("outside daylight window", 0) == "night"
                && PlayerSight.Status("visual effect", 0) == "visual_effect"
                && PlayerSight.Status("direction mismatch", 0) == "camera_mismatch"
                && PlayerSight.Status("mesh not ready", 0) == "terrain_not_ready"
                && PlayerSight.Status("camera unavailable", 0) == "unavailable", "Perception gates");
            int3 lo = new(-1), hi = new(1);
            Check(PlayerSight.Covered(lo, hi, _ => 0) && !PlayerSight.Covered(lo, hi, _ => null)
                && !PlayerSight.Covered(lo, hi, c => c.Equals(int3.zero) ? null : 0u)
                && !PlayerSight.Covered(int3.zero, int3.zero, _ => null),
                "Every chunk needs live renderer coverage, including the near fallback");
            Check(!PlayerSight.Covered(lo, hi, c => c.x == 0 ? 0x81u : 0u)
                && !PlayerSight.Covered(lo, hi, c => c.z == 0 ? 0x010000u : 0u)
                && PlayerSight.Covered(lo, hi, c => c.y == 1 ? 0x8100u : 0u),
                "LOD transitions must lie outside the guarded sight volume");
            int reads = 0;
            bool CanSee(int x, int material, PlayerSight.Overhang cache) {
                MapData Sample(int3 p) {
                    reads++;
                    return p.Equals(new int3(x, 2, 18)) ? Stone(material) : default;
                }
                return cache.Clear(eye, eye + forward * 48, 5.2f, 127.5f, Sample, type => type == 10);
            }
            var open = new PlayerSight.Overhang();
            Check(CanSee(3, 1, open), "Ground shells must not hide open sightings");
            int first = reads;
            Check(first > 0 && first <= 65536 && CanSee(3, 1, open) && reads == first, "Share neighboring samples");
            Check(!CanSee(3, 10, new()) && CanSee(7, 10, new()), "Nearby foliage overhang, not distant leaves");
            Guid elephant = Guid.NewGuid();
            var visible = new PlayerSight.VisibleAnimals();
            void Report(Guid id) => visible.Add(id, "Elephant", hit, Depth(sightRay));
            Report(elephant);
            string firstId = (string)Newtonsoft.Json.Linq.JObject.FromObject(visible.Items.Single())["id"];
            Check(firstId == PlayerSight.RuntimeId(elephant) && firstId != PlayerSight.RuntimeId(Guid.NewGuid())
                && firstId != elephant.ToString("N"), "Stable runtime identity");
            for (int i = 1; i < 32; i++) Report(Guid.NewGuid());
            Report(elephant);
            Check(!visible.Truncated && visible.Items.Count == 32, "Repeat hits cannot indicate hidden animals");
            Report(Guid.NewGuid());
            Check(visible.Truncated && visible.Items.Count == 32, "Only verified overflow is truncated");
            foreach (bool hidden in new[] { true, false }) {
                int furthest = int.MinValue;
                MapData Wall(int3 p) {
                    furthest = math.max(p.z, furthest);
                    if (p.z == 0) return Stone(1);
                    return p.z > 0 && hidden ? Stone(2) : default;
                }
                Check(Cast(Wall, forward, out float d, out float slope, out int material) == Result.Surface
                    && d == 2 && slope == 90 && material == 1 && furthest == 0, "Read through the first wall");
                Check(Matches(eye + d * forward, new float3(.25f, 2.5f, -.5f))
                    && !Matches(eye + d * forward, new float3(.25f, 2.5f, 1)), "Inspect must match the front face");
                // A collider entering at distance 1 must not hide the wall at 2 when its mesh is at 3.
                var ray = new Ray(eye, forward);
                float MeshAt(float depth) => PlayerSight.MeshDistance(new[] {
                    new Vector3(0, 2, depth), new Vector3(0, 3, depth), new Vector3(1, 2, depth)
                }, new[] { 0, 1, 2 }, Matrix4x4.identity, ray);
                Check(MeshAt(.5f) == 3 && MeshAt(-1.5f) == 1 && d == 2, "Use mesh depth, not protruding collider bounds");
            }
            Check(Cast(p => p.y <= 0 ? Stone(4) : default, new float3(0, -1, 0), out float ground,
                out float angle, out _) == Result.Surface && ground == 2 && angle == 0, "Flat ground");
            Check(Cast(p => p.z == 0 ? Stone(1 + p.x) : default, forward, out _, out _, out int mixed)
                == Result.Surface && mixed == -1, "Uncertain material should be null");
            Check(Look(p => p.z == -1 ? MapData.Null : p.z == 0 ? Stone(1) : default) == Result.Unknown, "Map gap");
            Check(Look(p => p.z == -1 ? new MapData { density = 255 } : default) == Result.Unknown, "Liquid");
            Check(Look(p => p.z == -1 ? Stone(11) : default) == Result.Unknown, "Custom model");
            Check(Look(p => p.z == -1 ? Stone(12) : default) == Result.Unknown, "Flipped model");
            // Only (0,0,0) is air: the opposite corner is buried and contributes no surface edge.
            (Result result, float distance, float slope, int material) Corner(int buried, int face, int liquid = 0) {
                MapData Sample(int3 p) => math.all(p == 0) ? default : math.all(p == 1)
                    ? new MapData { viscosity = 254, density = 254 + liquid, material = buried } : Stone(face);
                var result = Trace(new float3(.05f), new float3(1, 0, 0), 1, 127.5f, Sample, Classify,
                    out float distance, out float slope, out int material, out _);
                return (result, distance, slope, material);
            }
            var plain = Corner(1, 1);
            Check(plain.result == Result.Surface && math.abs(plain.distance - .35f) < .0001f
                && plain.material == 1 && Corner(10, 1) == plain, "Buried special material changed the visible face");
            Check(Corner(1, 10).result == Result.Unknown, "Exposed special material should remain uncertain");
            Check(Corner(1, 1, 1) == plain, "Subthreshold buried liquid changed the visible face");
            Check(Look(p => p.z == -1 ? new MapData { density = 127 } : default) == Result.Clear, "Subthreshold liquid");
            Check(Look(p => p.z == -1 ? new MapData { density = 128 } : default) == Result.Unknown, "Liquid surface");
            // In 0x17 the origin has no crossing edge. A custom model there can still change the mask to 0x16.
            Result Cutout(int originMaterial) {
                MapData Sample(int3 p) => math.csum(p) > 1 ? default : Stone(math.all(p == 0) ? originMaterial : 1);
                return Trace(new float3(.95f), math.normalize(new float3(-1)), 1.6f, 127.95f, Sample, Classify,
                    out _, out _, out _, out _);
            }
            Check(Cutout(1) == Result.Surface && Cutout(10) == Result.Surface, "Buried decoration changed geometry");
            Check(Cutout(11) == Result.Unknown, "Custom-model cutout used unmodified mask 0x17");
            Check(Look(p => Stone(1)) == Result.Unknown, "Eye inside solid");
            Check(Look(p => p.z >= 11 ? Stone(1) : default) == Result.Clear, "Range limit");
            // Two disconnected triangles. Reverse the ray to force the nearer hit to be visited last.
            foreach (float side in new[] { .05f, .95f }) {
                MapData Opposite(int3 p) => math.all(p == 0) || math.all(p == 1) ? default : Stone(1);
                Check(Trace(new float3(side), math.normalize(new float3(.5f - side)), 1.6f, 127.5f, Opposite,
                    Classify, out float near, out _, out _, out _) == Result.Surface
                    && math.abs(near - .35f / math.sqrt(3f)) < .00001f, "Missed nearest triangle");
            }
            // Quantization makes even a planar incline's four vertical crossings non-coplanar.
            // Case 0x33 uses edges (1,3,7) and (1,7,5); this point is inside the first triangle.
            int[] densities = { 153, 174, 93, 114, 162, 182, 102, 123 };
            MapData Ramp(int3 p) => p.y > 1 ? default : new MapData {
                viscosity = densities[p.x + 2 * p.y + 4 * p.z], material = 1
            };
            float3 start = new(.25f, 2.5f, .25f);
            float3 expected = new(.2f, .55f * .4175f + .2f * .7675f + .25f * .5675f, .25f);
            float3 Recast(float3 target) {
                float3 dir = math.normalize(target - start);
                Check(Trace(start, dir, 12, 127.95f, Ramp, Classify, out float depth, out float slope, out int mat, out _)
                    == Result.Surface && mat == 1 && slope > 20 && slope < 22, "Quantized incline was rejected");
                return start + dir * depth;
            }
            float3 observed = Recast(expected);
            Check(math.distance(observed, expected) < .00001f && Matches(Recast(observed), observed),
                "Incline observation did not round-trip through inspect");
            Check(PoseBridge.TryParseTarget("/inspect?y=1e%2B1&x=-1.5&z=0", out var point)
                && point.HasValue && math.all(point.Value == new float3(-1.5f, 10, 0)), "Inspect coordinates");
            foreach (string invalid in new[] { "x=1&y=2", "x=1&x=2&z=3", "x=1&y=2&z=3&extra=0",
                "x=NaN&y=0&z=0", "x=Infinity&y=0&z=0", "x=1e999&y=0&z=0", "x=1,2&y=0&z=0" })
                Check(!PoseBridge.TryParseTarget("/inspect?" + invalid, out _), "Accepted malformed query: " + invalid);
            var inventory = new Data.Entity.Behavior.PlayerInventoriesBehavior {
                Primary = new Data.Item.Inventory(2), Secondary = new Data.Item.Inventory(3), SelectedIndex = 1
            };
            inventory.Primary.AddEntry(new Data.Item.MaterialItem { data = 2 }, 1);
            inventory.Secondary.AddEntry(new Data.Item.MaterialItem { data = 255 }, 0);
            var stack = inventory.Selected;
            int depleted = 0;
            void Spend(int cost) => Data.Entity.Behavior.PlayerInteractionBehavior.SpendPlacement(inventory, stack.Index, cost,
                (slot, item) => { if (slot == 1 && ReferenceEquals(item, stack)) depleted++; });
            Spend(1);
            Check(depleted == 0 && stack.AmountRaw == 1, "Partial debit reported depletion");
            string Snapshot() => PlayerSight.InventorySnapshot(inventory, _ => "Wood:Solid");
            var bags = Newtonsoft.Json.Linq.JObject.Parse(Snapshot());
            Check((int)bags["selected_index"] == 1 && bags["hotbar"][0].Type == Newtonsoft.Json.Linq.JTokenType.Null
                && (int)bags["hotbar"][1]["unit_size"] == 255 && (int)bags["hotbar"][1]["amount_raw"] == 1
                && (double)bags["hotbar"][1]["amount"] == 1d / 255 && (double)bags["backpack"][0]["amount"] == 1
                && (string)bags["backpack"][0]["name"] == "Wood:Solid"
                && bags["backpack"][2].Type == Newtonsoft.Json.Linq.JTokenType.Null, "Inventory slot order and units");
            Spend(1);
            Check(depleted == 1 && inventory.Selected == null && inventory.Secondary.Info[0].AmountRaw == 255,
                "Depletion must be scoped to the selected stack, not reserves");
            inventory.SelectedIndex = 2;
            Check(Snapshot() == null, "Invalid hotbar selection");
            inventory.Primary = new Data.Item.Inventory(256);
            inventory.Secondary = new Data.Item.Inventory(256);
            inventory.SelectedIndex = 255;
            foreach (var bag in new[] { inventory.Primary, inventory.Secondary })
                Array.Fill<Data.Item.IItem>(bag.Info, new Data.Item.MaterialItem { data = 1 });
            string longest = new string('\u0001', 128); // Six JSON bytes per escaped code unit.
            string full = PlayerSight.InventorySnapshot(inventory, _ => longest);
            Check(full != null && Encoding.UTF8.GetByteCount(full) <= 512 * 1024
                && (string)Newtonsoft.Json.Linq.JObject.Parse(full)["backpack"][255]["name"] == longest,
                "Maximum inventory truncated");
            Check(PlayerSight.InventorySnapshot(inventory, _ => longest + "x") == null, "Oversized name");
            inventory.Secondary = new Data.Item.Inventory(257);
            Check(PlayerSight.InventorySnapshot(inventory, _ => throw new Exception("Read before bounds check")) == null,
                "Oversized backpack");
            inventory.Primary = inventory.Secondary;
            inventory.Secondary = new Data.Item.Inventory(0);
            Check(Snapshot() == null, "Oversized hotbar");
            static byte[] Body(string value) => System.Text.Encoding.UTF8.GetBytes(value);
            Check(PoseBridge.TryParseBody(Body("{ \"position\" : [1e+1, -3, 0.5] }"), out float3 command)
                && math.all(command == new float3(10, -3, .5f)), "Control coordinates");
            foreach (string invalid in new[] { "[0,1]", "[1,2,3,4]", "[NaN,0,1]", "[1e999,0,0]",
                "[1000000,0,0]", "[0,true,1]", "[1,2,3],\"position\":[0,0,0]", "[1,2,3],\"extra\":1" })
                Check(!PoseBridge.TryParseBody(Body("{\"position\":" + invalid + "}"), out _), "Accepted malformed command");
            static bool Input(string path, string json) => PoseBridge.TryInput(path, Body(json), out _, out _, out _);
            foreach (string tap in new[] { "/attack", "/jump", "/place" })
                Check(Input(tap, " { } ") && !Input(tap, "{\"key\":1}"), "Tap shape");
            Check(PoseBridge.TryInput("/place", Body("{}"), out string place, out _, out int tapMs)
                && place == "Place" && tapMs == 0, "Omitted Place duration must remain a tap");
            foreach (int duration in new[] { 1, 2000 })
                Check(PoseBridge.TryInput("/place", Body("{\"duration_ms\":" + duration + "}"), out place, out _, out int holdMs)
                    && place == "Place" && holdMs == duration, "Timed Place boundary");
            foreach (string dir in new[] { "left", "right", "forward", "backward" }) {
                Check(PoseBridge.TryInput("/move", Body("{\"duration_ms\":1,\"direction\":\"" + dir + "\"}"),
                    out string name, out float axis, out int ms) && ms == 1 &&
                    name == (dir is "left" or "right" ? "Move Horizontal" : "Move Vertical") &&
                    axis == (dir is "forward" or "right" ? 1 : -1), "Move direction");
            }
            Check(Input("/move", "{\"direction\":\"left\", \"duration_ms\":2000}") && Input("/mine", "{\"duration_ms\":2000}")
                && Input("/select_slot", "{\"index\":0}"), "Input bounds");
            foreach (string invalid in new[] { "0", "2001", "-1", "1.5", "1e2", "true", "\"2\"", "01", "2,\"duration_ms\":2" })
                Check(!Input("/place", "{\"duration_ms\":" + invalid + "}") &&
                    !Input("/mine", "{\"duration_ms\":" + invalid + "}") &&
                    !Input("/move", "{\"duration_ms\":" + invalid + ",\"direction\":\"left\"}"), "Invalid duration");
            Check(!Input("/select_slot", "{\"index\":-1}") && !Input("/select_slot", "{\"index\":2147483648}")
                && !Input("/move", "{\"direction\":\"up\",\"duration_ms\":1}"), "Invalid index or direction");
            foreach (int duration in new[] { 1, 2000 }) {
                PoseBridge.InputHold hold = default;
                Check(!hold.Expired(2020) && !hold.Started, "Render-only hold expired before consumption");
                hold.Consume(2040, duration);
                hold.Consume(2040 + duration - 1, duration);
                Check(!hold.Expired(2040 + duration - 1) && hold.Expired(2040 + duration),
                    "Fixed ticks shortened or extended hold");
            }
            float2 axes = PoseBridge.LookAxes(new float3(0,0,1), new float3(1,0,0), new float3(-1,1,1), 2);
            Check(math.all(axes == new float2(4,-4)), "First person LookX is pitch, LookY is yaw");
            Console.WriteLine("MCP sight and control checks passed.");
        }
    }
}
#endif
