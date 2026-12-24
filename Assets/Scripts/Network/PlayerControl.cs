using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Arterra.Data.Entity.Behavior;
using Arterra.GamePlay.Interaction;
using Unity.Mathematics;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Arterra.Core.Network {
    internal sealed partial class PoseBridge {
        internal const KeyCode ControlKey = KeyCode.F12;
        // A new identity on each opt-in prevents an unfinished POST crossing a takeover.
        private volatile object permission;
        private bool arming;
        private int busy;
        private volatile Command command;
        // Main-thread cleanup must outlive a disconnected HTTP request.
        private Command heldPlace;
        private int axes;
        internal static bool ControlEnabled => current?.permission != null;

        // Render polls can precede the first simulation tick by more than the whole hold.
        internal struct InputHold {
            private long releaseAt;
            internal bool Started => releaseAt != 0;
            internal bool Expired(long now) => Started && now >= releaseAt;
            internal void Consume(long now, int duration) {
                if (!Started) releaseAt = now + duration;
            }
        }

        private sealed class Command : TaskCompletionSource<string> {
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal readonly object Permission;
            internal readonly Socket Peer;
            internal float3 Target;
            internal string Binding, Status;
            internal int Argument;
            internal float Axis;
            internal InputHold Hold;
            internal ActionBind Press, Release;
            internal object Selected;
            internal int Slot, ItemIndex;
            internal bool Ready, BadSlot;

            internal void PlacementDepleted(int slot, Data.Item.IItem stack) {
                if (slot == Slot && ReferenceEquals(Selected, stack) && stack.Index == ItemIndex)
                    Status = "item_depleted";
            }

            internal Command(object permission, Socket peer)
                : base(TaskCreationOptions.RunContinuationsAsynchronously) {
                Permission = permission;
                Peer = peer;
            }

            // One HTTP request per connection; FIN, socket errors and pipelined data all stop control.
            internal bool Connected {
                get {
                    try { return Peer != null && !Peer.Poll(0, SelectMode.SelectRead) && !Peer.Poll(0, SelectMode.SelectError); }
                    catch (SocketException) { return false; }
                    catch (ObjectDisposedException) { return false; }
                }
            }
        }

        // HttpListener exposes no disconnect signal. Only enable mutations on a known Mono layout.
        private static Socket PeerSocket(HttpListenerContext context) {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var connection = typeof(HttpListenerContext).GetField("cnc", flags)?.GetValue(context);
            return connection?.GetType().GetField("sock", flags)?.GetValue(connection) as Socket;
        }

        private const string Number = @"(-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[Ee][+-]?[0-9]+)?)";
        private const string Space = @"[ \t\r\n]*";
        private const string Comma = Space + "," + Space;
        private static readonly Regex Body = new(@"\A" + Space + @"\{" + Space + "\"position\"" + Space
            + ":" + Space + @"\[" + Space + Number + Comma + Number + Comma + Number + Space + @"\]" + Space + @"\}" + Space + @"\z");

        private const string Duration = "\"duration_ms\"" + Space + ":" + Space + "(?<ms>[1-9][0-9]{0,3})";
        private const string Direction = "\"direction\"" + Space + ":" + Space + "\"(?<dir>forward|backward|left|right)\"";
        private static Regex ObjectPattern(string fields) => new(@"\A" + Space + @"\{" + Space + fields + Space + @"\}" + Space + @"\z");
        private static readonly Regex Move = ObjectPattern("(?:" + Direction + Comma + Duration + "|" + Duration + Comma + Direction + ")");
        private static readonly Regex Timed = ObjectPattern(Duration);
        private static readonly Regex Slot = ObjectPattern("\"index\"" + Space + ":" + Space + "(0|[1-9][0-9]{0,9})");
        private static readonly Regex Empty = ObjectPattern("");

        internal static bool TryInput(string url, byte[] bytes, out string binding, out float axis, out int argument) {
            binding = null;
            axis = 0;
            argument = 0;
            if (bytes.Length > 256) return false;
            string json = Encoding.ASCII.GetString(bytes);
            switch (url) {
                case "/place" when Empty.IsMatch(json): binding = "Place"; return true;
                case "/move":
                case "/mine":
                case "/place":
                    var match = (url == "/move" ? Move : Timed).Match(json);
                    if (!match.Success || !int.TryParse(match.Groups["ms"].Value, out argument) || argument > 2000) return false;
                    if (url != "/move") binding = url == "/mine" ? "Remove" : "Place";
                    else {
                        string direction = match.Groups["dir"].Value;
                        binding = direction is "left" or "right" ? "Move Horizontal" : "Move Vertical";
                        axis = direction is "forward" or "right" ? 1 : -1;
                    }
                    return true;
                case "/select_slot":
                    var slot = Slot.Match(json);
                    if (!slot.Success || !int.TryParse(slot.Groups[1].Value, out argument)) return false;
                    binding = "Hotbar";
                    return true;
                case "/attack": binding = "Attack"; break;
                case "/jump": binding = "Jump"; break;
                default: return false;
            }
            return Empty.IsMatch(json);
        }

        internal static bool TryParseBody(byte[] body, out float3 point) {
            point = default;
            if (body.Length > 256) return false;
            var match = Body.Match(Encoding.ASCII.GetString(body));
            if (!match.Success) return false;
            for (int i = 0; i < 3; i++) {
                if (!float.TryParse(match.Groups[i+1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float n)
                    || !(math.abs(n) < 1000000)) return false;
                point[i] = n;
            }
            return true;
        }

        private async Task<(int, string)> Control(HttpListenerContext context) {
            object grant = permission;
            if (grant == null) return (403, null);
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return (409, null);
            try {
                var request = context.Request;
                var action = new Command(grant, PeerSocket(context));
                byte[] bytes = new byte[request.ContentLength64];
                var deadline = Task.Delay(1000);
                for (int n = 0; n < bytes.Length;) {
                    var read = request.InputStream.ReadAsync(bytes, n, bytes.Length - n);
                    if (await Task.WhenAny(read, deadline).ConfigureAwait(false) != read || read.Result == 0) return (400, null);
                    n += read.Result;
                }
                if (request.RawUrl == "/look_at") {
                    if (!TryParseBody(bytes, out action.Target)) return (400, null);
                } else if (!TryInput(request.RawUrl, bytes, out action.Binding, out action.Axis, out action.Argument)) return (400, null);
                if (stopped || !action.Connected) return (503, null);
                if (permission != grant) return (403, null);
                command = action;
                while (!action.Task.IsCompleted && !stopped && action.Clock.ElapsedMilliseconds < 5250) {
                    if (!action.Connected) return (503, null);
                    await Task.WhenAny(action.Task, Task.Delay(20)).ConfigureAwait(false);
                }
                if (action.Task.IsCompleted && action.BadSlot) return (400, null);
                return action.Task.IsCompleted && action.Task.Result != null ? (200, action.Task.Result) : (503, null);
            } finally {
                command = null;
                Interlocked.Exchange(ref busy, 0);
            }
        }

        private static bool PhysicalAxis => Input.GetAxisRaw("Horizontal") != 0 || Input.GetAxisRaw("Vertical") != 0
            || Input.GetAxisRaw("Mouse X") != 0 || Input.GetAxisRaw("Mouse Y") != 0 || Input.GetAxisRaw("Mouse ScrollWheel") != 0;

        private static readonly KeyCode[] Keys = (KeyCode[])Enum.GetValues(typeof(KeyCode));

        private void PollControl() {
            if (heldPlace != command) CancelPlace();
            axes = 0;
            if (permission != null) {
                if (Input.anyKeyDown || Input.anyKey || PhysicalAxis) DisableControl();
                return;
            }
            if (!arming && !Input.GetKeyDown(ControlKey)) return;
            arming = false;
            if (!Application.isFocused || PhysicalAxis) return;
            // A chord stays rejected even if its modifier is released before the control key.
            foreach (KeyCode key in Keys) {
                if (key != ControlKey && key != KeyCode.None
                    && (Input.GetKey(key) || Input.GetKeyDown(key) || Input.GetKeyUp(key))) return;
            }
            if (Input.GetKey(ControlKey)) { arming = true; return; }
            if (!Input.anyKey && Input.GetKeyUp(ControlKey)) permission = new object();
        }

        private void CancelPlace() {
            var held = heldPlace;
            if (held == null) return;
            heldPlace = null;
            // A normal Up can launch a projectile. Aborting must only reset item state.
            try {
                if (held.Release.cancelHold != null) held.Release.cancelHold();
                else if (held.Release.Binding == "Place") held.Release.action(0); // Structure unlock.
            } catch (Exception) { Debug.LogWarning("MCP could not clear item hold."); }
        }

        private void DisableControl() {
            permission = null;
            CancelPlace();
            arming = false;
            axes = 0;
            var action = command;
            if (action != null) action.TrySetResult(stopped ? null : Result("cancelled"));
        }

        // Only the owner's ordinary callbacks, after key/name exclusions and context fences.
        internal static void Polled(object player, string binding, KeyCode key, float value) {
            var bridge = current;
            if (bridge?.permission == null || player != bridge.owner) return;
            if (value != 0) { bridge.DisableControl(); return; }
            bridge.axes |= (binding, key) switch {
                ("Look Vertical", KeyCode.Alpha0) => 1, ("Look Horizontal", KeyCode.Alpha1) => 2,
                ("Move Horizontal", KeyCode.Alpha3) => 4, ("Move Vertical", KeyCode.Alpha4) => 8,
                _ => 0
            };
        }

        private string Result(string status) {
            float3 position = owner.position, forward = owner.Forward;
            if (!math.all(math.isfinite(position) & math.isfinite(forward))) return null;
            static string Triple(float3 v) => FormattableString.Invariant($"[{v.x:R},{v.y:R},{v.z:R}]");
            return $"{{\"status\":\"{status}\",\"position\":{Triple(position)},\"forward\":{Triple(forward)}}}";
        }

        private bool Allowed(Command action) {
            if (action != command || action.Task.IsCompleted || stopped || permission != action.Permission || !action.Connected)
                return false;
            if (!Eligible(owner)) { Revoke(); return false; }
            if (Input.anyKeyDown || Input.anyKey || PhysicalAxis) { DisableControl(); return false; }
            if (action.Clock.ElapsedMilliseconds >= 5000) action.Status = "timeout";
            return action.Status == null;
        }

        // Only the active simulation consumer may start the hold. Its finally block
        // releases through the same SetInput callback before returning to the game.
        internal static Action<float> PressMove(BehaviorEntity.Animal player, string layer) {
            var bridge = current;
            var action = bridge?.command;
            if (action == null || action.Axis == 0 || !action.Ready || player != bridge.owner
                || !bridge.Allowed(action)) return null;
            if (action.Hold.Expired(action.Clock.ElapsedMilliseconds)) return null;
            if (InputPoller.PeekTop(layer) == null) { action.Status = "blocked"; return null; }
            var pressed = InputPoller.Dispatch(player, action.Binding, action.Axis, action.Hold.Started);
            if (pressed.action == null) { action.Status = "blocked"; return null; }
            action.Hold.Consume(action.Clock.ElapsedMilliseconds, action.Argument);
            return pressed.action;
        }

        private bool SamePlacement(Command action, long now) {
            if (!owner.Is(out PlayerInventoriesBehavior inventory) || inventory.Primary?.Info == null) return false;
            var selected = inventory.Selected;
            if (!action.Ready) {
                action.Slot = inventory.SelectedIndex;
                action.Selected = selected;
                action.ItemIndex = selected?.Index ?? -1;
                return true;
            }
            if (inventory.SelectedIndex != action.Slot || !ReferenceEquals(selected, action.Selected)
                || (selected?.Index ?? -1) != action.ItemIndex) return false;
            if (!ReferenceEquals(InputPoller.PlaceRelease(owner, action.Press.Binding).action, action.Release.action))
                return false;
            // Repeats check the effective handler inside Dispatch. Expiry must also
            // reject a changed handler before an Up could fire a bow or cast a line.
            if (!action.Hold.Expired(now) || action.Release.action == null) return true;
            var current = InputPoller.CurrentPlace(owner);
            return current.Binding == action.Press.Binding && ReferenceEquals(current.action, action.Press.action);
        }

        internal static void DispatchInput() {
            var bridge = current;
            var action = bridge?.command;
            if (bridge == null) return;
            if (bridge.heldPlace != null && bridge.heldPlace != action) bridge.CancelPlace();
            if (action?.Binding == null) return;
            if (!bridge.Allowed(action)) { bridge.CancelPlace(); return; }
            try {
                string binding = action.Binding;
                if (binding == "Hotbar") {
                    if (!bridge.owner.Is(out PlayerInventoriesBehavior inventory) || inventory.Primary?.Info == null) {
                        action.Status = "unsupported";
                        return;
                    }
                    int index = action.Argument;
                    if (index >= inventory.settings.PrimarySlotCount || index >= inventory.Primary.Info.Length) {
                        action.BadSlot = true;
                        action.TrySetResult(null);
                        return;
                    }
                    binding += (index + 1).ToString(CultureInfo.InvariantCulture);
                }
                long now = action.Clock.ElapsedMilliseconds;
                bool timedPlace = binding == "Place" && action.Argument > 0;
                if (binding == "Place" && !bridge.SamePlacement(action, now)) {
                    bridge.CancelPlace();
                    action.Status = "blocked";
                    return;
                }
                if (action.Hold.Expired(now)) {
                    bridge.heldPlace = null;
                    action.Release.action?.Invoke(0);
                    action.Status = "completed";
                    return;
                }
                if (action.Axis != 0) {
                    if ((bridge.axes & 12) != 12) action.Status = "blocked";
                    else action.Ready = true;
                    return;
                }
                PlayerInteractionBehavior placement = null;
                if (binding == "Place" && bridge.owner.Is(out placement))
                    placement.OnPlacementDepleted = action.PlacementDepleted;
                ActionBind dispatched;
                try { dispatched = InputPoller.Dispatch(bridge.owner, binding, 0, action.Ready, action.Press); }
                finally { if (placement != null) placement.OnPlacementDepleted = null; }
                if (action.Status == "item_depleted") return;
                if (dispatched.Binding == null) {
                    bridge.CancelPlace();
                    action.Status = "blocked";
                    return;
                }
                if (binding == "Place" && !action.Ready) {
                    action.Press = dispatched;
                    action.Release = InputPoller.PlaceRelease(bridge.owner, dispatched.Binding);
                    if (action.Argument == 0) action.Release.action?.Invoke(0);
                    else if (action.Release.action != null) bridge.heldPlace = action;
                }
                if (binding == "Remove" || timedPlace)
                    action.Hold.Consume(now, action.Argument);
                else action.Status = "completed";
                action.Ready = true;
            } catch (Exception) { bridge.DisableControl(); }
        }

        private void PublishControl() {
            var action = command;
            if (action == null || action.Task.IsCompleted) return;
            try {
                if (action.Permission != permission) action.Status = "cancelled";
                if (Allowed(action) && action.Binding == null) {
                    if (axes != 15) action.Status = "blocked";
                    else {
                        float3 delta = action.Target - owner.head;
                        if (!(math.length(delta) > .001f)) action.Status = "unsupported";
                        else if (math.dot(math.normalize(delta), owner.Forward) >= .99996f) action.Status = "completed";
                    }
                    action.Ready = true;
                }
                if (action.Status != null && !action.Task.IsCompleted) {
                    CancelPlace();
                    action.TrySetResult(Result(action.Status));
                }
            } catch (Exception) { DisableControl(); }
        }

        internal static bool TryLook(BehaviorEntity.Animal player, float sensitivity, out float2 axes) {
            axes = default;
            var bridge = current;
            var action = bridge?.command;
            if (action == null || !action.Ready || action.Binding != null || player != bridge.owner
                || bridge.axes != 15 || !bridge.Allowed(action)) return false;
            float3 delta = action.Target - player.head, f = player.Forward;
            if (!(sensitivity > 0 && math.isfinite(sensitivity)) || !(math.length(delta) > .001f)) {
                action.Status = "unsupported";
                return false;
            }
            axes = LookAxes(f, player.Right, delta, sensitivity);
            return math.all(math.isfinite(axes));
        }

        internal static float2 LookAxes(float3 forward, float3 right, float3 delta, float sensitivity) {
            float yaw = math.atan2(math.dot(right.xz, delta.xz), math.dot(new float2(-right.z, right.x), delta.xz));
            float pitch = math.atan2(delta.y, math.length(delta.xz)) - math.atan2(forward.y, math.length(forward.xz));
            return math.clamp(math.degrees(new float2(pitch, yaw)), -8f, 8f) / sensitivity;
        }
    }
}
