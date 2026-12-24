using System;
using Arterra.Core.Storage;
using Unity.Mathematics;

namespace Arterra.Core.Network {
    // Unlike a solid interaction cast, sight must also reject missing cells, liquid and grazing
    // crossings between grid planes. Visit cells in order and intersect the shader's actual triangles.
    internal static class TerrainSight {
        internal enum Result { Unknown, Clear, Surface }
        internal enum Geometry { Terrain, Decorated, CustomModel, Unsupported }
        internal const float Range = 12f;
        internal const float Tolerance = 0.025f;
        private const float Epsilon = 1e-5f;

        private struct Vertex {
            internal float3 point;
            internal int material;
        }

        internal static bool Matches(float3 hit, float3 point) => math.distance(hit, point) <= Tolerance;

        internal static Result Trace(float3 eye, float3 direction, float limit, float iso,
            Func<int3, MapData> sample, Func<int, Geometry> classify, out float distance, out float slope, out int material,
            out string reason) {
            reason = "range";
            distance = slope = 0;
            material = -1;
            int3 cell = (int3)math.floor(eye);
            int3 step = (int3)math.sign(direction);
            float3 delta = 1f / math.abs(direction);
            float3 next = math.select(((float3)(cell + math.max(step, 0)) - eye) / direction,
                float.PositiveInfinity, step == 0);
            float enter = 0;
            Span<MapData> cube = stackalloc MapData[8];
            Span<Vertex> vertices = stackalloc Vertex[15];
            while (enter < limit) {
                // An uncertain cell ends the confirmed clear segment; don't query entities beyond it.
                distance = enter;
                float exit = math.min(math.cmin(next), limit);
                int mask = 0, decorations = 0;
                for (int i = 0; i < 8; i++) {
                    MapData point = sample(cell + Corner(i));
                    if (point.IsNull) { reason = "missing map"; return Result.Unknown; }
                    if (point.LiquidDensity < 0 || point.LiquidDensity >= iso) { reason = "liquid"; return Result.Unknown; }
                    cube[i] = point;
                    if (point.density == 0) continue;
                    Geometry kind = classify(point.material);
                    if (kind == Geometry.Unsupported) { reason = "unsupported material"; return Result.Unknown; }
                    if (point.viscosity < iso) continue;
                    // CMapDataSampler remaps solid custom models before building the mask. Their
                    // replacement mesh isn't available on the CPU, even at a non-crossing corner.
                    if (kind == Geometry.CustomModel) { reason = "custom model"; return Result.Unknown; }
                    if (kind == Geometry.Decorated) decorations |= 1 << i;
                    mask |= 1 << i;
                }
                if (mask == 255) { reason = "inside solid"; return Result.Unknown; }
                if (mask != 0) {
                    int count = 0;
                    // Each nibble is one plus the crossing edge, in CMarchingCubes triangle order.
                    for (ulong faces = SightTopology.Cases[mask]; faces != 0; faces >>= 4) {
                        int2 edge = SightTopology.Edges[(int)(faces & 15) - 1];
                        MapData a = cube[edge.x], b = cube[edge.y];
                        int solid = a.viscosity >= iso ? edge.x : edge.y;
                        // Decorations don't change the mask. Only an exposed one can hide the face.
                        if ((decorations & (1 << solid)) != 0) { reason = "procedural geometry"; return Result.Unknown; }
                        float t = (iso - a.viscosity) / (b.viscosity - a.viscosity);
                        vertices[count++] = new Vertex {
                            point = math.lerp((float3)Corner(edge.x), Corner(edge.y), math.clamp(t, .01f, .99f)),
                            material = cube[solid].material
                        };
                    }
                    float3 origin = eye - (float3)cell;
                    var triangles = vertices.Slice(0, count);
                    if (enter == 0) {
                        // From inside terrain the first crossing toward a known air corner is a back face.
                        int air = math.tzcnt((uint)~mask);
                        float3 toAir = (float3)Corner(air) - origin;
                        if (Nearest(triangles, origin, toAir, 0, 1, out _, out _, out _) == Result.Unknown) {
                            reason = "uncertain eye cell";
                            return Result.Unknown;
                        }
                    }
                    var result = Nearest(triangles, origin, direction, enter, exit, out float depth, out slope, out material);
                    if (result == Result.Unknown) { reason = "grazing or back face"; return result; }
                    if (result == Result.Surface) {
                        distance = depth;
                        return result;
                    }
                }
                enter = exit;
                bool3 advance = next <= exit;
                cell += math.select(0, step, advance);
                next = math.select(next, next + delta, advance);
            }
            distance = limit;
            return Result.Clear;
        }

        private static Result Nearest(ReadOnlySpan<Vertex> triangles, float3 origin, float3 direction,
            float enter, float exit, out float depth, out float slope, out int material) {
            depth = float.PositiveInfinity;
            slope = 0;
            material = -1;
            float3 normal = default;
            for (int i = 0; i < triangles.Length; i += 3) {
                Vertex a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                float3 ab = b.point - a.point, ac = c.point - a.point;
                float3 n = math.cross(ab, ac);
                float3 s = origin - a.point, p = math.cross(direction, ac);
                float det = math.dot(ab, p);
                if (math.abs(det) < 1e-8f) {
                    float side = math.dot(s, n);
                    if (math.abs(side) <= Epsilon * math.length(n) + exit * math.abs(det)) return Result.Unknown;
                    continue;
                }
                float3 q = math.cross(s, ab);
                float u = math.dot(s, p) / det, v = math.dot(direction, q) / det;
                if (u < -Epsilon || v < -Epsilon || u + v > 1 + Epsilon) continue;
                float t = math.dot(ac, q) / det;
                if (t < enter - Epsilon || t > exit + Epsilon) continue;
                int faceMaterial = a.material == b.material && b.material == c.material ? a.material : -1;
                if (math.abs(t - depth) <= Epsilon && faceMaterial != material) faceMaterial = material = -1;
                if (t >= depth) continue;
                depth = math.clamp(t, enter, exit);
                normal = math.normalize(n);
                material = faceMaterial;
            }
            if (!math.isfinite(depth)) return Result.Clear;
            if (depth <= Epsilon || math.dot(normal, direction) >= -.01f) return Result.Unknown;
            slope = math.degrees(math.acos(math.saturate(math.abs(normal.y))));
            return Result.Surface;
        }

        private static int3 Corner(int index) => new int3(index & 1, (index >> 1) & 1, (index >> 2) & 1);
    }
}
