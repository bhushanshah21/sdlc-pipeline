// Unit tests for the pure helpers: node --test
import { test } from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { DEVICES, parseCli, routeSlug, summarize, wcagCriteria } from './audit.mjs';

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
