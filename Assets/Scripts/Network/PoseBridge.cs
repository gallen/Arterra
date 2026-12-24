using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Arterra.Data.Entity.Behavior;
using Arterra.GamePlay;
using Arterra.GamePlay.Interaction;
using Unity.Mathematics;
using UnityEngine;

namespace Arterra.Core.Network {
    internal sealed partial class PoseBridge {
        private const string Host = "127.0.0.1:47831";
        private static PoseBridge current;
        internal static bool Granted => current != null;

        private readonly HttpListener listener = new();
        private readonly BehaviorEntity.Animal owner = PlayerHandler.data;
        private readonly bool background = Application.runInBackground;
        private string tokenPath;
        private string authorization;
        private volatile bool stopped;
        private sealed class Query : TaskCompletionSource<string> {
            internal readonly float3? Target;
            internal readonly bool Inventory;
            internal Query(float3? target, bool inventory) : base(TaskCreationOptions.RunContinuationsAsynchronously) {
                Target = target;
                Inventory = inventory;
            }
        }
        private Query pending;

        private static bool Eligible(BehaviorEntity.Animal player) =>
            NetworkManager.IsOffline && PlayerHandler.active && !InputPoller.GameplayBlocked
            && player != null && player == PlayerHandler.data && player.active && player.IsOwner
            && player.Is(out PlayerCameraBehavior view) && view.IsFirstPerson
            && player.Is(out VitalityBehavior vitality) && !vitality.IsDead;

        private bool Revalidate() {
            if (current != this) return false;
            if (!stopped && Eligible(owner)) return true;
            Revoke();
            return false;
        }

        // Physical takeover and cancellation precede input dispatch.
        internal static void Tick() {
            bool toggle = Input.GetKeyDown(KeyCode.F9);
            if (Granted) {
                if (toggle) Revoke();
                else if (current.Revalidate()) current.PollControl();
                return;
            }
            if (!toggle || !Application.isFocused || !Eligible(PlayerHandler.data)) return;
            try {
                current = new PoseBridge();
                current.Start();
                Application.runInBackground = true;
                Application.quitting += Revoke;
            } catch (Exception) {
                Revoke();
                Debug.LogWarning("MCP pose sharing unavailable. Check adapter directory permissions and loopback port 47831.");
            }
        }

        // FixedUpdate moves the collider; PlayerHandler.Update synchronizes its controller and camera.
        // Sample in LateUpdate so both pose and sight describe this frame, not the previous transform.
        internal static void Publish() {
            var grant = current;
            if (grant == null || !grant.Revalidate()) return;
            grant.PublishControl();
            var request = Volatile.Read(ref grant.pending);
            if (request == null) return;
            string json = null;
            try {
                json = request.Inventory ? PlayerSight.ReadInventory(grant.owner) : PlayerSight.Read(grant.owner, request.Target);
            }
            catch (Exception) { Debug.LogWarning("MCP could not verify the current view."); }
            // A timeout may already have removed this request and installed another.
            if (grant.Revalidate() && Interlocked.CompareExchange(ref grant.pending, null, request) == request)
                request.TrySetResult(json);
        }

        private void Start() {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string directory = Path.Combine(home, ".arterra-mcp");
            if (!Path.IsPathRooted(home) || !PrivatePath(directory, 0x41C0)) throw new UnauthorizedAccessException();

            listener.Prefixes.Add("http://" + Host + "/");
            listener.Start();
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            string token = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            authorization = "Bearer " + token;
            string path = Path.Combine(directory, "token");
            // Remove a stale grant only after acquiring the port; never follow an old token symlink.
            File.Delete(path);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                tokenPath = path;
                if (chmod(path, 0x180) != 0 || !PrivatePath(path, 0x8180)) throw new UnauthorizedAccessException();
                file.Write(Encoding.ASCII.GetBytes(token), 0, token.Length);
            }
            _ = Task.Run(Serve);
        }

        internal static void Revoke() {
            var grant = current;
            if (grant == null) return;
            current = null;
            grant.stopped = true;
            grant.DisableControl();
            Application.quitting -= Revoke;
            Application.runInBackground = grant.background;
            Interlocked.Exchange(ref grant.pending, null)?.TrySetResult(null);
            try { grant.listener.Abort(); }
            catch (Exception) { Debug.LogWarning("Could not close MCP listener."); }
            if (grant.tokenPath == null) return;
            try { File.Delete(grant.tokenPath); }
            catch (Exception) { Debug.LogWarning("Could not remove revoked MCP token file."); }
        }

        private void Serve() {
            try {
                while (!stopped) {
                    // Respond reserves a slot before its first await. Never queue the next action.
                    _ = Reply(listener.GetContext());
                }
            } catch (Exception) {
                // The main thread revokes a failed listener on its next tick.
            } finally { stopped = true; }
        }

        private async Task Reply(HttpListenerContext context) {
            try {
                using var response = context.Response;
                response.KeepAlive = false;
                response.Headers["Cache-Control"] = "no-store";
                var (status, json) = await Respond(context).ConfigureAwait(false);
                response.StatusCode = status;
                if (json == null || stopped) return;
                byte[] data = Encoding.UTF8.GetBytes(json);
                response.ContentType = "application/json";
                response.ContentLength64 = data.Length;
                await response.OutputStream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
            } catch (IOException) { } // Client disconnected.
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (Exception) { stopped = true; }
        }

        internal static bool TryParseTarget(string url, out float3? target) {
            target = null;
            if (url == "/observe") return true;
            const string prefix = "/inspect?";
            if (url == null || url.Length > 160 || !url.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string[] fields = url.Substring(prefix.Length).Split('&');
            if (fields.Length != 3) return false;
            int seen = 0;
            float3 point = default;
            foreach (string field in fields) {
                if (field.Length < 3 || field[1] != '=') return false;
                int axis = "xyz".IndexOf(field[0]);
                if (axis < 0 || (seen & (1 << axis)) != 0) return false;
                string value = field.Substring(2).Replace("%2B", "+").Replace("%2b", "+");
                const NumberStyles flags = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
                if (!double.TryParse(value, flags, CultureInfo.InvariantCulture, out double number) || !math.isfinite(number))
                    return false;
                // Finite coordinates outside the grid are valid but never visible.
                point[axis] = (float)math.clamp(number, -float.MaxValue, float.MaxValue);
                seen |= 1 << axis;
            }
            target = point;
            return true;
        }

        private async Task<(int, string)> Respond(HttpListenerContext context) {
            var request = context.Request;
            bool post = request.HttpMethod == "POST";
            bool inventory = request.RawUrl == "/get_inventory";
            float3? target = null;
            if (request.Headers["Host"] != Host || request.Headers["Origin"] != null
                || request.Headers["Transfer-Encoding"] != null || request.Headers["Content-Encoding"] != null
                || (post ? request.RawUrl is not ("/look_at" or "/move" or "/jump" or "/attack" or "/mine" or "/place" or "/select_slot")
                    || !string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)
                    || request.ContentLength64 <= 0 || request.ContentLength64 > 256
                    : request.HttpMethod != "GET" || request.HasEntityBody || (!inventory && !TryParseTarget(request.RawUrl, out target))))
                return (400, null);
            string supplied = request.Headers["Authorization"];
            if (supplied == null || supplied.Length != authorization.Length) return (401, null);
            int difference = 0;
            for (int i = 0; i < supplied.Length; i++) difference |= supplied[i] ^ authorization[i];
            if (difference != 0) return (401, null);
            if (stopped) return (503, null);
            if (post) return await Control(context).ConfigureAwait(false);

            var query = new Query(target, inventory);
            if (Interlocked.CompareExchange(ref pending, query, null) != null) return (409, null);
            try {
                var ready = await Task.WhenAny(query.Task, Task.Delay(1000)).ConfigureAwait(false);
                return ready == query.Task && query.Task.Result != null ? (200, query.Task.Result) : (503, null);
            } finally { Interlocked.CompareExchange(ref pending, null, query); }
        }

        // Check type and permissions without following symlinks: directory 0700 (0x41C0), regular file 0600 (0x8180).
        [DllImport("libc")] private static extern uint geteuid();
        [DllImport("libc")] private static extern int chmod(string path, uint mode);
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct Stat {
            [FieldOffset(4)] public ushort mode;
            [FieldOffset(16)] public uint uid;
        }
        [DllImport("libc")] private static extern int lstat64(string path, out Stat stat);
        [DllImport("libc", SetLastError = true)] private static extern IntPtr acl_get_file(string path, int type);
        [DllImport("libc")] private static extern int acl_free(IntPtr acl);
        private static bool PrivatePath(string path, ushort mode) {
            // macOS extended ACLs can grant access beyond the mode bits. Reject rather than edit them.
            IntPtr acl = acl_get_file(path, 0x100); // ACL_TYPE_EXTENDED
            if (acl != IntPtr.Zero) {
                acl_free(acl);
                return false;
            }
            // ENOENT means no ACL or no file; lstat must still confirm the expected object.
            return Marshal.GetLastWin32Error() == 2 && lstat64(path, out var stat) == 0
                && stat.mode == mode && stat.uid == geteuid();
        }
#elif UNITY_EDITOR_LINUX || (UNITY_STANDALONE_LINUX && !UNITY_EDITOR)
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct Stat {
            [FieldOffset(20)] public uint uid;
            [FieldOffset(28)] public ushort mode;
        }
        [DllImport("libc")] private static extern int statx(int fd, string path, int flags, uint mask, out Stat stat);
        private static bool PrivatePath(string path, ushort mode) => statx(-100, path, 0x100, 0x7ff, out var stat) == 0
            && stat.mode == mode && stat.uid == geteuid(); // AT_SYMLINK_NOFOLLOW
#else
        private static bool PrivatePath(string path, ushort mode) => false;
#endif
    }
}
