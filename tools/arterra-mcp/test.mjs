import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdtemp, rm, stat, unlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

test('perception and control over stdio with a mock Unity listener', { timeout: 20000 }, async t => {
  const home = await mkdtemp(join(tmpdir(), 'arterra-'));
  const directory = join(home, '.arterra-mcp');
  const token = join(directory, 'token');
  const unity = createServer();
  const client = new Client({ name: 'smoke', version: '1' });
  t.after(async () => {
    await client.close();
    unity.close();
    unity.closeAllConnections();
    await rm(home, { recursive: true, force: true });
  });
  const transport = new StdioClientTransport({
    command: process.execPath, args: ['dist/index.js'], env: { HOME: home, USERPROFILE: home }, stderr: 'pipe',
  });
  let logs = '';
  transport.stderr.on('data', chunk => { logs += chunk; });
  await client.connect(transport);
  const { tools } = await client.listTools();
  const position = [-1, 3.5, 5.25];
  const actions = {
    look_at: { position }, move: { direction: 'forward', duration_ms: 1 }, jump: {},
    attack: {}, mine: { duration_ms: 2000 }, place: {}, select_slot: { index: 0 },
  };
  assert.deepEqual(tools.map(tool => tool.name), ['observe', 'inspect', 'get_inventory', ...Object.keys(actions)]);
  for (const tool of tools) assert.equal(tool.annotations.readOnlyHint, !(tool.name in actions));
  if (process.platform !== 'win32') assert.equal((await stat(directory)).mode & 0o777, 0o700);
  const observe = () => client.callTool({ name: 'observe', arguments: {} });
  const inspect = (point = position) => client.callTool({ name: 'inspect', arguments: { position: point } });
  const inventory = () => client.callTool({ name: 'get_inventory', arguments: {} });
  const act = (name, signal) => client.callTool({ name, arguments: actions[name] }, undefined, { signal });
  const move = () => act('move');
  const mine = signal => act('mine', signal);
  async function expectError(pattern, call = observe, unknown = false) {
    const result = await call();
    assert.equal(result.isError, true);
    assert.match(result.content[0].text, pattern);
    assert.equal(/outcome unknown/.test(result.content[0].text), unknown);
    if (unknown) assert.match(result.content[0].text, /observe\(\).*before retrying.*Verify item effects separately/);
    assert.doesNotMatch(JSON.stringify(result), /[ab]{64}/);
  }
  await expectError(/F9/);
  await expectError(/F9/, inspect);
  await expectError(/F9/, inventory);
  for (const name of Object.keys(actions)) await expectError(/F9/, () => act(name));
  const surface = { position, distance: 2.25, material: 'Stone', slope: 90 };
  const entity = { id: Buffer.alloc(32, 251).toString('base64'), position: [-1, 3.5, 51], distance: 48, name: 'Elephant' };
  const perception = { status: 'normal', entity_range: 48, truncated: false };
  const scene = {
    position: [-1, 2, 3], eye: [-1, 3.5, 3], forward: [0, 0, 1],
    surfaces: [surface, { ...surface, material: null, slope: null }], entities: [entity], perception,
  };
  let path = '/observe';
  let key = 'a'.repeat(64);
  let requests = 0;
  let status = 200;
  let body = JSON.stringify(scene);
  unity.on('request', async (req, res) => {
    requests++;
    const action = actions[path.slice(1)];
    assert.equal(req.method, action ? 'POST' : 'GET');
    assert.equal(req.url, path);
    assert.ok(req.headers.authorization === `Bearer ${key}`);
    let payload = '';
    for await (const chunk of req) payload += chunk;
    assert.equal(payload, action ? JSON.stringify(action) : '');
    if (action) {
      assert.equal(req.headers['content-type'], 'application/json');
      assert.equal(Number(req.headers['content-length']), Buffer.byteLength(payload));
    }
    if (body === undefined) return res.destroy();
    if (status === 302) res.setHeader('Location', '/redirect');
    res.writeHead(status);
    if (body === null) res.write('{');
    else res.end(body);
  });
  unity.listen(47831, '127.0.0.1');
  await once(unity, 'listening');
  await writeFile(token, key + '\n');
  await expectError(/F9/);
  assert.equal(requests, 0);
  for (key of ['a'.repeat(64), 'b'.repeat(64)]) {
    await writeFile(token, key);
    assert.deepEqual((await observe()).structuredContent, scene);
  }
  const herd = Array.from({ length: 32 }, (_, i) => ({ ...entity, id: `animal-${i}` }));
  for (const truncated of [false, true]) {
    const full = { ...scene, surfaces: Array(25).fill(surface), entities: herd, perception: { ...perception, truncated } };
    body = JSON.stringify(full);
    assert.deepEqual((await observe()).structuredContent, full);
  }
  for (const entity_range of [8, 12, 47]) {
    const limited = { ...scene, surfaces: entity_range === 12 ? [] : scene.surfaces,
      entities: [{ ...entity, distance: 7, position: [-1, 3.5, 10] }],
      perception: { status: 'limited', entity_range, truncated: false } };
    body = JSON.stringify(limited);
    assert.deepEqual((await observe()).structuredContent, limited);
  }
  for (const status of ['night', 'visual_effect', 'camera_mismatch', 'terrain_not_ready', 'unavailable']) {
    const view = { ...scene, surfaces: status === 'terrain_not_ready' ? scene.surfaces : [],
      entities: [], perception: { status, entity_range: 0, truncated: false } };
    body = JSON.stringify(view);
    assert.deepEqual((await observe()).structuredContent, view);
  }
  body = JSON.stringify({ ...scene, perception: undefined, entities: [{ ...entity, id: undefined }] });
  await expectError(/Update the Unity bridge/);
  for (const invalid of [
    { surfaces: Array(26).fill(surface) }, { entities: [...herd, { ...entity, id: 'extra' }] },
    { entities: [entity, entity] }, { entities: [{ ...entity, distance: 48.1 }] },
    { entities: [{ ...entity, distance: 0 }] }, { entities: [{ ...entity, name: 'x'.repeat(65) }] },
    ...[['limited', 0], ['limited', 48], ['limited', 12.5], ['normal', 12], ['night', 12]]
      .map(([status, entity_range]) => ({ entities: [], perception: { status, entity_range, truncated: false } })),
    ...[undefined, 42, '', ' ', 'x'.repeat(129)].map(id => ({ entities: [{ ...entity, id }] })),
    ...[{ status: 'unknown' }, { status: 'unavailable' }, { entity_range: -1 }, { entity_range: 49 },
      { entity_range: 24 }, { truncated: true }, { truncated: 'false' }, { hidden_count: 3 }]
      .map(fields => ({ perception: { ...perception, ...fields } })),
    { surfaces: [{ ...surface, slope: 'flat' }] }, { entities: [{ ...entity, distance: -1 }] },
    { entities: [{ ...entity, internalId: 1 }] }, { eye: [1, 2] },
  ]) {
    body = JSON.stringify({ ...scene, ...invalid });
    await expectError(/Invalid/);
  }
  body = JSON.stringify(scene).replace('3.5', '1e999');
  await expectError(/Invalid/);
  body = ' '.repeat(32769);
  await expectError(/Oversized/);

  path = '/get_inventory';
  const stack = { name: 'Wood:Solid', amount: 128 / 255, amount_raw: 128, unit_size: 255 };
  const snapshot = { selected_index: 4, hotbar: [null, stack, null, null, null], backpack: Array(30).fill(null) };
  const packed = Array(256).fill({ ...stack, name: '\u0001'.repeat(128) });
  const maximum = { selected_index: 255, hotbar: packed, backpack: packed };
  for (const items of [snapshot, maximum, { selected_index: 0, hotbar: [stack], backpack: [null, stack] }]) {
    body = JSON.stringify(items);
    assert.deepEqual((await inventory()).structuredContent, items);
  }
  for (const bad of [
    { selected_index: -1 }, { selected_index: 5 }, { selected_index: 1.5 }, { hotbar: [] },
    { hotbar: Array(257).fill(null) }, { backpack: Array(257).fill(null) }, { extra: true },
  ]) {
    body = JSON.stringify({ ...snapshot, ...bad });
    await expectError(/Invalid/, inventory);
  }
  body = '"' + '界'.repeat(175000) + '"';
  await expectError(/Oversized/, inventory);
  const trees = '🌳'.repeat(64);
  body = JSON.stringify({ ...snapshot, backpack: [{ ...stack, name: trees }] });
  assert.equal((await inventory()).structuredContent.backpack[0].name, trees);
  for (const bad of [
    { name: '' }, { name: 'x'.repeat(129) }, { name: trees + 'a' },
    { amount: 0.5 }, { amount_raw: 2.5 }, { unit_size: 0 }, { unit_size: 1.5 }, { id: 3 },
  ]) {
    body = JSON.stringify({ ...snapshot, backpack: [{ ...stack, ...bad }] });
    await expectError(/Invalid/, inventory);
  }
  body = JSON.stringify(snapshot).replace(String(stack.amount), '1e999');
  await expectError(/Invalid/, inventory);
  status = 401;
  await expectError(/rejected/, inventory);
  status = 200;
  const before = requests;
  await invalid('get_inventory', { index: 0 });
  for (const point of [[1, 2], [1, 2, 3, 4], ['1&y=3', 2, 3], [Infinity, 2, 3]]) {
    assert.equal((await inspect(point)).isError, true);
    assert.equal((await client.callTool({ name: 'look_at', arguments: { position: point } })).isError, true);
  }
  async function invalid(name, args) {
    assert.equal((await client.callTool({ name, arguments: args })).isError, true);
  }
  for (const [name, args] of Object.entries(actions)) await invalid(name, { ...args, key: 'W' });
  for (const duration_ms of [0, -1, 1.5, 2001, Infinity, '2', null, undefined]) {
    await invalid('move', { direction: 'forward', duration_ms });
    await invalid('mine', { duration_ms });
    if (duration_ms !== undefined) await invalid('place', { duration_ms });
  }
  for (const direction of ['up', 'W', 'Forward', undefined]) await invalid('move', { direction, duration_ms: 1 });
  for (const index of [-1, 1.5, '1', null, undefined]) await invalid('select_slot', { index });
  assert.equal(requests, before);
  path = '/inspect?x=-1&y=3.5&z=5.25';
  body = JSON.stringify({ surface });
  assert.deepEqual((await inspect()).structuredContent, { surface });
  body = JSON.stringify({ surface: null });
  const hidden = await inspect();
  assert.deepEqual(hidden.structuredContent, { surface: null });
  assert.equal(hidden.content[0].text, body);
  body = JSON.stringify({ surface: null, reason: 'behind wall' });
  await expectError(/Invalid/, inspect);
  body = key;
  status = 401;
  await expectError(/rejected/, inspect);
  status = 400;
  path = '/inspect?x=1e%2B21&y=0&z=-1e-7';
  await expectError(/400/, () => inspect([1e21, 0, -1e-7]));
  path = '/observe';
  status = 401;
  await expectError(/rejected/);
  status = 503;
  await expectError(/503/);
  status = 302;
  await expectError(/302/);
  status = 200;
  await expectError(/JSON/);
  body = null;
  await expectError(/timed out/);

  const actual = { position: [-1, 2, 4], forward: [0, 0, 1] };
  for (const name of Object.keys(actions)) {
    path = '/' + name;
    status = 403;
    await expectError(/Read-only/, () => act(name));
    status = 200;
    const outcome = { status: 'completed', ...actual };
    body = JSON.stringify(outcome);
    assert.deepEqual((await act(name)).structuredContent, outcome);
  }
  path = '/place';
  for (const duration_ms of [1, 350, 2000]) {
    actions.place = { duration_ms };
    assert.equal((await act('place')).structuredContent.status, 'completed');
  }
  status = 403;
  await expectError(/Read-only/, () => act('place'));
  status = 200;
  actions.place = {};
  assert.equal((await act('place')).structuredContent.status, 'completed');
  const depleted = { status: 'item_depleted', ...actual };
  body = JSON.stringify(depleted);
  for (const args of [{}, { duration_ms: 500 }]) {
    actions.place = args;
    assert.deepEqual((await act('place')).structuredContent, depleted);
  }
  path = '/move';
  await expectError(/Invalid/, move, true);
  body = JSON.stringify({ status: 'completed', ...actual });
  for (const direction of ['backward', 'left', 'right']) {
    actions.move = { direction, duration_ms: 2000 };
    assert.equal((await move()).structuredContent.status, 'completed');
  }
  for (const result of ['blocked', 'unsafe', 'not_visible', 'unsupported', 'timeout', 'cancelled']) {
    const outcome = { status: result, ...actual };
    body = JSON.stringify(outcome);
    assert.deepEqual((await move()).structuredContent, outcome);
  }
  for (const invalid of [{ status: 'ok' }, { forward: [0] }, { position: null }, { hidden: true }]) {
    body = JSON.stringify({ status: 'completed', ...actual, ...invalid });
    await expectError(/Invalid/, move, true);
  }
  body = undefined;
  await expectError(/unavailable/, move, true);
  body = ' '.repeat(32769);
  await expectError(/Oversized/, move, true);
  body = key;
  await expectError(/JSON/, move, true);
  for (const [code, message] of [[400, /400/], [401, /rejected/], [403, /Read-only/], [409, /Busy/], [503, /503/], [302, /302/]]) {
    status = code;
    const count = requests;
    await expectError(message, move, code === 302 || code === 503);
    assert.equal(requests, count + 1);
  }
  path = '/mine';
  status = 503;
  await expectError(/503/, mine, true);
  status = 200;
  body = null;
  const count = requests;
  const controller = new AbortController();
  const received = once(unity, 'request');
  const cancelled = mine(controller.signal);
  const [, response] = await received;
  const disconnected = once(response, 'close', { signal: AbortSignal.timeout(2000) });
  controller.abort();
  await assert.rejects(cancelled);
  await disconnected;
  const started = Date.now();
  await expectError(/timed out/, mine, true);
  assert.ok(Date.now() - started >= 6800);
  assert.equal(requests, count + 2);
  unity.close();
  await once(unity, 'close');
  await expectError(/unavailable/);
  await expectError(/unavailable/, move);
  await unlink(token);
  await expectError(/F9/);
  assert.doesNotMatch(logs, /[ab]{64}/);
});
