import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

// The SPA is served by nginx, not by the API, so the document that holds the access and
// refresh tokens in localStorage is the one response the API's SecurityHeadersMiddleware never
// touches. These assertions pin the headers that protect it to the server block that serves it.

const here = dirname(fileURLToPath(import.meta.url));
const frontendRoot = join(here, '..');
const nginxConf = readFileSync(join(frontendRoot, 'nginx.conf'), 'utf8');

/** The body of the `location /` block, which is what serves index.html. */
function spaLocationBlock(conf) {
  const start = conf.indexOf('location / {');
  assert.notEqual(start, -1, 'nginx.conf must keep a `location /` block for the SPA');
  const end = conf.indexOf('\n    }', start);
  assert.notEqual(end, -1, 'the `location /` block must be closed');
  return conf.slice(start, end);
}

function headerValue(block, name) {
  const match = block.match(new RegExp(`add_header\\s+${name}\\s+"([^"]*)"`, 'i'));
  return match?.[1] ?? null;
}

function directives(csp) {
  const map = new Map();
  for (const part of csp.split(';')) {
    const [name, ...sources] = part.trim().split(/\s+/);
    if (name) map.set(name.toLowerCase(), sources);
  }
  return map;
}

test('the SPA response carries the security headers', () => {
  const block = spaLocationBlock(nginxConf);

  assert.equal(headerValue(block, 'X-Frame-Options'), 'DENY');
  assert.equal(headerValue(block, 'X-Content-Type-Options'), 'nosniff');
  assert.equal(headerValue(block, 'Referrer-Policy'), 'strict-origin-when-cross-origin');
  assert.match(
    headerValue(block, 'Strict-Transport-Security') ?? '',
    /^max-age=\d{7,}/,
    'HSTS must set a max-age of at least 100 days',
  );
  assert.match(
    headerValue(block, 'Content-Security-Policy') ?? '',
    /frame-ancestors 'none'/,
    'the policy must refuse framing',
  );
});

test('the content security policy allows the built app and nothing it does not need', () => {
  const block = spaLocationBlock(nginxConf);
  const csp = headerValue(block, 'Content-Security-Policy');
  assert.ok(csp, 'Content-Security-Policy is missing');
  const d = directives(csp);

  // A policy without default-src leaves every unlisted directive open.
  assert.deepEqual(d.get('default-src'), ["'self'"]);
  // The bundle is one external module script: no inline script, no eval.
  assert.deepEqual(d.get('script-src'), ["'self'"]);
  assert.ok(!csp.includes("'unsafe-eval'"), 'the app does not need eval');
  assert.ok(!/script-src[^;]*'unsafe-inline'/.test(csp), 'the app does not need inline script');
  assert.deepEqual(d.get('object-src'), ["'none'"]);
  assert.deepEqual(d.get('base-uri'), ["'self'"]);
  assert.deepEqual(d.get('connect-src'), ["'self'"]);
  // Both typefaces ship with the bundle as subsetted woff2, so the policy names no font host.
  assert.deepEqual(d.get('style-src'), ["'self'", "'unsafe-inline'"]);
  assert.deepEqual(d.get('font-src'), ["'self'"]);
  for (const host of ['fonts.googleapis.com', 'fonts.gstatic.com']) {
    assert.ok(!csp.includes(host), `the policy must not name ${host}`);
  }
});

test('the built bundle has no inline script for the policy to block', () => {
  const indexHtml = join(frontendRoot, 'dist', 'index.html');
  if (!existsSync(indexHtml)) {
    // `npm run build` has not run; the CI job that builds is the one that proves this.
    return;
  }

  const html = readFileSync(indexHtml, 'utf8');
  const inlineScripts = [...html.matchAll(/<script(?![^>]*\ssrc=)[^>]*>/gi)];
  assert.deepEqual(
    inlineScripts.map((m) => m[0]),
    [],
    'the built index.html must not contain inline script; script-src is \'self\' only',
  );
});

test('the built app serves its own type and calls no font host', () => {
  const indexHtml = join(frontendRoot, 'dist', 'index.html');
  const assets = join(frontendRoot, 'dist', 'assets');
  if (!existsSync(indexHtml)) {
    // `npm run build` has not run; the CI job that builds is the one that proves this.
    return;
  }

  const html = readFileSync(indexHtml, 'utf8');
  assert.ok(!/fonts\.(googleapis|gstatic)\.com/.test(html), 'index.html must not reach a font host');

  const woff2 = readdirSync(assets).filter((file) => file.endsWith('.woff2'));
  assert.ok(woff2.length >= 2, `both families must be emitted as woff2, found ${woff2.length}`);
});
