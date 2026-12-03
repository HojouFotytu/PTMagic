// Run from the repository root: node --test Tests/PTDataExport/multipart-ui.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const page = fs.readFileSync(path.resolve(__dirname, '../../Monitor/Pages/Logs.cshtml'), 'utf8');
const start = page.indexOf('  var archiveForm =');
const end = page.indexOf("  var source = document.getElementById('log-source');", start);
assert.ok(start >= 0 && end > start, 'locate production multipart script');
const script = page.slice(start, end);

test('history selectors are on the first row, size and buttons on the next', () => {
  const form = page.slice(page.indexOf('<form id="archive-download-form"'), page.indexOf('</form>'));
  const rows = form.split('<div class="form-row align-items-end">').slice(1);
  assert.equal(rows.length, 2);
  for (const id of ['log-history-count', 'log-history-unit']) assert.ok(rows[0].includes('id="' + id + '"'));
  for (const id of ['max-zip-mib', 'log-download', 'data-download']) {
    assert.ok(!rows[0].includes('id="' + id + '"'));
    assert.ok(rows[1].includes('id="' + id + '"'));
  }
});

function harness() {
  function element(value = '') {
    const classes = new Set();
    return {
      value, hidden: true, disabled: false, textContent: '', children: [],
      classList: { add: c => classes.add(c), toggle: (c, on) => on ? classes.add(c) : classes.delete(c) },
      appendChild(child) { this.children.push(child); },
      replaceChildren() { this.children.length = 0; },
      addEventListener(name, callback) { this[name] = callback; },
      reportValidity() { return true; }
    };
  }
  const ids = Object.fromEntries(['archive-download-form', 'multipart-status', 'multipart-parts',
    'max-zip-mib', 'log-download', 'data-download'].map(id => [id, element()]));
  ids['max-zip-mib'].value = '2';
  ids['data-download'].value = 'DownloadData';
  const count = element('7'), unit = element('days'), body = element();
  const parts = ids['multipart-parts'], status = ids['multipart-status'];
  const cap = 2 * 1048576;
  const first = { number: 1, fileName: 'first-part.zip', bytes: 1048576, exceedsLimit: false };
  const second = { number: 2, fileName: 'second-part.zip', bytes: 3 * 1048576, exceedsLimit: true };
  let failSecond = false, calls = [], snapshots = [], polls = {};
  const batch = n => ({ exportId: 'export1', selection: { historyRange: '7d', kind: 'data', maxBytes: cap },
    maxBytes: cap, totalSources: 2, processedSources: n, complete: n === 2,
    parts: n === 1 ? [first] : [first, second] });
  const document = {
    getElementById: id => ids[id], querySelector: () => ({ value: 'token' }),
    createElement: () => element(), body
  };
  const fetch = async url => {
    const params = new URL(url, 'https://monitor.test/').searchParams;
    const handler = params.get('handler'), number = Number(params.get('number'));
    calls.push(handler + (number ? ':' + number : ''));
    snapshots.push(parts.children.map(line => line.textContent));
    let data;
    if (handler === 'MultipartStart') { polls = {}; data = batch(1); }
    else if (handler === 'MultipartNext') {
      assert.match(parts.children[0].textContent, / — DONE$/);
      data = batch(2);
    } else {
      assert.equal(handler, 'MultipartTransferStatus');
      polls[number] = (polls[number] || 0) + 1;
      data = polls[number] === 1
        ? { status: 'sending', bytesSent: 524288, totalBytes: number === 1 ? first.bytes : second.bytes }
        : { status: number === 2 && failSecond ? 'failed' : 'sent' };
    }
    return { ok: true, headers: { get: () => 'application/json' }, json: async () => data };
  };
  vm.runInNewContext(script, { document, fetch, URLSearchParams, root: '/',
    logHistoryCount: count, logHistoryUnit: unit,
    updateLogHistoryCount: () => { count.disabled = unit.value === 'all'; },
    setTimeout: callback => callback() });
  return { ids, parts, status, calls, snapshots,
    fail() { failSecond = true; },
    run() { return ids['archive-download-form'].submit({ preventDefault() {}, submitter: ids['data-download'] }); }
  };
}

test('multipart rows retain file name and finalized size, and finish only on sent receipts', async () => {
  const ui = harness();
  await ui.run();
  assert.deepEqual(ui.parts.children.map(line => line.textContent), [
    'first-part.zip — 1.00 MiB — DONE',
    'second-part.zip — 3.00 MiB (exceeds limit) — DONE'
  ]);
  assert.deepEqual(ui.calls, ['MultipartStart', 'MultipartTransferStatus:1',
    'MultipartTransferStatus:1', 'MultipartNext', 'MultipartTransferStatus:2', 'MultipartTransferStatus:2']);
  assert.match(ui.snapshots[2][0], /first-part\.zip — 1\.00 MiB — Downloading/);
  assert.match(ui.snapshots[4][0], / — DONE$/);
  assert.match(ui.status.textContent, /2 ZIP parts transferred/);
  assert.equal(ui.parts.hidden, false);
  assert.equal(ui.ids['max-zip-mib'].disabled, false);
  assert.equal(ui.ids['data-download'].disabled, false);
});

test('unconfirmed part never receives DONE, previous completed row remains, new exports reset the display', async () => {
  const ui = harness();
  ui.fail();
  await ui.run();
  assert.match(ui.parts.children[0].textContent, / — DONE$/);
  assert.match(ui.parts.children[1].textContent, / — NOT CONFIRMED$/);
  assert.match(ui.status.textContent, /ZIP part 2 transmission failed/);
  assert.match(ui.status.textContent, /1 earlier ZIP part/);
  await ui.run();
  assert.equal(ui.parts.children.length, 2);
  ui.ids['max-zip-mib'].value = '0';
  const before = ui.calls.length;
  await ui.run();
  assert.equal(ui.calls.length, before);
  assert.equal(ui.parts.children.length, 0);
  assert.equal(ui.parts.hidden, true);
  assert.equal(ui.status.hidden, true);
});
