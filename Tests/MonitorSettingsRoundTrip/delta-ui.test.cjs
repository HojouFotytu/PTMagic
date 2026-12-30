// Run with node --test Tests/MonitorSettingsRoundTrip/delta-ui.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.resolve(__dirname, '../../Monitor/wwwroot/assets/js/analyzer-settings.js'), 'utf8');
const document = { on(event, selector, handler) { this[selector] = handler; } };
const $ = element => element;
$.fn = {};
const editor = vm.runInNewContext(source + '\n({ AnalyzerTriggerTemplate, GSStandardTriggerTemplate, SMSStandardTriggerTemplate })',
  { document, $ });

test('existing and new Global, SMS and OffTrigger metric rows have independent optional lookbacks', () => {
  for (const [settingType, triggerPrefix] of [['GlobalSetting', ''], ['SingleMarketSetting', ''], ['SingleMarketSetting', 'Off']]) {
    const row = { settingType, settingName: 'Test', triggerPrefix };
    const prefix = 'MarketAnalyzer_' + settingType + '_Test|' + triggerPrefix + 'Trigger_';
    const existing = editor.AnalyzerTriggerTemplate({ ...row, isDelta: true, rowId: 'i2', deltaLookbackMinutes: '15' });
    assert.ok(existing.includes('name="' + prefix + 'i2|DeltaLookbackMinutes" value="15"'));
    assert.doesNotMatch(existing, /data-delta-lookback[^>]* disabled/);
    const add = settingType === 'GlobalSetting' ? editor.GSStandardTriggerTemplate : editor.SMSStandardTriggerTemplate;
    const fresh = add(row);
    assert.ok(fresh.includes(prefix + 'new_'));
    assert.match(fresh, /data-delta-lookback[^>]*DeltaLookbackMinutes" value=""[^>]* disabled/);
    assert.notEqual(fresh, add(row));
    for (const kind of ['age', 'hours', 'volume'])
      assert.doesNotMatch(editor.AnalyzerTriggerTemplate({ ...row, kind }), /DeltaLookbackMinutes/);
  }
});

test('changing relation enables only its own short, long and reference windows', () => {
  for (const [value, enabled] of [
    ['Delta', ['lookback']], ['delta', ['lookback']], ['DeltaScaled', ['lookback', 'reference']],
    ['deltaacceleration', ['lookback', 'long']], ['Absolute', []], ['Relative', []], ['RelativeTrigger', []]
  ]) {
    const windows = ['lookback', 'reference', 'long'].map(window => ({
      dataset: { window },
      find(selector) { assert.equal(selector, 'input'); return this; },
      prop(name, flag) { this[name] = flag; }
    }));
    const row = {
      value,
      closest(selector) { assert.equal(selector, '[data-reading]'); return this; },
      find(selector) { assert.equal(selector, '[data-window]'); return this; },
      each(fn) { windows.forEach(control => fn.call(control)); }
    };
    document['[data-analyzer-relation]'].call(row);
    for (const control of windows) {
      assert.equal(control.disabled, !enabled.includes(control.dataset.window));
      assert.equal(control.hidden, control.disabled);
    }
  }
});

test('live bounds retain their own windows, multiplier and scope without submitting a fixed threshold', () => {
  const html = editor.AnalyzerTriggerTemplate({
    settingType: 'SingleMarketSetting', settingName: 'Test', triggerPrefix: 'Off', rowId: 'i2',
    relation: 'DeltaAcceleration', deltaLookbackMinutes: '15', deltaLongLookbackMinutes: '60',
    minChangeFrom: { metric: 'PriceTrend', relation: 'DeltaAcceleration', deltaLookbackMinutes: '30',
      deltaLongLookbackMinutes: '120', scope: 'Market', multiplier: '-0.5' },
    maxChange: '0'
  });
  const prefix = 'MarketAnalyzer_SingleMarketSetting_Test|OffTrigger_i2|';
  for (const [field, value] of Object.entries({
    DeltaLookbackMinutes: '15', DeltaLongLookbackMinutes: '60', MaxChange: '0',
    'MinChangeFrom.DeltaLookbackMinutes': '30', 'MinChangeFrom.DeltaLongLookbackMinutes': '120',
    'MinChangeFrom.Metric': 'PriceTrend', 'MinChangeFrom.Multiplier': '-0.5'
  })) assert.ok(html.includes('name="' + prefix + field + '" value="' + value + '"'));
  assert.match(html, /MinChange" value=""[^>]* disabled/);
  assert.doesNotMatch(html, /MaxChangeFrom\./);
  assert.match(html, /value="Market" selected/);
  assert.match(html, /value="DeltaAcceleration" selected/);
  const defense = editor.AnalyzerTriggerTemplate({
    settingType: 'HeldMarketDefense', settingName: '2', rowId: 'i1',
    relation: 'DeltaScaled', deltaLookbackMinutes: '30', deltaReferenceMinutes: '720'
  });
  assert.match(defense, /HeldMarketDefense_2\|Trigger_i1\|DeltaReferenceMinutes" value="720"/);
  assert.doesNotMatch(defense, /DeltaReferenceMinutes[^>]* disabled/);
  assert.match(defense, /DeltaLongLookbackMinutes[^>]* disabled/);
});
