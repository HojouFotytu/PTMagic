// Identities belong to form rows, never to a MarketTrend or metric name.
var checkedMTButtons = false, checkedGSButtons = false, checkedSMSButtons = false;
var statusMarketTrends = {}, statusGlobalSettings = {}, statusSingleMarketSettings = {};
var analyzerRowSequence = 0;
function newAnalyzerRowId() { return 'new_' + Date.now().toString(36) + '_' + (++analyzerRowSequence); }
function analyzerAttribute(value) {
  return String(value == null ? '' : value).replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/'/g, '&#39;');
}
function analyzerInput(prefix, field, value, caption, width, placeholder) {
  return '<div class="col-md-' + width + '"><input type="text" class="form-control" name="' +
    analyzerAttribute(prefix + field) + '" value="' + analyzerAttribute(value) + '" placeholder="' +
    analyzerAttribute(placeholder || caption) + '"><span class="help-block"><small>' +
    analyzerAttribute(caption) + '</small></span></div>';
}
function syncAnalyzerTrendOptions() {
  var trends = [];
  $('[data-analyzer-trend-name]:enabled').each(function () {
    trends.push({ token: $(this).attr('data-trend-token'), name: $(this).val(), original: $(this).attr('data-original-name') });
  });
  $('[data-analyzer-markettrend]').each(function () {
    var select = $(this), previous = select.val() || '';
    var token = select.find(':selected').attr('data-trend-token');
    if (!token && previous) {
      var match = trends.find(function (trend) { return trend.original.toLowerCase() === previous.toLowerCase(); });
      if (match) token = match.token;
    }
    select.empty();
    var found = false;
    trends.forEach(function (trend) {
      var selected = trend.token === token;
      var value = selected && trend.name === trend.original && trend.name.toLowerCase() === previous.toLowerCase() ? previous : trend.name;
      select.append($('<option>').attr('data-trend-token', trend.token).val(value).text(trend.name).prop('selected', selected));
      found = found || selected;
    });
    if (!found && previous) select.prepend($('<option>').val(previous).text(previous + ' (reference needs attention)').prop('selected', true));
    else if (!found && trends.length) select.prop('selectedIndex', 0);
  });
}
$(document).on('input.analyzer change.analyzer', '[data-analyzer-trend-name]', syncAnalyzerTrendOptions);
// The trigger and each live bound have independent relations and windows.
function analyzerWindowFlags(relation) {
  var mode = (relation || '').trim().toLowerCase();
  return {
    lookback: ['delta', 'deltascaled', 'deltaacceleration'].includes(mode),
    reference: mode === 'deltascaled',
    long: mode === 'deltaacceleration'
  };
}

function analyzerReading(prefix, row) {
  var flags = analyzerWindowFlags(row.relation || (row.isDelta ? 'Delta' : ''));
  function minutes(kind, field, value, caption, placeholder) {
    return '<div class="col" data-window="' + kind + '"' + (flags[kind] ? '' : ' hidden') + '>' +
      '<input type="text" inputmode="numeric" class="form-control" data-delta-' + kind +
      ' name="' + analyzerAttribute(prefix + field) + '" value="' + analyzerAttribute(value) +
      '" placeholder="' + placeholder + '" aria-label="' + caption + '"' + (flags[kind] ? '' : ' disabled') +
      '><small class="help-block">' + caption + '</small></div>';
  }
  return '<div class="col-md-5"><div class="form-row" data-reading>' +
    '<div class="col-6"><select data-analyzer-relation name="' + analyzerAttribute(prefix + 'MarketTrendRelation') +
    '" class="form-control" aria-label="Relation">' + row.marketTrendRelations + '</select><small class="help-block">Relation</small></div>' +
    minutes('lookback', 'DeltaLookbackMinutes', row.deltaLookbackMinutes, 'Lookback (min)', 'Trend') +
    minutes('reference', 'DeltaReferenceMinutes', row.deltaReferenceMinutes, 'Reference (min)', '24 × length') +
    minutes('long', 'DeltaLongLookbackMinutes', row.deltaLongLookbackMinutes, 'Long (min)', 'Required') +
    '</div></div>';
}

$(document).on('change.analyzer', '[data-analyzer-relation]', function () {
  var flags = analyzerWindowFlags(this.value);
  $(this).closest('[data-reading]').find('[data-window]').each(function () {
    var enabled = flags[this.dataset.window];
    this.hidden = !enabled;
    $(this).find('input').prop('disabled', !enabled);
  });
});

function analyzerBound(prefix, field, label, value, live) {
  var name = analyzerAttribute(prefix + field);
  return '<div class="col-md-3"><div class="form-row" data-bound>' +
    '<div class="col"><select class="form-control" name="' + name + 'Mode" data-bound-mode="' + field +
    '" aria-label="' + label + ' source"><option value="fixed">Fixed</option>' +
    '<option value="live"' + (live ? ' selected' : '') + '>Live</option></select></div>' +
    '<div class="col" data-fixed' + (live ? ' hidden' : '') + '><input class="form-control" type="text" name="' + name +
    '" value="' + analyzerAttribute(value) + '" aria-label="' + label + '" placeholder="Optional"' +
    (live ? ' disabled' : '') + '></div></div><small class="help-block">' + label + '</small></div>';
}

function analyzerLiveFields(prefix, field, bound) {
  var label = field === 'MinChange' ? 'Minimum' : 'Maximum';
  var trend = bound.marketTrends;
  var relation = bound.relation || 'Absolute';
  function options(choices, saved) {
    // As with trigger options, keep unknown values visible for validation.
    var index = choices.findIndex(name => name.toLowerCase() === saved.toLowerCase());
    if (index < 0) { choices.unshift(saved); index = 0; }
    return choices.map(function (name, i) {
      return '<option value="' + analyzerAttribute(i === index ? saved : name) + '"' +
        (i === index ? ' selected' : '') + '>' + analyzerAttribute(name || 'Automatic') + '</option>';
    }).join('');
  }
  var relations = options(['Absolute', 'Delta', 'DeltaScaled', 'DeltaAcceleration'], relation);
  prefix += field + 'From.';
  return '<fieldset class="col-12 mt-2" data-live="' + field + '"><div class="form-row">' +
    '<div class="col-md-2"><select class="form-control" data-analyzer-markettrend name="' +
    analyzerAttribute(prefix + 'MarketTrendName') + '" aria-label="' + label + ' trend">' + trend +
    '</select><small class="help-block">' + label + ' from</small></div>' +
    analyzerInput(prefix, 'Metric', bound.metric, 'Metric', 2) +
    analyzerReading(prefix, Object.assign({}, bound, { marketTrendRelations: relations })) +
    '<div class="col-md-2"><select class="form-control" name="' + analyzerAttribute(prefix + 'Scope') +
    '" aria-label="' + label + ' scope">' + options(['', 'Market'], bound.scope || '') +
    '</select><small class="help-block">Scope</small></div>' +
    analyzerInput(prefix, 'Multiplier', bound.multiplier, 'Multiplier', 1, '1') + '</div></fieldset>';
}

// Create extra inputs only when a live bound is in use. Inactive fieldsets
// retain unsaved edits locally, but never submit an old comparison.
$(document).on('change.analyzer', '[data-bound-mode]', function () {
  var row = $(this).closest('.analyzer-editor-row'), field = this.dataset.boundMode;
  var live = this.value === 'live';
  $(this).closest('[data-bound]').find('[data-fixed]').prop('hidden', live).find('input').prop('disabled', live);
  var slot = row.find('[data-slot="' + field + '"]');
  if (live && !slot.children().length) {
    var trend = row.find('[data-analyzer-markettrend]').first();
    slot.html(analyzerLiveFields(slot.attr('data-prefix'), field, { marketTrends: trend.html(), multiplier: 1 }));
    slot.find('[data-analyzer-markettrend]').val(trend.val());
  }
  slot.find('fieldset').prop('hidden', !live).prop('disabled', !live);
});

function AnalyzerTriggerTemplate(row) {
  var rowId = row.rowId || newAnalyzerRowId();
  var triggerPrefix = row.triggerPrefix || '';
  var parent = 'MarketAnalyzer_' + row.settingType + '_' + row.settingName + '|';
  var prefix = parent + triggerPrefix + 'Trigger_' + rowId + '|';
  var kind = row.kind || 'metric';
  var result = '<div class="form-group row analyzer-editor-row">' +
    '<input type="hidden" name="' + analyzerAttribute(parent + triggerPrefix + 'TriggerOrder') +
    '" value="' + analyzerAttribute(rowId) + '">' +
    '<input type="hidden" name="' + analyzerAttribute(prefix + 'Kind') + '" value="' + kind + '">';
  if (kind === 'metric') {
    result += '<div class="col-md-4"><select data-analyzer-markettrend="true" name="' + analyzerAttribute(prefix + 'MarketTrendName') +
      '" class="form-control">' + row.marketTrends + '</select><span class="help-block"><small>MarketTrend</small></span></div>';
    result += analyzerInput(prefix, 'Metric', row.metric, 'Metric (blank = PriceTrend)', 4, 'PriceTrend');
    result += analyzerInput(prefix, 'Tag', row.tag, 'Tag for Boolean expression', 4, 'Optional for AND / OR');
    result += analyzerReading(prefix, row);
    result += analyzerBound(prefix, 'MinChange', 'Minimum (inclusive)', row.minChange, row.minChangeFrom);
    result += analyzerBound(prefix, 'MaxChange', 'Maximum (exclusive)', row.maxChange, row.maxChangeFrom);
  } else if (kind === 'volume') {
    result += '<div class="col-md-4"><label class="col-form-label">24h Volume in ' +
      analyzerAttribute(row.mainMarket) + '</label></div>';
    result += analyzerInput(prefix, 'Min24hVolume', row.min24hVolume, 'Minimum 24h volume', 3);
    result += analyzerInput(prefix, 'Max24hVolume', row.max24hVolume, 'Maximum 24h volume', 3);
    result += analyzerInput(prefix, 'Tag', row.tag, 'Tag', 4);
  } else if (kind === 'age') {
    result += analyzerInput(prefix, 'AgeDaysLowerThan', row.coinAgeDays, 'Coin age lower than (days)', 6);
    result += analyzerInput(prefix, 'Tag', row.tag, 'Tag', 4);
  } else if (kind === 'hours') {
    result += analyzerInput(prefix, 'HoursSinceTriggered', row.hoursSinceTriggered, 'Hours since triggered', 6);
    result += analyzerInput(prefix, 'Tag', row.tag, 'Tag', 4);
  }
  var width = kind === 'metric' ? 1 : 2;
  result += '<div class="col-md-' + width + '"><button type="button" class="btn btn-danger btn-custom btn-block text-uppercase waves-effect waves-light btn-remove-parentrow-' +
    analyzerAttribute(row.settingType + '-' + row.settingName) + '" data-remove-trigger title="Remove trigger" aria-label="Remove trigger">' +
    (kind === 'metric' ? '<i class="fa fa-trash"></i>' : 'Remove') + '</button></div>';
  if (kind === 'metric') {
    function slot(field, bound) {
      return '<div class="col-12 px-0" data-slot="' + field + '" data-prefix="' + analyzerAttribute(prefix) + '">' +
        (bound ? analyzerLiveFields(prefix, field, bound) : '') + '</div>';
    }
    result += slot('MinChange', row.minChangeFrom) + slot('MaxChange', row.maxChangeFrom);
  }
  return result + '</div>';
}
const GSStandardTriggerTemplate = row => AnalyzerTriggerTemplate(Object.assign({ kind: 'metric' }, row));
const SMSStandardTriggerTemplate = row => AnalyzerTriggerTemplate(Object.assign({ kind: 'metric' }, row));
const CoinAgeTriggerTemplate = row => AnalyzerTriggerTemplate(Object.assign({ kind: 'age' }, row));
const SMS24hVolumeTriggerTemplate = row => AnalyzerTriggerTemplate(Object.assign({ kind: 'volume' }, row));
const SMSHoursActiveTriggerTemplate = row => AnalyzerTriggerTemplate(Object.assign({ kind: 'hours', triggerPrefix: 'Off' }, row));

function initDefenseEditor(relationOptions) {
  $('[data-defense-level]').each(function () {
    var level = $(this), fieldset = level.children('fieldset'), triggers = fieldset.find('[data-defense-triggers]');
    var rows = JSON.parse(fieldset.find('script[type="application/json"]').text());
    triggers.html(rows.map(AnalyzerTriggerTemplate).join(''));
    level.find('[data-defense-enabled]').on('change', function () {
      fieldset.prop('disabled', this.value !== 'true').prop('hidden', this.value !== 'true');
    });
    fieldset.find('[data-defense-add]').on('click', function () {
      triggers.append(AnalyzerTriggerTemplate({
        settingType: 'HeldMarketDefense', settingName: level.attr('data-defense-level'),
        marketTrends: '', marketTrendRelations: relationOptions
      }));
      syncAnalyzerTrendOptions();
    });
    triggers.on('click', '[data-remove-trigger]', function () {
      $(this).closest('.analyzer-editor-row').remove();
    });
  });
}

function PropertyTemplate(row) {
  var rowId = row.rowId || newAnalyzerRowId();
  var prefix = 'MarketAnalyzer_' + row.settingType + '_' + row.settingName + '|' + row.propertyType + 'Property_' + rowId;
  return '<div class="form-group row analyzer-editor-row">' +
    analyzerInput('', prefix, row.propertyKeySimple, 'ProfitTrailer property', 4) +
    analyzerInput('', prefix + '|Value', row.value, 'Value', 3) +
    '<div class="col-md-3"><select name="' + analyzerAttribute(prefix + '|ValueMode') + '" class="form-control">' +
    row.valueModes + '</select><span class="help-block"><small>Value mode</small></span></div>' +
    '<div class="col-md-2"><button type="button" class="btn btn-danger btn-custom btn-block text-uppercase waves-effect waves-light btn-remove-parentrow-' +
    analyzerAttribute(row.settingType + '-' + row.settingName) + '">Remove</button></div></div>';
}

function checkMTMoveButtons() {
  if (!checkedMTButtons) {
    $('.btn-move-MT').each(function (index) {
      var dataTarget = $(this).data('datatarget');
      var dataDirection = $(this).data('datadirection');

      var currentElement = $('#' + dataTarget).closest('.settings-markettrend');

      if (dataDirection === 'up') {
        if ($(currentElement).is('.settings-markettrend:first-child')) {
          $(this).addClass('hidden');
        } else {
          $(this).removeClass('hidden');
        }
      } else if (dataDirection === 'down') {
        if ($(currentElement).is('.settings-markettrend:last-child')) {
          $(this).addClass('hidden');
        } else {
          $(this).removeClass('hidden');
        }
      }
    });
  }
  checkedMTButtons = true;
}

function checkGSMoveButtons() {
  if (!checkedGSButtons) {
    $('.btn-move-GS').each(function (index) {
      var dataTarget = $(this).data('datatarget');
      var dataDirection = $(this).data('datadirection');

      var currentElement = $('#' + dataTarget).closest('.settings-globalsetting');

      if (dataDirection === 'up') {
        if ($(currentElement).is('.settings-globalsetting:first-child')) {
          $(this).addClass('hidden');
        } else {
          $(this).removeClass('hidden');
        }
      } else if (dataDirection === 'down') {
        if ($(currentElement).is('.settings-globalsetting:last-child')) {
          $(this).addClass('hidden');
        } else {
          $(this).removeClass('hidden');

          // Get next element
          var nextElement = $(currentElement).next('.settings-globalsetting').find('div');
          var nextElementId = $(nextElement).attr('id').toLowerCase().replace('globalsetting_', '');
          if (nextElementId.startsWith('default')) {
            // Hide "Move Down" button when the next setting is the default setting
            $(this).addClass('hidden');
          }
        }
      }
    });
  }
  checkedGSButtons = true;
}

function checkSMSMoveButtons() {
  if (!checkedSMSButtons) {
    $('.btn-move-SMS').each(function (index) {
      var dataTarget = $(this).data('datatarget');
      var dataDirection = $(this).data('datadirection');

      var currentElement = $('#' + dataTarget).closest('.settings-singlemarketsetting');

      if (dataDirection === 'up') {
        if ($(currentElement).is('.settings-singlemarketsetting:first-child')) {
          $(this).addClass('hidden');
        } else {
          $(this).removeClass('hidden');
        }
      } else if (dataDirection === 'down') {
        if ($(currentElement).is('.settings-singlemarketsetting:last-child')) {
          $(this).addClass('hidden');
        } else {
          $(this).removeClass('hidden');
        }
      }
    });
  }
  checkedSMSButtons = true;
}

// Check only rows still present in the editor. A removed row must not leave a
// stale, incomplete AJAX status that permanently prevents subsequent saves.
function analyzerSectionsReady(selector, statuses, inputSelector) {
  var ready = true;
  $(selector).each(function () {
    var section = $(this);
    var loadKey = section.attr('data-analyzer-load-key');
    if (!loadKey || statuses[loadKey] !== true || section.find(inputSelector).length !== 1) {
      ready = false;
    }
  });
  return ready;
}

function checkBuildStatus() {
  var buildCompleted =
    analyzerSectionsReady('.settings-markettrend', statusMarketTrends, 'input[data-analyzer-trend-name]') &&
    analyzerSectionsReady('.settings-globalsetting', statusGlobalSettings, 'input[name$="|SettingName"]') &&
    analyzerSectionsReady('.settings-singlemarketsetting', statusSingleMarketSettings, 'input[name$="|SettingName"]');

  $('#AnalyzerSettingsReady').val(buildCompleted ? 'true' : 'false');
  if (buildCompleted) {
    $('#div-loading-settings').addClass('hidden');
    $('#div-save-settings').removeClass('hidden');

    checkMTMoveButtons();
    checkGSMoveButtons();
    checkSMSMoveButtons();
  } else {
    $('#div-save-settings').addClass('hidden');
    $('#div-loading-settings').removeClass('hidden');
  }
  return buildCompleted;
}

$.fn.buildMarketTrendSettings = function () {
  return this.each(function (index) {
    var element = $(this);
    var marketTrendName = $(this).data('trendname');
    var rootUrl = $(this).data('rooturl');

    var loadKey = marketTrendName || newAnalyzerRowId();
    $(this).attr('data-analyzer-load-key', loadKey);
    statusMarketTrends[loadKey] = false;
    $('#AnalyzerSettingsReady').val('false');
    $('#div-save-settings').addClass('hidden');
    $('#div-loading-settings').removeClass('hidden');

    $(this).load(rootUrl + '_get/SettingsMarketTrends?mt=' + encodeURIComponent(marketTrendName) + '&newid=' + encodeURIComponent(loadKey), '', function (responseText, textStatus, XMLHttpRequest) {
      if (textStatus === 'error') {
        $.Notification.notify('error', 'top left', 'Build MarketTrendSettings failed!', 'PTMagic Monitor failed to build MarketTrendSettings.')
      } else {
        statusMarketTrends[loadKey] = true;
        syncAnalyzerTrendOptions();
        checkBuildStatus();

        $(this).removeClass('new');
        $('[data-toggle="tooltip"]').tooltip();
        var elems = Array.prototype.slice.call(document.querySelectorAll('[data-plugin="switchery"][data-switchery="false"]'));
        elems.forEach(function (html) {
          var switchery = new Switchery(html, { size : 'small' });
        });
      }
    });
  });
};

$.fn.buildGlobalSettings = function () {
  return this.each(function (index) {
    var element = $(this);
    var settingName = $(this).data('settingname');
    var rootUrl = $(this).data('rooturl');

    var loadKey = settingName || newAnalyzerRowId();
    $(this).attr('data-analyzer-load-key', loadKey);
    statusGlobalSettings[loadKey] = false;
    $('#AnalyzerSettingsReady').val('false');
    $('#div-save-settings').addClass('hidden');
    $('#div-loading-settings').removeClass('hidden');

    $(this).load(rootUrl + '_get/SettingsGlobalSettings?gs=' + encodeURIComponent(settingName) + '&newid=' + encodeURIComponent(loadKey), '', function (responseText, textStatus, XMLHttpRequest) {
      if (textStatus === 'error') {
        $.Notification.notify('error', 'top left', 'Build GlobalSettings failed!', 'PTMagic Monitor failed to build GlobalSettings.')
      } else {
        statusGlobalSettings[loadKey] = true;
        checkBuildStatus();

        $(this).removeClass('new');
        $('[data-toggle="tooltip"]').tooltip();
        var elems = Array.prototype.slice.call(document.querySelectorAll('[data-plugin="switchery"][data-switchery="false"]'));
        elems.forEach(function (html) {
          var switchery = new Switchery(html, { size: 'small' });
        });
      }
    });
  });
};

$.fn.buildSingleMarketSettings = function () {
  return this.each(function (index) {
    var element = $(this);
    var settingName = $(this).data('settingname');
    var rootUrl = $(this).data('rooturl');

    var loadKey = settingName || newAnalyzerRowId();
    $(this).attr('data-analyzer-load-key', loadKey);
    statusSingleMarketSettings[loadKey] = false;
    $('#AnalyzerSettingsReady').val('false');
    $('#div-save-settings').addClass('hidden');
    $('#div-loading-settings').removeClass('hidden');

    $(this).load(rootUrl + '_get/SettingsSingleMarketSettings?gs=' + encodeURIComponent(settingName) + '&newid=' + encodeURIComponent(loadKey), '', function (responseText, textStatus, XMLHttpRequest) {
      if (textStatus === 'error') {
        $.Notification.notify('error', 'top left', 'Build SingleMarketSettings failed!', 'PTMagic Monitor failed to build SingleMarketSettings.')
      } else {
        statusSingleMarketSettings[loadKey] = true;
        checkBuildStatus();

        $(this).removeClass('new');
        $('[data-toggle="tooltip"]').tooltip();
        var elems = Array.prototype.slice.call(document.querySelectorAll('[data-plugin="switchery"][data-switchery="false"]'));
        elems.forEach(function (html) {
          var switchery = new Switchery(html, { size: 'small' });
        });
      }
    });
  });
};
