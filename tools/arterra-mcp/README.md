# Arterra MCP — offline perception and opt-in control

Supported target: macOS, Unity Mono. Adapter tests simulate Unity. Linux permissions are unverified; Windows is unsupported. Control requires Mono’s known `HttpListener` socket layout to detect disconnects. Other layouts fail closed (HTTP 503); reads do not require socket access.

Requires Node.js 22+ and npm. Run as the same local user as Unity. From the repository root:

```sh
cd tools/arterra-mcp
npm ci
npm test
```

The test builds the adapter, starts it via stdio with a temporary home, and uses a mock Unity server. Port 47831 must be free (disable any live grant first). To build without testing use `npm run build`.

**Updating Pi:** revoke any active grant first. After updating the Unity bridge and adapter, run `npm --prefix tools/arterra-mcp run build` from the repository root (`npm ci` in the adapter directory first if dependencies changed). In Pi, use `/mcp reconnect arterra` to restart the stdio process and `/mcp` to verify its tools. Use `/reload` if the MCP configuration changed. Rebuilding alone does not update a running adapter.

Configure your MCP client with an absolute path, for example:

```json
{
  "mcpServers": {
    "arterra": {
      "command": "node",
      "args": ["/absolute/path/to/Arterra/tools/arterra-mcp/dist/index.js"]
    }
  }
}
```

## Tools

- `observe()` returns `position`, `eye`, `forward`, up to 25 terrain `surfaces` within 12 grid units, up to 32 distinct verified `entities` in the camera’s field of view, and `perception`. Each entity has an opaque `id` stable for that animal within the Unity process, registry `name`, visible hit `position` (not its center), and `distance`. Empty arrays are valid.
- `inspect({"position":[-1,3.5,5.25]})` checks one point against the current view. It returns `{"surface":null}` for hidden, uncertain, or otherwise unconfirmed points, without explaining why. An invalid request or denied grant is a tool error, not a hidden result.

- `get_inventory({})` reads the live `hotbar` and `backpack` in slot order (defaults 5 and 30, adapter cap 256 each). Inventory replies are limited to 512 KiB of UTF-8 JSON including escapes, with at most 128 UTF-16 code units per item name. `selected_index` is zero-based in the hotbar. Empty slots are `null`; each stack has the HUD registry `name`, integer `amount_raw`, positive integer `unit_size`, and unrounded `amount = amount_raw / unit_size`.

Use finite grid-space `[x,y,z]` triples, where Y is elevation. A surface has `position`, `distance`, `material` (string or null), and `slope` (degrees from horizontal or null). Distances are in grid units from the eye. Unity determines visibility. All three tools are read-only. No tool captures screenshots.

`perception.status` describes the effective `entity_range` in grid units:
- `normal`: 48. `limited`: 1–47, for example a short camera far plane, incomplete distant terrain data or mild dizziness. Mild active dizziness (strength 0–0.65) allows only nearby entity hits (at most 12 units), with `surfaces: []`. During **any** active dizziness, `inspect` returns `{"surface":null}`.
- `night`, `visual_effect` (blindness, nausea or stronger dizziness), `camera_mismatch`, `terrain_not_ready` or `unavailable`: zero. The pose is still returned.

If Unity cannot verify distant render coverage, it can fall back to 12 units only with verified nearby coverage. Otherwise it returns no entities (`terrain_not_ready`, range zero); terrain samples may still be present. `truncated` means a 33rd distinct visible animal was verified, never a hidden count. Even normal, untruncated results can miss animals due to occlusion, unsupported meshes or sampling budgets. This is not a 360° scan. `inspect` checks terrain only; it cannot identify animals. Update the Unity bridge and adapter together: older observations without metadata are rejected rather than inventing IDs or visibility.

**Perception demo:** use clear outdoor daylight. Visibility is geometric, not pixel-equivalent. Lighting, fog, and foliage can obscure objects on screen that the geometry checks still report.

## Optional control

- **F9** grants read-only access. While granted, **F9** revokes all access.
- With the game focused and read access active, release other keys, keep the mouse still, then press and release **F12** without Command, Option, Control, or Shift. Mac media-key layouts may require **Fn/Globe + F12**. Check the in-game control banner.
- **Takeover:** a key, mouse button, movement, or scrolling detected by Unity cancels the action and returns to read-only. Use F12 again to re-enable control.
- **Handoff:** arrange a delayed first action before switching to Unity so you can press F12 and leave the game focused, hands off. Focus loss alone does not revoke control, but clicking or switching apps with a shortcut can trigger takeover.

**Use a disposable offline save.** These inputs control the real player. You can fall, take damage, hurt other entities, spend items and change saved terrain. There is no automatic navigation, fall protection or undo.

- `look_at({"position":[-1,3.5,5.25]})` turns toward a grid point.
- `move({"direction":"forward","duration_ms":250})` holds one player-relative direction: `forward`, `backward`, `left` or `right`. This specifies time, not distance.
- `jump({})` presses Jump once. `attack({})` presses Attack once.
- `mine({"duration_ms":300})` holds Remove. The selected item may redirect Remove to a weapon swing, bucket fill or tool action instead of mining. Move and mine require integer durations from 1 through 2000 ms.
- `place({})` taps Place once. Supply an integer duration from 1 through 2000 ms to hold instead, e.g. `place({"duration_ms":350})`. The selected item may redirect Place instead of placing terrain. Only `place` can return `item_depleted`: ordinary terrain placement spent the last of that exact selected stack, ending the tap or hold. This does not imply the whole inventory is empty or confirm a visible change.
- `select_slot({"index":0})` selects a zero-based hotbar slot. Unity checks the nonnegative integer against the current hotbar.

Normal game rules, selection, aim and reach determine effects. No raw key or OS input is exposed. All actions return `status`, actual `position` and actual `forward`. **`completed` means input was dispatched and released**, not that movement, damage, collection or placement succeeded. Other shared statuses are `blocked`, `unsafe`, `not_visible`, `unsupported`, `timeout` and `cancelled`. Only one action can run at once. Unity has a five-second deadline; the adapter stops waiting after seven seconds. Cancelling the MCP call disconnects the HTTP request. After a sent action, a transport failure or HTTP 503 leaves the outcome unknown. Check pose with `observe()` and verify item effects separately in game. Never retry automatically.

## Live smoke test

1. Start the MCP client and connect to the adapter **before** granting access. It creates `~/.arterra-mcp/` (0700 on Unix). If Unity reports the directory is missing, start or restart the adapter and retry the grant with F9. Confirm only the ten tools above are listed and all report no grant before F9.
2. Load a disposable offline world in an Arterra build with the bridge. Switch to first person and press F9 once. With the terminal focused, call `observe()` with no arguments. Expect `position`, `eye`, and `forward` as finite grid-space [x,y,z] triples, Y up. Move or turn manually and call again to verify the pose changes. Compare `get_inventory({})` with the HUD, including selection and empty slots.
3. Look at exposed sloping ground and call `observe()`. Check the samples' elevations and any reported slopes against the terrain.
4. Face a solid terrain wall. Call `observe()` and pass a wall sample's `position` to `inspect` without moving. Expect the visible wall surface. Inspect a point well behind the wall along the same sightline; expect `{"surface":null}`.
5. With F9 only, confirm actions fail as read-only. On open level ground, arrange a short `move` after F12 approval. Compare the returned pose with `observe()`. Take over during another move and verify input stops. Press F9 to revoke, verify access fails, then press F9 again for read-only access.
6. Switch to either third-person mode. This revokes access. Return to first person, verify `observe()` still fails, then press F9 to grant access again.
7. Pause the game. Pausing revokes access automatically. Confirm `observe()` fails while paused and after returning to play. Press F9 to grant fresh access and confirm observation works without restarting the adapter. Press F9 again to revoke before exiting.

Unity writes a fresh token per grant and removes it on revoke. Never paste it into client settings or logs. Each call rereads the file and sends one bearer-authenticated request only to `http://127.0.0.1:47831`, without redirects or retries. Reads use GET `/observe`, `/get_inventory` or `/inspect?x=…&y=…&z=…` with a three-second deadline. Actions POST the exact argument object as `application/json` to the matching path (e.g. `/jump` receives `{}`). HTTP errors mean malformed request (400), rejected grant (401), read-only access (403), busy (409), or unavailable (503). Use a trusted local machine: loopback HTTP does not authenticate the listener.
