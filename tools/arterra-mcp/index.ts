import { chmod, lstat, mkdir, readFile } from 'node:fs/promises';
import { request } from 'node:http';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { z } from 'zod';

const directory = join(homedir(), '.arterra-mcp');
await mkdir(directory, { recursive: true, mode: 0o700 });
const info = await lstat(directory);
if (!info.isDirectory() || (process.getuid && info.uid !== process.getuid())) {
  throw new Error('Expected a user-owned .arterra-mcp directory');
}
if (process.platform !== 'win32') await chmod(directory, 0o700);

const triple = z.tuple([z.number(), z.number(), z.number()]);
const distance = z.number().nonnegative();
const surface = z.strictObject({
  position: triple, distance, material: z.string().nullable(), slope: z.number().nullable(),
});
const entity = z.strictObject({
  id: z.string().min(1).max(128).regex(/^\S+$/),
  name: z.string().min(1).max(64).refine(name => name.length <= 64 && name.trim() !== ''),
  position: triple, distance: distance.positive(),
});
const perception = z.strictObject({
  status: z.enum(['normal', 'limited', 'night', 'visual_effect', 'camera_mismatch', 'terrain_not_ready', 'unavailable']),
  entity_range: distance.int().max(48), truncated: z.boolean(),
}).refine(({ status, entity_range }) => {
  if (status === 'normal') return entity_range === 48;
  if (status === 'limited') return entity_range > 0 && entity_range < 48;
  return entity_range === 0;
});
const observation = z.strictObject({
  position: triple, eye: triple, forward: triple, perception,
  surfaces: z.array(surface).max(25), entities: z.array(entity).max(32),
}).refine(({ entities, perception }) =>
  new Set(entities.map(e => e.id)).size === entities.length &&
  entities.every(e => e.distance <= perception.entity_range) &&
  (!perception.truncated || entities.length === 32));
const inspection = z.strictObject({ surface: surface.nullable() });
const stack = z.strictObject({
  name: z.string().min(1).max(128).refine(name => name.length <= 128),
  amount: z.number().nonnegative(),
  amount_raw: z.number().int().nonnegative(), unit_size: z.number().int().positive(),
}).refine(item => item.amount === item.amount_raw / item.unit_size);
const slots = z.array(stack.nullable()).max(256);
const inventory = z.strictObject({
  selected_index: z.number().int().nonnegative(), hotbar: slots.min(1), backpack: slots,
}).refine(snapshot => snapshot.selected_index < snapshot.hotbar.length);
const target = z.strictObject({ position: triple });
const empty = z.strictObject({});
const duration_ms = z.number().int().min(1).max(2000);
const movement = z.strictObject({ direction: z.enum(['forward', 'backward', 'left', 'right']), duration_ms });
const mining = z.strictObject({ duration_ms });
const placement = mining.partial();
const slot = z.strictObject({ index: z.number().int().nonnegative() });
type Action = z.infer<typeof target | typeof empty | typeof movement | typeof mining | typeof placement | typeof slot>;
const outcome = z.strictObject({
  status: z.enum(['completed', 'blocked', 'unsafe', 'not_visible', 'unsupported', 'timeout', 'cancelled']),
  position: triple, forward: triple,
});
const placementOutcome = outcome.extend({ status: outcome.shape.status.or(z.literal('item_depleted')) });
const server = new McpServer({ name: 'arterra', version: '0.1.0' });

function failure(text: string) {
  return { isError: true, content: [{ type: 'text' as const, text }] };
}

async function query(path: string, schema: z.ZodObject,
                     cancel: AbortSignal, action?: Action) {
  const timeout = AbortSignal.timeout(action ? 7000 : 3000);
  const signal = AbortSignal.any([cancel, timeout]);
  let actionSent = false;
  const uncertain = (message: string) => failure(actionSent
    ? `${message} Action outcome unknown. Check the current pose with observe() before retrying. Verify item effects separately in game.`
    : message);
  try {
    const token = await readFile(join(directory, 'token'), { encoding: 'utf8', signal }).catch(() => '');
    signal.throwIfAborted();
    if (!/^[0-9a-f]{64}$/.test(token)) return failure('No valid grant. Press F9 in an offline world.');

    // Direct HTTP only: never follow redirects or forward credentials via a proxy.
    const response = await new Promise<import('node:http').IncomingMessage>((resolve, reject) => {
      const req = request(`http://127.0.0.1:47831/${path}`, {
        agent: false, signal, method: action ? 'POST' : 'GET', headers: { Authorization: `Bearer ${token}` },
      }, resolve).on('error', reject);
      if (action) {
        req.setHeader('Content-Type', 'application/json');
        req.once('finish', () => { actionSent = true; });
      }
      req.end(JSON.stringify(action));
    });
    if (response.statusCode !== 200) {
      response.destroy();
      if (response.statusCode === 400) return failure('Malformed request (HTTP 400).');
      if (response.statusCode === 401) return failure('Grant rejected. Renew access in Unity.');
      if (response.statusCode === 403) return failure('Read-only grant. Control requires separate in-game approval.');
      if (response.statusCode === 409) return failure('Busy: another action is active.');
      return uncertain(`Unity unavailable (HTTP ${response.statusCode}).`);
    }
    let body = '';
    let remaining = schema === inventory ? 512 * 1024 : 32768;
    response.setEncoding('utf8');
    for await (const chunk of response) {
      remaining -= schema === inventory ? Buffer.byteLength(chunk) : chunk.length;
      if (remaining < 0) return uncertain('Oversized Unity response.');
      body += chunk;
    }
    const data = JSON.parse(body);
    if (schema === observation && data?.entities && data.perception === undefined) {
      return failure('Missing perception metadata. Update the Unity bridge and adapter together.');
    }
    const result = schema.safeParse(data);
    if (!result.success) return uncertain('Invalid Unity response.');
    return { structuredContent: result.data, content: [{ type: 'text' as const, text: JSON.stringify(result.data) }] };
  } catch (error) {
    if (timeout.aborted) return uncertain('Request timed out.');
    if (cancel.aborted) return uncertain('Request cancelled.');
    if (error instanceof SyntaxError) return uncertain('Invalid Unity JSON.');
    return uncertain('Unity unavailable. Check offline access.');
  }
}

server.registerTool('observe', {
  description: 'Read pose, up to 25 terrain samples within 12 units, and up to 32 verified entities in camera view. Entity IDs are process-local; positions are visible hits, not centers. Check perception.status, entity_range (up to 48) and truncated. Mild dizziness permits only entity hits within 12 units, not terrain. Unverified render coverage reduces or disables entity detection. Even normal, untruncated results can miss animals. Grid [x,y,z], Y up; distances from eye, slope in degrees from horizontal.',
  inputSchema: empty,
  outputSchema: observation,
  annotations: { readOnlyHint: true },
}, (_, context) => query('observe', observation, context.signal));

server.registerTool('inspect', {
  description: 'Check a grid [x,y,z] point for a visible surface. Returns surface: null during any active dizziness or if not visible or uncertain.',
  inputSchema: target,
  outputSchema: inspection,
  annotations: { readOnlyHint: true },
}, ({ position: [x, y, z] }, context) => {
  const params = new URLSearchParams({ x: String(x), y: String(y), z: String(z) });
  return query(`inspect?${params}`, inspection, context.signal);
});

server.registerTool('get_inventory', {
  description: 'Read the zero-based selected_index and ordered hotbar and backpack. Empty slots are null; amount is amount_raw divided by unit_size.',
  inputSchema: empty,
  outputSchema: inventory,
  annotations: { readOnlyHint: true },
}, (_, context) => query('get_inventory', inventory, context.signal));

for (const [name, inputSchema, description] of [
  ['look_at', target, 'Turn toward a grid point [x,y,z].'],
  ['move', movement, 'Hold a player-relative direction for 1–2000 ms. No navigation or fall protection.'],
  ['jump', empty, 'Press jump once.'],
  ['attack', empty, 'Press Attack once.'],
  ['mine', mining, 'Hold Remove for 1–2000 ms. The selected item may redirect it to a weapon swing, bucket fill or tool action instead of mining.'],
  ['place', placement, 'Tap Place once if duration_ms is omitted, or hold for 1–2000 ms. The selected item may redirect this input. item_depleted means terrain placement spent the last of this selected stack, not all inventory or proof of visible placement.'],
  ['select_slot', slot, 'Select a zero-based hotbar index. Unity checks slot bounds.'],
] as const) {
  const outputSchema = name === 'place' ? placementOutcome : outcome;
  server.registerTool(name, {
    description: `${description} Requires in-game control approval. Completed means input dispatched and released, not proof of effect. Returns actual position and facing. Do not automatically retry.`,
    inputSchema,
    outputSchema,
    annotations: { readOnlyHint: false, idempotentHint: false },
  }, (args: Action, { signal }: { signal: AbortSignal }) => query(name, outputSchema, signal, args));
}

await server.connect(new StdioServerTransport());
