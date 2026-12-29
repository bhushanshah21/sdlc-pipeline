// Unit tests for the pure helpers: node --test
import { test } from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { mkdtemp, mkdir, writeFile, symlink } from 'node:fs/promises';
import os from 'node:os';
import { DEVICES, parseCli, resolveStatic, routeSlug, startStaticServer, summarize, wcagCriteria } from './audit.mjs';

test('three device viewports match the factory standard', () => {
  assert.deepEqual(DEVICES.map((d) => [d.name, d.viewport.width, d.viewport.height]), [
    ['Desktop', 1440, 900], ['Tablet', 768, 1024], ['Mobile', 390, 844],
  ]);
});

test('parseCli reads url, routes and output dir', () => {
  const o = parseCli(['--url', 'http://127.0.0.1:5243', '--routes', '/,sales', '--output-dir', 'out']);
  assert.equal(o.baseUrl, 'http://127.0.0.1:5243/');
  assert.deepEqual(o.routes, ['/', '/sales']);
  assert.equal(o.outputDir, path.resolve('out'));
  assert.equal(o.devices.length, 3);
});

test('parseCli rejects a missing or non-http url', () => {
  assert.throws(() => parseCli([]), /--url is required/);
  assert.throws(() => parseCli(['--url', 'http://127.0.0.1:1', '--serve', '.']), /not both/);
  assert.throws(() => parseCli(['--url', 'file:///etc/passwd']), /http/);
});

test('routeSlug makes safe file names', () => {
  assert.equal(routeSlug('/'), 'home');
  assert.equal(routeSlug('/sales/by-region?x=1'), 'sales-by-region');
  assert.equal(routeSlug('/../../etc'), 'etc');
});

test('wcagCriteria maps axe tags to success criteria and principles', () => {
  assert.deepEqual(wcagCriteria(['cat.color', 'wcag2aa', 'wcag143']), { criteria: ['1.4.3'], principle: 'Perceivable', level: 'AA' });
  assert.deepEqual(wcagCriteria(['wcag2a', 'wcag412']), { criteria: ['4.1.2'], principle: 'Robust', level: 'A' });
  assert.equal(wcagCriteria(['best-practice']).principle, 'Best practice');
});

test('summarize counts violations, overflow and touch targets per device', () => {
  const ok = (device, overflow, impacts, undersized = 0) => ({
    device,
    horizontalOverflow: { detected: overflow },
    touchTargets: { undersized: Array(undersized).fill({}) },
    accessibility: { violations: impacts.map((impact) => ({ impact, principle: 'Perceivable' })) },
  });
  const s = summarize([ok('Desktop', false, ['serious']), ok('Mobile', true, ['critical', 'minor'], 2), { device: 'Tablet', error: 'timeout' }]);
  assert.equal(s.violations, 3);
  assert.equal(s.overflowPages, 1);
  assert.equal(s.undersizedTouchTargets, 2);
  assert.equal(s.errors, 1);
  assert.deepEqual(s.byImpact, { critical: 1, serious: 1, moderate: 0, minor: 1 });
  assert.equal(s.byDevice.Mobile.overflowRoutes, 1);
});

test('parseCli accepts --serve for static mockups', () => {
  const o = parseCli(['--serve', 'design/rev-1', '--routes', '/screens/orders.html', '--devices', 'Desktop,Mobile']);
  assert.equal(o.serveDir, path.resolve('design/rev-1'));
  assert.deepEqual(o.devices.map((d) => d.name), ['Desktop', 'Mobile']);
  assert.deepEqual(o.routes, ['/screens/orders.html']);
});

test('resolveStatic stays inside the folder and serves only known file types', () => {
  const root = path.resolve('/tmp/mockups');
  assert.equal(resolveStatic(root, '/screens/orders.html'), path.join(root, 'screens', 'orders.html'));
  assert.equal(resolveStatic(root, '/'), path.join(root, 'index.html'));
  assert.equal(resolveStatic(root, '/tokens.css?v=1'), path.join(root, 'tokens.css'));
  assert.equal(resolveStatic(root, '/../secret.html'), null);
  assert.equal(resolveStatic(root, '/%2e%2e/secret.html'), null);
  assert.equal(resolveStatic(root, '/.git/config.html'), null);
  assert.equal(resolveStatic(root, '/screens/run.sh'), null);
  assert.equal(resolveStatic(root, '/a%5c..%5cb.html'), null);
});

test('startStaticServer serves the mockups on loopback and refuses links out of the folder', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'mockups-'));
  const outside = await mkdtemp(path.join(os.tmpdir(), 'outside-'));
  await mkdir(path.join(root, 'screens'));
  await writeFile(path.join(root, 'screens', 'orders.html'), '<h1>Orders</h1>');
  await writeFile(path.join(outside, 'secret.html'), 'secret');
  await symlink(path.join(outside, 'secret.html'), path.join(root, 'leak.html'));
  const { server, baseUrl } = await startStaticServer(root);
  try {
    assert.match(baseUrl, /^http:\/\/127\.0\.0\.1:\d+\/$/);
    const ok = await fetch(new URL('screens/orders.html', baseUrl));
    assert.equal(ok.status, 200);
    assert.match(ok.headers.get('content-type'), /text\/html/);
    assert.equal(await ok.text(), '<h1>Orders</h1>');
    assert.equal((await fetch(new URL('leak.html', baseUrl))).status, 404);
    assert.equal((await fetch(new URL('missing.html', baseUrl))).status, 404);
  } finally {
    server.close();
  }
});
