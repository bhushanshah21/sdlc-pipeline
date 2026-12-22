#!/usr/bin/env node
// Multi-device & ADA (WCAG 2.1 AA) audit for the Enterprise Software Factory QA stage.
//
// For every route and every device viewport it:
//   1. captures a full-page PNG screenshot,
//   2. checks for horizontal overflow (document.documentElement.scrollWidth > window.innerWidth),
//   3. measures interactive touch targets on touch devices (44x44 CSS px guidance),
//   4. runs an axe-core scan restricted to WCAG 2.0/2.1 A and AA rules,
// and writes ui-audit-report.json next to the screenshots.
//
// Usage:
//   node audit.mjs --url http://127.0.0.1:5243 --routes /,/sales --output-dir ../../.sdlc/runs/<runId>/qa/cycle-1-attempt-1
//   node audit.mjs --serve <folder> --routes /screens/orders.html --devices Desktop,Mobile --output-dir <folder>/audit
//     (Design stage: serves static HTML mockups from <folder> on a random loopback port, then audits them)
//
// Exit codes: 0 = audit ran (findings are in the report), 1 = --fail-on threshold reached, 2 = audit could not run.

import { mkdir, readFile, realpath, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import path from 'node:path';
import { parseArgs } from 'node:util';
import { pathToFileURL } from 'node:url';
import { chromium } from 'playwright';
import { AxeBuilder } from '@axe-core/playwright';

export const DEVICES = [
  { name: 'Desktop', viewport: { width: 1440, height: 900 }, isMobile: false, hasTouch: false, deviceScaleFactor: 1 },
  { name: 'Tablet', viewport: { width: 768, height: 1024 }, isMobile: true, hasTouch: true, deviceScaleFactor: 1 },
  { name: 'Mobile', viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 1 },
];

export const WCAG_TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'];
const IMPACT_ORDER = ['critical', 'serious', 'moderate', 'minor'];
const PRINCIPLES = { 1: 'Perceivable', 2: 'Operable', 3: 'Understandable', 4: 'Robust' };
const MIN_TOUCH_TARGET = 44;

function usage() {
  return [
    'Usage: node audit.mjs (--url <base url> | --serve <folder>) [--routes /,/sales] [--output-dir ./ui-audit]',
    '                      [--timeout 30000] [--wait-until networkidle] [--fail-on serious] [--devices Desktop,Tablet,Mobile]',
  ].join('\n');
}

export function parseCli(argv) {
  const { values } = parseArgs({
    args: argv,
    options: {
      url: { type: 'string' },
      serve: { type: 'string' },
      routes: { type: 'string', default: '/' },
      'output-dir': { type: 'string', default: './ui-audit' },
      timeout: { type: 'string', default: '30000' },
      'wait-until': { type: 'string', default: 'networkidle' },
      'fail-on': { type: 'string' },
      devices: { type: 'string' },
      help: { type: 'boolean', default: false },
    },
    strict: true,
  });
  if (values.help) {
    return { help: true };
  }
  if (values.url && values.serve) {
    throw new Error('Use --url or --serve, not both.');
  }
  if (!values.url && !values.serve) {
    throw new Error('--url is required (or --serve <folder> for static mockups).');
  }
  const base = values.url ? new URL(values.url) : new URL('http://127.0.0.1/');
  if (!['http:', 'https:'].includes(base.protocol)) {
    throw new Error('--url must be an http(s) URL.');
  }
  const routes = values.routes.split(',').map((r) => r.trim()).filter(Boolean).map((r) => (r.startsWith('/') ? r : `/${r}`));
  if (routes.length === 0) {
    throw new Error('--routes needs at least one route.');
  }
  const failOn = values['fail-on']?.toLowerCase();
  if (failOn && !IMPACT_ORDER.includes(failOn)) {
    throw new Error(`--fail-on must be one of ${IMPACT_ORDER.join(', ')}.`);
  }
  const wanted = values.devices?.split(',').map((d) => d.trim().toLowerCase());
  const devices = wanted ? DEVICES.filter((d) => wanted.includes(d.name.toLowerCase())) : DEVICES;
  if (devices.length === 0) {
    throw new Error(`--devices must name at least one of ${DEVICES.map((d) => d.name).join(', ')}.`);
  }
  return {
    help: false,
    baseUrl: base.toString(),
    serveDir: values.serve ? path.resolve(values.serve) : undefined,
    routes,
    outputDir: path.resolve(values['output-dir']),
    timeout: Number.parseInt(values.timeout, 10) || 30000,
    waitUntil: values['wait-until'],
    failOn,
    devices,
  };
}

/** "/" -> "home", "/sales/region" -> "sales-region". Safe for file names. */
export function routeSlug(route) {
  const slug = route.replace(/[?#].*$/, '').replace(/^\/+|\/+$/g, '').replace(/[^a-zA-Z0-9]+/g, '-').replace(/^-+|-+$/g, '').toLowerCase();
  return slug || 'home';
}

/** Maps axe tags such as "wcag143" to success criteria ("1.4.3") and their POUR principle. */
export function wcagCriteria(tags) {
  const criteria = tags
    .map((t) => /^wcag(\d)(\d)(\d{1,2})$/.exec(t))
    .filter(Boolean)
    .map((m) => `${m[1]}.${m[2]}.${m[3]}`);
  const principle = criteria.length > 0 ? PRINCIPLES[Number(criteria[0][0])] : 'Best practice';
  const level = tags.includes('wcag2aa') || tags.includes('wcag21aa') ? 'AA' : tags.some((t) => /^wcag2?1?a$/.test(t)) ? 'A' : 'n/a';
  return { criteria, principle, level };
}

export function summarize(results) {
  const byImpact = Object.fromEntries(IMPACT_ORDER.map((i) => [i, 0]));
  const byPrinciple = {};
  const byDevice = {};
  let violations = 0;
  let overflow = 0;
  let undersizedTouchTargets = 0;
  let errors = 0;
  for (const r of results) {
    byDevice[r.device] ??= { violations: 0, overflowRoutes: 0, undersizedTouchTargets: 0 };
    if (r.error) {
      errors++;
      continue;
    }
    if (r.horizontalOverflow.detected) {
      overflow++;
      byDevice[r.device].overflowRoutes++;
    }
    undersizedTouchTargets += r.touchTargets.undersized.length;
    byDevice[r.device].undersizedTouchTargets += r.touchTargets.undersized.length;
    for (const v of r.accessibility.violations) {
      violations++;
      byDevice[r.device].violations++;
      byImpact[v.impact ?? 'minor'] = (byImpact[v.impact ?? 'minor'] ?? 0) + 1;
      byPrinciple[v.principle] = (byPrinciple[v.principle] ?? 0) + 1;
    }
  }
  return { pages: results.length, errors, violations, overflowPages: overflow, undersizedTouchTargets, byImpact, byPrinciple, byDevice };
}

async function measurePage(page) {
  return page.evaluate(({ minTarget }) => {
    const doc = document.documentElement;
    const innerWidth = window.innerWidth;
    const describe = (el) => {
      if (el.id) return `#${el.id}`;
      const cls = typeof el.className === 'string' ? el.className.trim().split(/\s+/).filter(Boolean).slice(0, 2) : [];
      return el.tagName.toLowerCase() + (cls.length ? `.${cls.join('.')}` : '');
    };
    const offenders = [];
    for (const el of document.body ? document.body.querySelectorAll('*') : []) {
      const rect = el.getBoundingClientRect();
      if (rect.width > 0 && rect.right > innerWidth + 1) {
        offenders.push({ selector: describe(el), right: Math.round(rect.right), width: Math.round(rect.width) });
        if (offenders.length >= 10) break;
      }
    }
    const interactive = document.querySelectorAll('a[href], button, input:not([type="hidden"]), select, textarea, [role="button"], [role="link"], [tabindex]:not([tabindex="-1"])');
    const undersized = [];
    for (const el of interactive) {
      const rect = el.getBoundingClientRect();
      const style = window.getComputedStyle(el);
      if (rect.width === 0 || rect.height === 0 || style.visibility === 'hidden' || style.display === 'none') continue;
      if (rect.width < minTarget || rect.height < minTarget) {
        undersized.push({
          selector: describe(el),
          name: (el.getAttribute('aria-label') || el.textContent || '').trim().slice(0, 60),
          width: Math.round(rect.width),
          height: Math.round(rect.height),
        });
        if (undersized.length >= 25) break;
      }
    }
    return {
      scrollWidth: doc.scrollWidth,
      innerWidth,
      offenders,
      interactiveCount: interactive.length,
      undersized,
    };
  }, { minTarget: MIN_TOUCH_TARGET });
}

async function auditOne(browser, options, route, device) {
  const slug = routeSlug(route);
  const relativeShot = path.posix.join('screenshots', device.name.toLowerCase(), `${slug}.png`);
  const absoluteShot = path.join(options.outputDir, relativeShot);
  const url = new URL(route, options.baseUrl).toString();
  const result = {
    route,
    device: device.name,
    viewport: device.viewport,
    url,
    status: null,
    screenshot: relativeShot,
    horizontalOverflow: { detected: false, scrollWidth: 0, innerWidth: device.viewport.width, offenders: [] },
    touchTargets: { minimumSize: MIN_TOUCH_TARGET, checked: device.hasTouch, undersized: [] },
    accessibility: { standard: 'WCAG 2.1 AA', violations: [], passes: 0, incomplete: 0 },
  };

  const context = await browser.newContext({
    viewport: device.viewport,
    isMobile: device.isMobile,
    hasTouch: device.hasTouch,
    deviceScaleFactor: device.deviceScaleFactor,
    reducedMotion: 'reduce',
  });
  try {
    const page = await context.newPage();
    page.setDefaultTimeout(options.timeout);
    const response = await page.goto(url, { waitUntil: options.waitUntil, timeout: options.timeout });
    result.status = response?.status() ?? null;

    await mkdir(path.dirname(absoluteShot), { recursive: true });
    await page.screenshot({ path: absoluteShot, fullPage: true, animations: 'disabled' });

    const m = await measurePage(page);
    result.horizontalOverflow = {
      detected: m.scrollWidth > m.innerWidth,
      scrollWidth: m.scrollWidth,
      innerWidth: m.innerWidth,
      offenders: m.scrollWidth > m.innerWidth ? m.offenders : [],
    };
    if (device.hasTouch) {
      result.touchTargets.undersized = m.undersized;
    }

    const axe = await new AxeBuilder({ page }).withTags(WCAG_TAGS).analyze();
    result.accessibility.passes = axe.passes.length;
    result.accessibility.incomplete = axe.incomplete.length;
    result.accessibility.violations = axe.violations
      .map((v) => {
        const wcag = wcagCriteria(v.tags);
        return {
          id: v.id,
          impact: v.impact ?? 'minor',
          principle: wcag.principle,
          level: wcag.level,
          wcag: wcag.criteria,
          description: v.description,
          help: v.help,
          helpUrl: v.helpUrl,
          nodeCount: v.nodes.length,
          targets: v.nodes.slice(0, 5).map((n) => n.target.join(' ')),
          failureSummary: v.nodes[0]?.failureSummary ?? '',
        };
      })
      .sort((a, b) => IMPACT_ORDER.indexOf(a.impact) - IMPACT_ORDER.indexOf(b.impact));
  } catch (err) {
    result.error = err instanceof Error ? err.message.split('\n')[0] : String(err);
  } finally {
    await context.close();
  }
  return result;
}

const CONTENT_TYPES = {
  '.html': 'text/html; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.json': 'application/json',
};

/**
 * Maps a request path to a file inside root, or null: no "..", no hidden segments, only the file types above.
 * Pure, so it is unit-tested without a server.
 */
export function resolveStatic(root, urlPath) {
  let decoded;
  try {
    decoded = decodeURIComponent(urlPath.replace(/[?#].*$/, ''));
  } catch {
    return null;
  }
  if (decoded.includes('\0') || decoded.includes('\\')) {
    return null;
  }
  const segments = decoded.split('/').filter(Boolean);
  if (segments.some((s) => s === '..' || s === '.' || s.startsWith('.'))) {
    return null;
  }
  if (segments.length === 0) {
    segments.push('index.html');
  }
  const full = path.resolve(root, ...segments);
  const base = path.resolve(root);
  if (full !== base && !full.startsWith(base + path.sep)) {
    return null;
  }
  return CONTENT_TYPES[path.extname(full).toLowerCase()] ? full : null;
}

/** Serves the mockup folder on 127.0.0.1 with a random port. Resolves to { server, baseUrl }. */
export async function startStaticServer(root) {
  const realRoot = await realpath(root);
  const server = createServer(async (req, res) => {
    const file = resolveStatic(realRoot, req.url ?? '/');
    if (!file || req.method !== 'GET') {
      res.writeHead(404).end();
      return;
    }
    try {
      const real = await realpath(file);
      if (!real.startsWith(realRoot + path.sep)) {
        res.writeHead(404).end();
        return;
      }
      const body = await readFile(real);
      res.writeHead(200, { 'Content-Type': CONTENT_TYPES[path.extname(real).toLowerCase()], 'Cache-Control': 'no-store' }).end(body);
    } catch {
      res.writeHead(404).end();
    }
  });
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  const { port } = server.address();
  return { server, baseUrl: `http://127.0.0.1:${port}/` };
}

export async function runAudit(options) {
  if (options.serveDir) {
    const { server, baseUrl } = await startStaticServer(options.serveDir);
    try {
      return await runAudit({ ...options, serveDir: undefined, baseUrl });
    } finally {
      server.close();
    }
  }
  await mkdir(options.outputDir, { recursive: true });
  const browser = await chromium.launch();
  const results = [];
  try {
    for (const route of options.routes) {
      for (const device of options.devices) {
        results.push(await auditOne(browser, options, route, device));
      }
    }
  } finally {
    await browser.close();
  }

  const report = {
    tool: 'playwright-audit',
    version: 1,
    generatedAt: new Date().toISOString(),
    baseUrl: options.baseUrl,
    standard: 'WCAG 2.1 AA',
    axeTags: WCAG_TAGS,
    devices: options.devices.map(({ name, viewport }) => ({ name, width: viewport.width, height: viewport.height })),
    routes: options.routes,
    summary: summarize(results),
    results,
  };
  const reportPath = path.join(options.outputDir, 'ui-audit-report.json');
  await writeFile(reportPath, JSON.stringify(report, null, 2) + '\n', 'utf8');
  return { report, reportPath };
}

async function main() {
  let options;
  try {
    options = parseCli(process.argv.slice(2));
  } catch (err) {
    console.error(`${err.message}\n${usage()}`);
    process.exit(2);
  }
  if (options.help) {
    console.log(usage());
    return;
  }

  try {
    const { report, reportPath } = await runAudit(options);
    const s = report.summary;
    console.log(`Audited ${s.pages} page(s) across ${options.devices.length} device(s): ` +
      `${s.violations} WCAG violation(s), ${s.overflowPages} page(s) with horizontal overflow, ` +
      `${s.undersizedTouchTargets} undersized touch target(s), ${s.errors} error(s).`);
    console.log(`Report: ${reportPath}`);
    if (options.failOn) {
      const threshold = IMPACT_ORDER.indexOf(options.failOn);
      const hit = IMPACT_ORDER.slice(0, threshold + 1).some((i) => s.byImpact[i] > 0);
      if (hit || s.errors > 0) {
        process.exit(1);
      }
    }
  } catch (err) {
    console.error(`Audit could not run: ${err instanceof Error ? err.message : err}`);
    process.exit(2);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  await main();
}
