# Arterra MCP: play the local character

**Decision: ordinary gameplay inputs, not navigation.** The adapter exposes bounded, player-relative movement and interaction. This supersedes the waypoint and distance-based walking proposals (`move_to` and `move_forward`), predictive terrain guards, automatic mining by coordinate and inventory-delta reporting. No route planner, fall prevention or automatic aiming for interactions. See [adapter setup and smoke tests](../tools/arterra-mcp/README.md). Live gameplay acceptance remains separate from mock transport tests.

The user explicitly grants control in game and can revoke it immediately. Time keeps running between calls. The agent gets structured observations, not screenshots, hidden map data or extra abilities. Start in first person, on foot, in a disposable local world. Actions change the real save.

## Interface

`MCP client → TypeScript stdio adapter → authenticated loopback HTTP → Unity player controller`

Keep the adapter responsible for MCP schemas, transport and cancellation. Unity owns visibility, input, action deadlines and outcomes. No game rules in TypeScript. Use the grid-space coordinates used by terrain queries throughout; return `[x, y, z]`, Y up, with player position, eye position and forward vector. Do not mix in Unity render coordinates.

| Tool | Contract |
| --- | --- |
| `observe()` | Current pose, up to 25 terrain samples within 12 grid units, up to 32 distinct camera-visible entities and `perception` metadata. |
| `inspect({position})` | Return the confirmed visible surface or `{surface:null}` for hidden or uncertain points. |
| `get_inventory({})` | F9 read-only authenticated GET `/get_inventory`; ordered `hotbar` and `backpack` plus the zero-based `selected_index` in the live hotbar. |
| `look_at({position})` | Turn toward a grid point without confirming hidden target details. |
| `move({direction,duration_ms})` | Hold one player-relative direction: forward, backward, left or right. No destination, visibility requirement or automatic braking. |
| `jump({})` | Request one jump. |
| `attack({})` | Press Attack once. |
| `mine({duration_ms})` | Hold Remove. The selected item may redirect it to a weapon swing, bucket fill or tool action instead of mining. |
| `place({})` or `place({duration_ms})` | Tap Place once when omitted; otherwise hold for the specified duration. The selected item may redirect Place instead of placing terrain. |
| `select_slot({index})` | Select a nonnegative zero-based integer slot; Unity checks the hotbar bounds. |

`place` alone can end with `item_depleted` and the usual pose. It means ordinary terrain placement spent the last of the exact selected stack during a tap or hold, not that the player has no other stacks or that the change is visible.

Durations are integers from 1 to 2000 ms. Each action is an authenticated JSON POST to the matching path with exactly the listed arguments. Unity returns `{status,position,forward}`. **Completed means input was dispatched and released, not that the intended effect occurred.** The player can fall or be injured. Attacks, item use and terrain changes can affect the real save. There is no rollback.

One active action, no backlog of movement commands. Return `busy` on conflict. Let the MCP call await completion asynchronously while Unity continues ticking. Include the observed result even on partial progress. A timeout or HTTP 503 after sending an action leaves the outcome unknown. Check pose with `observe()` and verify item effects separately in game. Never automatically retry a mutation. No arbitrary input, code execution, teleport, direct map writes or save management tools.

## Integration findings and decisions

Paths below are relative to `Assets/Scripts/`.

### 1. Player control: use the normal input dispatch

`Utility/Interaction/KeyBind.cs` → `InputPoller.AnswerKeyBinds` orders bindings, checks context fences and applies exclusions. Introduce a narrow source of held/axis values for the approved gameplay bindings there, before callbacks fire. Keep menus and takeover on physical input. Do not synthesize OS keystrokes. Preserve press/release and consumption semantics, including key-based exclusions: matching a binding name alone is insufficient.

- `Data/Player/Behaviours/PlayerMovementBehavior.cs`: `BindCommonInput` feeds private `SetInput`; simulation consumes player-relative movement through the current movement pattern. Use ordinary directional and jump input, not transform writes. Explicitly clear held axes on stop, even if a menu fence prevents normal polling.
- `PlayerCameraBehavior.cs` in the same directory: `LookX`/`LookY` feed perspective-specific deltas. First person applies pitch limits and optional smoothing. Check actual facing before mining; test both axes and smoothing rather than assuming a requested rotation completed.
- `PlayerInteractionBehavior.cs` binds `Remove` to `Apply_RemoveTerrain`, but `Data/Items/ToolItemAuthoring.cs` can suppress that binding and issue `Apply_ToolRemove`. Buckets and weapons also bind `Remove`. **Do not raise the bare-hand event directly.** Route through ordinary gameplay bindings so held items, exclusions, reach and current aim determine actual effects. Do not force a particular target or infer success from dispatch.
- `Data/Player/PlayerHandler.cs` exposes `Inventory`. Validate slot selection against the live hotbar. Use live capacities (defaults 5 hotbar and 30 backpack, adapter cap 256 each). Inventory replies are limited to 512 KiB of UTF-8 JSON including escapes, with at most 128 UTF-16 code units per item name. Preserve empty slots as `null`. Return each stack’s HUD registry `name`, integer `amount_raw`, positive integer `unit_size` and unrounded `amount = amount_raw / unit_size`. A snapshot is not a reward report.

### 2. Perception: terrain samples and camera-visible entities

Entity detection covers only the current camera field of view, independently of the 25 terrain rays. Return `{id,name,position,distance}` for verified visible animals. `id` is a process-local pseudonym, not a save identifier. Do not correlate it across restarts. `name` is a registry label of at most 64 UTF-16 code units. The position is a visible hit, not the center, and distance is measured from the eye. `inspect` remains a terrain-only check within 12 grid units.

`perception.status` and integer `entity_range`: `normal` means 48 grid units; `limited` means 1–47. The camera far plane can shorten range. Mild active dizziness (strength 0–0.65 inclusive) permits entity hits only, at most 12 units away: `surfaces` is empty and `inspect` returns `{"surface":null}`. All active dizziness suppresses both terrain queries. Stronger dizziness, blindness or nausea suppress scene samples (`visual_effect`). Other gates are `night` (outside day progress 0.05–0.45), `camera_mismatch`, `terrain_not_ready` and `unavailable`. All gated statuses report zero entity range.

Entity detection requires verified local render coverage across the range, including guard cells. Incomplete distant coverage permits a 12-unit fallback only if nearby coverage is verified. Otherwise entity detection fails closed (`terrain_not_ready`, range zero), independently of terrain samples already collected.

`truncated` is true only after verification of a 33rd distinct visible animal. Normal range and no truncation do not guarantee complete detection: unsupported or occluded geometry, finite mesh probes and workload limits can leave animals unreported. Never report hidden counts or infer absence from an empty list. Deploy matching Unity and adapter builds; do not synthesize missing IDs or metadata.

`PlayerInteractionBehavior.RayTestSolid` casts from `entity.head` along `entity.Forward` using `Utility/Terraform.cs` → `Terraforming.RayCastTerrain` and a viscosity callback. Reuse the underlying directional cast for a small fan inside the first-person view. Keep sight distance separate from interaction reach. Use the normal interaction test again at execution time.

`WorldManagement/CPUMapManager.cs` → `SampleMap` can return `MapData.Null` for missing data. Reject uncertain rays before interpreting density or material. A hit is a continuous intersection, not necessarily a solid integer cell. Validate material selection against exposed surfaces, especially at mixed-material edges. Never report neighboring buried cells. Treat intervening liquid or entities conservatively; the solid ray alone does not model those, fog, darkness or all rendered occlusion. Limit the initial demo to clear daylight and dry terrain. Verify occlusion before claiming visual parity; omit uncertain samples rather than reveal hidden terrain. No entity census or unrestricted coordinate lookup.

### 3. Movement is not navigation

Normal game physics and collision apply. Do not probe distant terrain, predict hazards, steer around obstacles, teleport or enforce a daylight condition. The agent chooses the next input after checking the result. End held input on completion, cancellation, disconnect, takeover, deadline or loss of eligibility. Releasing input does not cancel momentum or a fall.

### 4. Threading and local access

`ArterraRuntime.cs` uses ordinary `Queue` collections for update subscribers and a `LinkedList` for `EventTaskQueue`. Do not mutate these from HTTP callbacks. `PlayerHandler.Initialize` already registers main-thread update and fixed-update tasks.

- Bind only to `127.0.0.1` after explicit opt-in. Require a fresh per-grant bearer token shared privately with the adapter, never passed in tool arguments or logs. Reject browser origins, unexpected hosts, oversized bodies, unknown commands and non-finite/out-of-range coordinates. Validate again against live state in Unity.
- A listener may parse requests and place immutable commands in a bounded thread-safe inbox. Drain on the main thread before input polling. Read game state there and return copied values only. Never block a frame waiting for HTTP or the model.
- Use real-time deadlines and a cancellation signal independent of the inbox. Cancel on client cancellation or disconnect; enforce a local deadline even if disconnect detection fails. Keep the takeover check ahead of agent input and independent of network availability.

### 5. World lifecycle and terminal focus

- **Focus:** `ProjectSettings/ProjectSettings.asset` sets `runInBackground: 0`. Temporarily enable `Application.runInBackground` while control is granted and restore its previous value on release. Coordinate with `Network/NetworkManager.cs`, which also changes it when hosting. Verify in a standalone build with the terminal focused; editor behavior is not sufficient.
- **Eligibility:** require a local world, multiplayer disabled, no hosting/joining or live session, startup complete, `PlayerHandler.active` and an active owned player. `NetworkManager.IsActingServer` includes hosts, so it is not an offline check. Revoke before enabling multiplayer, not just when a session ID appears.
- **Takeover:** F9 grants read-only access or revokes the active grant. With an existing grant, press and release F12 alone in the focused game to enable control. Physical input cancels the action and drops back to read-only before further agent input. Respect pause and UI fences (`Visual/UIController/GameUI/PauseHandler.cs`). Never resume stale actions after menu close, death, respawn or player replacement. Require fresh opt-in after revocation.
- **Saving and exit:** leave ordinary saves to the game. Do not persist commands, tokens or controller state. Stop accepting work at the start of `TerrainGeneration/GenerationPreset.cs` → `SystemProtocol.ShutdownAll`, before asynchronous teardown and terrain disposal. `PlayerHandler.Release` disposes visuals and calls `SaveAll`; waiting until then is too late. Invalidate the grant and fail outstanding calls so no old request can affect a new world.

## Acceptance checks

Use a disposable offline save. Do not treat a mocked HTTP response as evidence of game effects.

1. **Connectivity:** test both permissions and revocation. Confirm simulation advances with terminal focus, bad tokens fail, and loading, hosting and shutdown disallow access. Reopen the world and verify the old token fails.
2. **Perception:** test `observe` and `inspect`. Compare against the in-game view. Put stone behind a wall, then remove the hidden stone: responses must not distinguish the two cases. Check chunk edges, liquids and mixed materials. Measure frame cost before increasing ray count.
3. **Control:** compare looking, all four movement directions and jumping with physical input. Check duration limits, simultaneous calls, takeover, pause, client disconnect, world exit and fresh grants. Verify no stuck input or replay.
4. **Interaction:** compare attack, mining, tapped and held placement, and slot selection against manual play with different selections. Check invalid slots, reach, item consumption, takeover mid-hold and effects on the save. Verify results independently of the returned status.

No screenshots, raw input, general path planner, crafting API, multiplayer, second player or headless simulation in this milestone.
