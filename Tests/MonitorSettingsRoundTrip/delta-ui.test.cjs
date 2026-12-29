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

test('changing relation enables the lookback on its own row only for Delta', () => {
  for (const value of ['Delta', 'delta', 'Absolute', 'Relative', 'RelativeTrigger']) {
    const row = {
      value,
      closest(selector) { assert.equal(selector, '.analyzer-editor-row'); return this; },
      find(selector) { assert.equal(selector, '[data-delta-lookback]'); return this; },
      prop(name, flag) { this[name] = flag; }
    };
    document['[data-analyzer-relation]'].call(row);
    assert.equal(row.disabled, !['Delta', 'delta'].includes(value));
  }
});
