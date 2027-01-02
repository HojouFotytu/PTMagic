using System;
using System.Data;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer;
using Core.MarketAnalyzer.MarketData;
using Core.ProfitTrailer;
using Newtonsoft.Json;

namespace Core.Main
{
  public class PTMagic
  {
    // Exact "RAID SUMMARY" marker is required by the existing Monitor logs readers.
    public static string FormatRaidSummaryTitle(string descriptiveName, int raidNumber)
    {
      string label = String.IsNullOrWhiteSpace(descriptiveName) ? "" :
        String.Join(" ", descriptiveName.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
      return " " + (label.Length == 0 ? "" : label + " ") +
        "RAID SUMMARY #" + raidNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ";
    }

    public PTMagic(LogHelper log, Func<ConfigurationPayload, ConfigurationDeliveryResult> configurationSender = null,
      Func<bool, ConfigurationDeliveryResult> globalSellOnlyModeSender = null)
    {
      this.Log = log;
      _raidMetricWarnings = new RaidMetricWarnings(line => this.Log.DoLogDebug(line));
      _configurationSender = configurationSender;
      _globalSellOnlyModeSender = globalSellOnlyModeSender;
    }
    
    #region Properties
    private LogHelper _log;
    private PTMagicConfiguration _systemConfiguration;
    private System.Timers.Timer _timer;
    private Summary _lastRuntimeSummary = null;
    private int _state = 0;
    private int _runCount = 0;
    private int _totalElapsedSeconds = 0;
    private bool _globalSettingWritten = false;
    private bool _singleMarketSettingChanged = false;
    private List<KeyValuePair<string, string>> _lastActiveSingleMarketSettings = null;
    private bool _enforceSettingsReapply = false;
    private Lazy<PresetTemplate> _raidTemplate;
    private PresetTemplate _lastTemplate;
    private int _templateEdit;

    private DateTime _lastRuntime = Constants.confMinDate;
    private DateTime _lastSettingsChange = Constants.confMinDate;
    private DateTime _lastSettingFileCheck = Constants.confMinDate;
    private DateTime _lastVersionCheck = Constants.confMinDate;
    private DateTime _lastFiatCurrencyCheck = Constants.confMinDate;
    private string _activeSettingName = "";
    private GlobalSetting _activeSetting = null;
    private string _defaultSettingName = "";
    private string _pairsFileName = "PAIRS.PROPERTIES";
    private string _dcaFileName = "DCA.PROPERTIES";
    private string _indicatorsFileName = "INDICATORS.PROPERTIES";
    private Version _currentVersion = null;
    private string _latestVersion = "";
    private string _lastMainFiatCurrency = "USD";
    private double _lastMainFiatCurrencyExchangeRate = 1;
    private List<SingleMarketSettingSummary> _singleMarketSettingSummaries = new List<SingleMarketSettingSummary>();
    private List<string> _pairsLines = null;
    private List<string> _dcaLines = null;
    private List<string> _indicatorsLines = null;
    private List<string> _exchangeMarketList = null;
    private List<string> _marketList = new List<string>();
    private ConcurrentDictionary<string, MarketInfo> _marketInfos = new ConcurrentDictionary<string, MarketInfo>();
    private Dictionary<string, Market> _recentMarketSnapshots = new Dictionary<string, Market>(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _averageMarketTrendChanges = new Dictionary<string, double>();
    private Dictionary<string, List<MarketTrendChange>> _singleMarketTrendChanges = new Dictionary<string, List<MarketTrendChange>>();
    private Dictionary<string, List<MarketTrendChange>> _globalMarketTrendChanges = new Dictionary<string, List<MarketTrendChange>>();
    private Dictionary<string, int> _singleMarketSettingsCount = new Dictionary<string, int>();
    Dictionary<string, List<SingleMarketSetting>> _triggeredSingleMarketSettings = new Dictionary<string, List<SingleMarketSetting>>();
    private readonly SemaphoreSlim _raidSemaphore = new SemaphoreSlim(1, 1);
    private readonly Core.MarketAnalyzer.MarketData.RaidMetricWarnings _raidMetricWarnings;
    private readonly Func<ConfigurationPayload, ConfigurationDeliveryResult> _configurationSender;
    private readonly Func<bool, ConfigurationDeliveryResult> _globalSellOnlyModeSender;
    private ConfigurationDeliveryCoordinator _configurationDelivery = new ConfigurationDeliveryCoordinator();
    private ConfigurationDeliveryResult _raidDelivery = ConfigurationDeliveryResult.Deferred("No completed raid.");
    private bool _firstSuccessfulRaidPending = true;
    private bool _startupGuardActive;
    private bool _startupGuardPending;
    private bool _startupGuardManualReviewRequired;
    private bool _startupEnableAttemptedThisProcess;
    private int _startupGuardNoticeRaidCount;
    private ConfigurationDeliveryResult _startupGuardDelivery = ConfigurationDeliveryResult.Deferred("No startup global SOM command attempted.");
    private string _startupGuardStatus = "Inactive";
    private bool _selectionIndeterminate;
    private bool _missingGlobalData;
    private string _lastBestAvailableGlobalName = "";
    private bool _provisionalDecision;
    private string _incompleteDataReason = "";
    private bool _smsSuppressed;
    // A single unavailable asset-SMS condition cannot make a conclusive
    // market-wide setting unknown. Protect its own market instead.
    private readonly Dictionary<string, HashSet<string>> _smsUnavailableMarkets =
      new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    private bool _decisionFresh;
    private bool _raidAnalysisBuilt;
    private bool _normalDecisionCommittedThisRaid;
    private bool _historyWritten;
    private DecisionHistoryWriter _decisionHistoryWriter;
    private PairsMetricRecorder _pairsRecorder;
    internal PairsMetricRecorder PairsRecorder => PTMagicConfiguration?.GeneralSettings?.Application?.DecisionHistoryEnabled == true
      ? _pairsRecorder ??= new PairsMetricRecorder() : null;
    private string _deliveryDestinationHash = "";
    private bool? _deliveryTestMode;
    private string _raidId = "";
    private string _desiredGlobalSettingName = "";
    private string _desiredPayloadHash = "";
    private string[] _desiredSms = Array.Empty<string>();
    private GlobalSetting _raidPriorSetting;
    private DateTime _raidPriorSettingsChange;
    private List<SingleMarketSettingSummary> _raidPriorSms;
    private readonly Dictionary<string, DecisionMetricInput> _decisionInputs =
      new Dictionary<string, DecisionMetricInput>(StringComparer.OrdinalIgnoreCase);
    private List<GlobalSettingTriggerSummary> _selectedGlobalTriggerDetails = new List<GlobalSettingTriggerSummary>();
    private string _selectedGlobalTriggerConnection = "";
    private string _selectedGlobalSelectionBasis = "";
    private readonly object _deliveryGate = new object();
    private System.Threading.Timer _freshnessWatchdog;
    private DateTimeOffset _lastFreshAnalysisUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastWatchdogAttemptUtc = DateTimeOffset.MinValue;
    private int? _desiredHeldDefense;
    private string _desiredHeldPolicyHash;
    public ConfigurationDeliveryCoordinator ConfigurationDelivery => _configurationDelivery;

    public LogHelper Log
    {
      get
      {
        return _log;
      }
      set
      {
        _log = value;
      }
    }

    public PTMagicConfiguration PTMagicConfiguration
    {
      get
      {
        return _systemConfiguration;
      }
      set
      {
        _systemConfiguration = value;
      }
    }
    public System.Timers.Timer Timer
    {
      get
      {
        return _timer;
      }
      set
      {
        _timer = value;
      }
    }

    public Summary LastRuntimeSummary
    {
      get
      {
        return _lastRuntimeSummary;
      }
      set
      {
        _lastRuntimeSummary = value;
      }
    }

    public int State
    {
      get
      {
        return _state;
      }
      set
      {
        _state = value;
      }
    }
    public void WriteStateToFile()
    {
      AnalyzerStateFile.Write(Constants.PTMagicPathData, this.State);
    }

    public int RunCount
    {
      get
      {
        return _runCount;
      }
      set
      {
        _runCount = value;
      }
    }

    public int TotalElapsedSeconds
    {
      get
      {
        return _totalElapsedSeconds;
      }
      set
      {
        _totalElapsedSeconds = value;
      }
    }

    public bool GlobalSettingWritten
    {
      get
      {
        return _globalSettingWritten;
      }
      set
      {
        _globalSettingWritten = value;
      }
    }

    public bool SingleMarketSettingChanged
    {
      get
      {
        return _singleMarketSettingChanged;
      }
      set
      {
        _singleMarketSettingChanged = value;
      }
    }

    public bool EnforceSettingsReapply
    {
      get
      {
        return _enforceSettingsReapply;
      }
      set
      {
        _enforceSettingsReapply = value;
      }
    }

    public DateTime LastSettingsChange
    {
      get
      {
        return _lastSettingsChange;
      }
      set
      {
        _lastSettingsChange = value;
      }
    }

    public DateTime LastVersionCheck
    {
      get
      {
        return _lastVersionCheck;
      }
      set
      {
        _lastVersionCheck = value;
      }
    }

    public DateTime LastFiatCurrencyCheck
    {
      get
      {
        return _lastFiatCurrencyCheck;
      }
      set
      {
        _lastFiatCurrencyCheck = value;
      }
    }

    public DateTime LastSettingFileCheck
    {
      get
      {
        return _lastSettingFileCheck;
      }
      set
      {
        _lastSettingFileCheck = value;
      }
    }

    public DateTime LastRuntime
    {
      get
      {
        return _lastRuntime;
      }
      set
      {
        _lastRuntime = value;
      }
    }

    public string DefaultSettingName
    {
      get
      {
        return _defaultSettingName;
      }
      set
      {
        _defaultSettingName = value;
      }
    }

    public GlobalSetting ActiveSetting
    {
      get
      {
        return _activeSetting;
      }
      set
      {
        _activeSetting = value;
      }
    }

    public string ActiveSettingName
    {
      get
      {
        return _activeSettingName;
      }
      set
      {
        _activeSettingName = value;
      }
    }

    public string PairsFileName
    {
      get
      {
        return _pairsFileName;
      }
      set
      {
        _pairsFileName = value;
      }
    }

    public string DCAFileName
    {
      get
      {
        return _dcaFileName;
      }
      set
      {
        _dcaFileName = value;
      }
    }

    public string IndicatorsFileName
    {
      get
      {
        return _indicatorsFileName;
      }
      set
      {
        _indicatorsFileName = value;
      }
    }

    public Version CurrentVersion
    {
      get
      {
        return _currentVersion;
      }
      set
      {
        _currentVersion = value;
      }
    }

    public string LatestVersion
    {
      get
      {
        return _latestVersion;
      }
      set
      {
        _latestVersion = value;
      }
    }

    public string LastMainFiatCurrency
    {
      get
      {
        return _lastMainFiatCurrency;
      }
      set
      {
        _lastMainFiatCurrency = value;
      }
    }

    public double LastMainFiatCurrencyExchangeRate
    {
      get
      {
        return _lastMainFiatCurrencyExchangeRate;
      }
      set
      {
        _lastMainFiatCurrencyExchangeRate = value;
      }
    }

    public List<SingleMarketSettingSummary> SingleMarketSettingSummaries
    {
      get
      {
        return _singleMarketSettingSummaries;
      }
      set
      {
        _singleMarketSettingSummaries = value;
      }
    }

    public List<string> PairsLines
    {
      get
      {
        return _pairsLines;
      }
      set
      {
        _pairsLines = value;
      }
    }

    public List<string> DCALines
    {
      get
      {
        return _dcaLines;
      }
      set
      {
        _dcaLines = value;
      }
    }

    public List<string> IndicatorsLines
    {
      get
      {
        return _indicatorsLines;
      }
      set
      {
        _indicatorsLines = value;
      }
    }

    public List<string> ExchangeMarketList
    {
      get
      {
        return _exchangeMarketList;
      }
      set
      {
        _exchangeMarketList = value;
      }
    }

    public List<string> MarketList
    {
      get
      {
        return _marketList;
      }
      set
      {
        _marketList = value;
      }
    }

    public ConcurrentDictionary<string, MarketInfo> MarketInfos
    {
      get
      {
        return _marketInfos;
      }
      set
      {
        _marketInfos = value;
      }
    }

    public Dictionary<string, List<MarketTrendChange>> SingleMarketTrendChanges
    {
      get
      {
        return _singleMarketTrendChanges;
      }
      set
      {
        _singleMarketTrendChanges = value;
      }
    }

    public Dictionary<string, List<MarketTrendChange>> GlobalMarketTrendChanges
    {
      get
      {
        return _globalMarketTrendChanges;
      }
      set
      {
        _globalMarketTrendChanges = value;
      }
    }

    public Dictionary<string, double> AverageMarketTrendChanges
    {
      get
      {
        return _averageMarketTrendChanges;
      }
      set
      {
        _averageMarketTrendChanges = value;
      }
    }

    public Dictionary<string, int> SingleMarketSettingsCount
    {
      get
      {
        return _singleMarketSettingsCount;
      }
      set
      {
        _singleMarketSettingsCount = value;
      }
    }

    public Dictionary<string, List<SingleMarketSetting>> TriggeredSingleMarketSettings
    {
      get
      {
        return _triggeredSingleMarketSettings;
      }
      set
      {
        _triggeredSingleMarketSettings = value;
      }
    }
    #endregion

    #region PTMagic Startup  Methods

    private static int ExponentialDelay(int failedAttempts, int maxDelayInSeconds = 900)
    {
      //Attempt 1     0s     0s
      //Attempt 2     2s     2s
      //Attempt 3     4s     4s
      //Attempt 4     8s     8s
      //Attempt 5     16s    16s
      //Attempt 6     32s    32s

      //Attempt 7     64s     1m 4s
      //Attempt 8     128s    2m 8s
      //Attempt 9     256s    4m 16s
      //Attempt 10    512     8m 32s
      //Attempt 11    1024    17m 4s

      var delayInSeconds = ((1d / 2d) * (Math.Pow(2d, failedAttempts) - 1d));

      return maxDelayInSeconds < delayInSeconds
          ? maxDelayInSeconds
          : (int)delayInSeconds;
    }

    public bool StartProcess()
    {
      bool result = true;

      this.Log.DoLogInfo("");
      this.Log.DoLogInfo("  ██████╗ ████████╗    ███╗   ███╗ █████╗  ██████╗ ██╗ ██████╗");
      this.Log.DoLogInfo("  ██╔══██╗╚══██╔══╝    ████╗ ████║██╔══██╗██╔════╝ ██║██╔════╝");
      this.Log.DoLogInfo("  ██████╔╝   ██║       ██╔████╔██║███████║██║  ███╗██║██║     ");
      this.Log.DoLogInfo("  ██╔═══╝    ██║       ██║╚██╔╝██║██╔══██║██║   ██║██║██║     ");
      this.Log.DoLogInfo("  ██║        ██║       ██║ ╚═╝ ██║██║  ██║╚██████╔╝██║╚██████╗");
      this.Log.DoLogInfo("  ╚═╝        ╚═╝       ╚═╝     ╚═╝╚═╝  ╚═╝ ╚═════╝ ╚═╝ ╚═════╝");
      this.Log.DoLogInfo("                         Version " + this.CurrentVersion.Major + "." + this.CurrentVersion.Minor + "." + this.CurrentVersion.Build);
      this.Log.DoLogInfo("");
      this.Log.DoLogInfo("Starting PTMagic in " + Directory.GetCurrentDirectory());
      this.Log.DoLogInfo("with .NET Core: " + Path.GetDirectoryName(typeof(object).Assembly.Location));

      if (!this.RunStartupChecks())
      {
        return false;
      }
      if (!this.InitializeConfiguration())
      {
        return false;
      }

      bool configCheckResult = this.RunConfigurationChecks();

      if (!configCheckResult)
      {
        // Config check failed so retry using an exponential back off until it passes; max retry time 15 mins.
        int configRetryCount = 1;
        int delaySeconds;

        while (!configCheckResult)
        {
          delaySeconds = ExponentialDelay(configRetryCount);
          this.Log.DoLogError("Configuration check retry " + configRetryCount + " failed, starting next retry in " + delaySeconds + " seconds...");
          Thread.Sleep(delaySeconds * 1000);

          // Reinit config in case the user changed something
          this.InitializeConfiguration();
          configCheckResult = this.RunConfigurationChecks();
          configRetryCount++;
        }
      }

      this.LastSettingFileCheck = DateTime.UtcNow;

      SettingsFiles.CheckPresets(this.PTMagicConfiguration, this.Log, true);

      // Start the _preset folder file watcher.
      SettingsFiles.PresetFileWatcher.Changed += PresetFileWatcher_OnChanged;
      SettingsFiles.PresetFileWatcher.Created += PresetFileWatcher_OnChanged;
      SettingsFiles.PresetFileWatcher.Deleted += PresetFileWatcher_OnChanged;
      SettingsFiles.PresetFileWatcher.Renamed += PresetFileWatcher_OnChanged;
      SettingsFiles.PresetFileWatcher.EnableRaisingEvents = true;

      // Force settings refresh first time
      EnforceSettingsReapply = true;

      // Set the Active config
      this.ActiveSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(s => s.SettingName.Equals(this.DefaultSettingName, StringComparison.InvariantCultureIgnoreCase));
      this.ActiveSettingName = ActiveSetting.SettingName;
      this.LastSettingsChange = DateTime.UtcNow;
      this.InitializeDeliveryTracking();

      // Start polling
      this.StartPTMagicIntervalTimer();

      return result;
    }

    // File watcher event handlers
    private async void PresetFileWatcher_OnChanged(object source, FileSystemEventArgs e)
    {
      // Editors may write in place or rename a temporary file. Coalesce a burst
      // and let the normal delivery comparison ignore comment-only edits.
      string templatePath = Path.Combine(Directory.GetCurrentDirectory(), Constants.PTMagicPathPresets, PresetTemplate.Folder);
      bool Shared(string path) => String.Equals(Path.GetDirectoryName(path), templatePath, StringComparison.OrdinalIgnoreCase);
      string oldPath = (e as RenamedEventArgs)?.OldFullPath;
      if (Shared(e.FullPath) || (oldPath != null && Shared(oldPath)))
      {
        if ((!PresetTemplate.IsFile(Path.GetFileName(e.FullPath)) && !PresetTemplate.IsFile(Path.GetFileName(oldPath))) ||
            !PresetTemplate.InUse(PTMagicConfiguration.AnalyzerSettings)) return;
        int edit = Interlocked.Increment(ref _templateEdit);
        await Task.Delay(250).ConfigureAwait(false);
        if (edit != Volatile.Read(ref _templateEdit) || State != Constants.PTMagicBotState_Idle) return;
        Log.DoLogInfo("TEMPLATE changed. Rechecking shared preset properties.");
        PTMagicIntervalTimer_Elapsed(source, null);
        return;
      }
      if (e.ChangeType != WatcherChangeTypes.Changed) return;

      // Disable the file watcher whilst we deal with the event
      SettingsFiles.PresetFileWatcher.EnableRaisingEvents = false;

      this.Log.DoLogInfo("Detected a '" + e.ChangeType.ToString() + "' change in the following preset file: " + e.FullPath);

      // Reprocess now
      this.EnforceSettingsReapply = true;
      PTMagicIntervalTimer_Elapsed(new object(), null);

      // Enable the file watcher again
      SettingsFiles.PresetFileWatcher.EnableRaisingEvents = true;
    }

    public bool RunStartupChecks()
    {
      bool result = true;

      // Startup checks
      if (!File.Exists(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "settings.general.json"))
      {
        this.Log.DoLogError("File 'settings.general.json' not found! Please review the setup steps on the wiki and double check every step that involves copying files!");
        result = false;
      }

      if (!File.Exists(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "settings.analyzer.json"))
      {
        this.Log.DoLogError("File 'settings.analyzer.json' not found! Please review the setup steps on the wiki and double check every step that involves copying files!");
        result = false;
      }

      return result;
    }

    public bool InitializeConfiguration()
    {
      bool result = true;

      try
      {
        this.PTMagicConfiguration = new PTMagicConfiguration();

        this.Log.DoLogInfo("Configuration loaded. Found " +
                            this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends != null ? this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Count.ToString() : "0" +
                            " Market Trends, " +
                            this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings != null ? this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Count.ToString() : "0" +
                            " Global Settings and " +
                            this.PTMagicConfiguration.AnalyzerSettings.SingleMarketSettings != null ? this.PTMagicConfiguration.AnalyzerSettings.SingleMarketSettings.Count.ToString() : "0" +
                            " Single Market Settings.");
      }
      catch (Exception ex)
      {
        result = false;
        this.Log.DoLogCritical("Error loading configuration!", ex);
        throw;
      }

      return result;
    }

    public bool RunConfigurationChecks()
    {
      bool result = true;

      foreach (string error in TriggerConfigurationValidator.Validate(this.PTMagicConfiguration.AnalyzerSettings))
      {
        this.Log.DoLogError("Invalid analyzer configuration: " + error);
        result = false;
      }
      foreach (string warning in TriggerConfigurationValidator.GetMetricWarnings(this.PTMagicConfiguration.AnalyzerSettings))
        this.Log.DoLogWarn("Analyzer metric configuration: " + warning);
      if (!result)
      {
        this.Log.DoLogError("Analyzer startup blocked by invalid configuration; no raids will run until corrected.");
        return false;
      }

      if (PresetTemplate.InUse(PTMagicConfiguration.AnalyzerSettings))
      {
        try { PresetTemplate.Load(Directory.GetCurrentDirectory()); }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidOperationException)
        {
          Log.DoLogError("Cannot load shared preset files. " + error.Message);
          return false;
        }
      }

      //Import Initial ProfitTrailer Information(Deactivated for now)
      //SettingsAPI.GetInitialProfitTrailerSettings(this.PTMagicConfiguration);

      // Check for valid default setting
      GlobalSetting defaultSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(s => s.SettingName.Equals("default", StringComparison.InvariantCultureIgnoreCase));
      if (defaultSetting == null)
      {
        defaultSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(s => s.SettingName.IndexOf("default", StringComparison.InvariantCultureIgnoreCase) > -1);
        if (defaultSetting != null)
        {
          this.Log.DoLogDebug("No setting named 'default' found, taking '" + defaultSetting.SettingName + "' as default.");
          this.DefaultSettingName = defaultSetting.SettingName;
        }
        else
        {
          this.Log.DoLogError("No 'default' setting found! Terminating process...");
          result = false;
        }
      }
      else
      {
        this.DefaultSettingName = defaultSetting.SettingName;
      }

      // Check if exchange is valid
      if (!BinanceFuturesAnalyticsRuntime.IsSupportedExchange(
        this.PTMagicConfiguration.GeneralSettings.Application.Exchange))
      {
        this.Log.DoLogError("Exchange '" + this.PTMagicConfiguration.GeneralSettings.Application.Exchange + "' specified in settings.general.json is invalid! Terminating process...");
        result = false;
      }

      // Check if the program is enabled
      if (this.PTMagicConfiguration.GeneralSettings.Application.IsEnabled)
      {
        result = RunProfitTrailerSettingsAPIChecks() && result;
        try
        {
          if (this.PTMagicConfiguration.GeneralSettings.Application.TestMode) 
          {
            this.Log.DoLogWarn("TESTMODE ENABLED - No PT settings will be changed!");
          }
        }
        catch (System.NullReferenceException)
        {
          this.Log.DoLogError("PTM failed to read the General Settings file. That means something in the file is either missing or incorrect. If this happend after an update please take a look at the release notes at: https://github.com/PTMagicians/PTMagic/releases");
          Console.WriteLine("Press enter to close the Application...");
          Console.ReadLine();
          Environment.Exit(0);
        }
      }
      else
      {
        this.Log.DoLogWarn("PTMagic is disabled.  The scheduled raid was skipped.");
        result = false;
      }

      return result;
    }

    private bool RunProfitTrailerSettingsAPIChecks()
    {
      bool result = true;

      this.Log.DoLogInfo("========== STARTING CHECKS FOR Profit Trailer ==========");

      // Check for PT license key
      if (!String.IsNullOrEmpty(this.PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerLicense))
      {
        this.Log.DoLogInfo("Profit Trailer check: Profit Trailer license found");
      }
      else
      {
        this.Log.DoLogError("Profit Trailer check: No Profit Trailer license key specified! The license key is necessary to adjust your Profit Trailer settings");
        result = false;
      }

      //Check for ptServerAPIToken
      if (!String.IsNullOrEmpty(this.PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerServerAPIToken))
      {
        this.Log.DoLogInfo("Profit Trailer check: Profit Trailer Server API Token Specified");
      }
      else
      {
        this.Log.DoLogError("Profit Trailer check: No Server API Token specified. Please configure ProfitTrailerServerAPIToken in settings.general.json , ensuring it has to be the same Token as in the Profit Trailer Config File!");
        result = false;
      }

      // Check for PT default setting key
      if (!String.IsNullOrEmpty(this.PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName))
      {
        this.Log.DoLogInfo("Profit Trailer check: Profit Trailer default setting name specified");
      }
      else
      {
        this.Log.DoLogError("Profit Trailer check: No Profit Trailer default setting name specified! The default setting name is necessary to adjust your Profit Trailer settings since 2.0");
        result = false;
      }

      // Check for PT monitor
      if (!String.IsNullOrEmpty(this.PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerMonitorURL))
      {
        this.Log.DoLogInfo("Profit Trailer check: Profit Trailer monitor URL found");
      }
      else
      {
        this.Log.DoLogError("Profit Trailer check: No Profit Trailer monitor URL specified! The monitor URL is necessary to adjust your Profit Trailer settings since 2.0");
        result = false;
      }

      // Check if PT monitor is reachable
      if (SystemHelper.UrlIsReachable(this.PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerMonitorURL))
      {
        this.Log.DoLogInfo("Profit Trailer check: Profit Trailer monitor connection test succeeded");
      }
      else
      {
        this.Log.DoLogError("Profit Trailer check: Your Profit Trailer monitor (" + this.PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerMonitorURL + ") is not available! Make sure your Profit Trailer bot is up and running and your monitor is accessible.");
        result = false;
      }

      if (result)
      {
        this.Log.DoLogInfo("========== CHECKS FOR Profit Trailer COMPLETED! ==========");
      }
      else
      {
        this.Log.DoLogInfo("========== CHECKS FOR Profit Trailer FAILED! ==========");
      }

      return result;
    }

    private readonly object _scheduleLock = new object();

    private void ConfigureRaidTimer()
    {
      var analyzer = PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer;
      var app = PTMagicConfiguration.GeneralSettings.Application;
      int minutes = analyzer.IntervalMinutes;
      bool aligned = CandleRaidSchedule.Aligned(app.Exchange, minutes, analyzer.CandleIntervalMinutes);
      TimeSpan offset = aligned ? CandleRaidSchedule.Offset(app.InstanceName, Directory.GetCurrentDirectory()) : TimeSpan.Zero;
      lock (_scheduleLock)
      {
        var timer = new System.Timers.Timer(TimeSpan.FromMinutes(minutes).TotalMilliseconds)
          { AutoReset = !aligned };
        if (aligned)
        {
          var now = DateTimeOffset.UtcNow;
          DateTimeOffset due = CandleRaidSchedule.Next(now, minutes, offset);
          timer.Interval = (due - now).TotalMilliseconds;
          timer.Elapsed += (sender, args) =>
          {
            lock (_scheduleLock)
            {
              if (!ReferenceEquals(timer, this.Timer)) return;
              var fired = DateTimeOffset.UtcNow;
              // Timers may wake early. A delayed tick skips missed closes.
              bool ready = fired >= due;
              if (ready || due - fired > TimeSpan.FromMinutes(minutes) + offset)
                due = CandleRaidSchedule.Next(fired, minutes, offset);
              timer.Interval = Math.Max(1, Math.Ceiling((due - fired).TotalMilliseconds));
              timer.Start();
              if (!ready || _raidSemaphore.CurrentCount == 0) return;
              if (_normalDecisionCommittedThisRaid && !EnforceSettingsReapply &&
                CandleRaidSchedule.AlreadyObserved(BinanceFuturesAnalyticsRuntime.CurrentRaidAsOfUtc, fired, minutes))
                return;
            }
            PTMagicIntervalTimer_Elapsed(sender, args);
          };
          Log.DoLogInfo("Analyzer aligned to " + minutes + "m UTC closes, offset " +
            offset.TotalMilliseconds + "ms, next scheduled start " + due.ToString("O") + ".");
        }
        else timer.Elapsed += PTMagicIntervalTimer_Elapsed;
        this.Timer?.Dispose();
        this.Timer = timer;
        timer.Start();
      }
    }

    private void LogCandleTiming(DateTimeOffset? observed, DateTimeOffset decision, DateTimeOffset completed)
    {
      var app = PTMagicConfiguration.GeneralSettings.Application;
      if (!observed.HasValue || observed.Value.UtcDateTime < this.LastRuntime ||
          !String.Equals(app.Exchange, "BinanceFutures", StringComparison.OrdinalIgnoreCase)) return;
      int minutes = PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.CandleIntervalMinutes;
      var boundary = CandleRaidSchedule.Boundary(observed.Value, minutes);
      bool confirmed = _raidDelivery.Succeeded && _raidDelivery.Attempted && !_raidDelivery.Simulated;
      string status = confirmed ? "acknowledged" : !_raidDelivery.Succeeded ? "unconfirmed" :
        _raidDelivery.Simulated ? "preview" : "unchanged";
      long Since(DateTimeOffset time) => (long)(time - boundary).TotalMilliseconds;
      Log.DoLogInfo("CANDLE TIMING - instance=" + app.InstanceName + ", raid=" + _raidId +
        ", boundary=" + boundary.ToString("O") + ", startMs=" + Since(new DateTimeOffset(this.LastRuntime)) +
        ", observationMs=" + Since(observed.Value) + ", decisionMs=" + Since(decision) +
        ", delivery=" + status + (confirmed ? ", acknowledgementMs=" + Since(completed) : ""));
    }

    public void StartPTMagicIntervalTimer()
    {
      ConfigureRaidTimer();
      _freshnessWatchdog?.Dispose();
      _lastFreshAnalysisUtc = DateTimeOffset.UtcNow;
      _freshnessWatchdog = new System.Threading.Timer(_ => WatchdogTick(), null,
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

      this.Log.DoLogInfo("Checking market trends every " + this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.IntervalMinutes.ToString() + " minutes...");

      // Fire the first start immediately
      this.PTMagicIntervalTimer_Elapsed(null, null);
    }
    #endregion

    #region PTMagic Interval Methods



    public async void PTMagicIntervalTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
    {
      // Check if the bot is idle
      if (this.State == Constants.PTMagicBotState_Idle)
      {
        if (!await _raidSemaphore.WaitAsync(0).ConfigureAwait(false))
        {
          return;
        }

        using var usage = new BinanceRaidUsage();
        try
        {
          try
          {
            // Change state to "Running"
            this.State = Constants.PTMagicBotState_Running;
            this.WriteStateToFile();
            this.RunCount++;
            this.LastRuntime = DateTime.UtcNow;
            var raidClock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan previousStage = TimeSpan.Zero;
            void RaidStage(string stage)
            {
              TimeSpan elapsed = raidClock.Elapsed;
              this.Log.DoLogInfo("RAID TIMING - " + stage + ": " +
                (elapsed - previousStage).TotalSeconds.ToString("0.###",
                  System.Globalization.CultureInfo.InvariantCulture) +
                "s; cumulative=" + elapsed.TotalSeconds.ToString("0.###",
                  System.Globalization.CultureInfo.InvariantCulture) + "s.");
              previousStage = elapsed;
            }
            _raidId = Guid.NewGuid().ToString("N");
            _historyWritten = false;
            _raidAnalysisBuilt = false;
            _normalDecisionCommittedThisRaid = false;
            _selectionIndeterminate = false;
            _missingGlobalData = false;
            _provisionalDecision = false;
            _incompleteDataReason = "";
            _smsSuppressed = false;
            _smsUnavailableMarkets.Clear();
            _decisionFresh = false;
            _decisionInputs.Clear();
            _pairsRecorder = null;
            _desiredPayloadHash = "";
            _desiredHeldDefense = null;
            _desiredHeldPolicyHash = null;
            _desiredSms = Array.Empty<string>();
            _desiredGlobalSettingName = this.ActiveSettingName;
            _raidPriorSetting = this.ActiveSetting;
            _raidPriorSettingsChange = this.LastSettingsChange;
            _raidPriorSms = null;
            _raidDelivery = ConfigurationDeliveryResult.Deferred("Raid has not completed.");

            this.EnforceSettingsReapply = this.HaveSettingsChanged() || this.EnforceSettingsReapply;

            if (PTMagicConfiguration.GeneralSettings.Application.IsEnabled)
            {
              // Validate settings
              this.ValidateSettings();
              // Bootstrap, a Global switch and a late FAILSAFE must use the same shared values.
              if (!PresetTemplate.InUse(PTMagicConfiguration.AnalyzerSettings)) _lastTemplate = null;
              _raidTemplate = new Lazy<PresetTemplate>(() => PresetTemplate.Load(Directory.GetCurrentDirectory(), _lastTemplate));
              this.EnsureDeliveryContext();
              _raidPriorSetting = this.ActiveSetting;
              _raidPriorSettingsChange = this.LastSettingsChange;

              // Start the process
              this.Log.DoLogInfo("");
              this.Log.DoLogInfo("##########################################################");
              this.Log.DoLogInfo("#********************************************************#");
              this.Log.DoLogInfo("Starting market trend check with Version " + this.CurrentVersion.Major + "." + this.CurrentVersion.Minor + "." + this.CurrentVersion.Build);

              // Initialise the last runtime summary              
              this.LastRuntimeSummary = new Summary();
              this._raidMetricWarnings.Reset();
              this.LastRuntimeSummary.LastRuntime = this.LastRuntime;
              SetRuntimeIdentity(this.LastRuntimeSummary);
              this.Log.DoLogInfo("Source revision: " + this.LastRuntimeSummary.SourceRevision);

              // The native global SOM command changes no preset or property.
              // Protect new and DCA buys before compilation/network bootstrap.
              this.EnsureStartupSellOnlyMode();
              this.CountStartupSomNoticeRaid();

              // Load current PT files
              this.LoadCurrentProfitTrailerProperties();

              // Loading SMS Summaries
              this.LoadSMSSummaries();
              _raidPriorSms = JsonConvert.DeserializeObject<List<SingleMarketSettingSummary>>(
                JsonConvert.SerializeObject(this.SingleMarketSettingSummaries));

              // Check for latest GitHub version after the startup guard is confirmed.
              await this.CheckLatestGitHubVersionAsync(this.LastRuntimeSummary.Version).ConfigureAwait(false);
              RaidStage("startup, guard, and version check");

              // Get saved market info
              this.MarketInfos = BaseAnalyzer.GetMarketInfosFromFile(this.PTMagicConfiguration, this.Log);

              // Build exchange market data
              await this.BuildMarketDataAsync().ConfigureAwait(false);
              RaidStage("exchange metadata and normalized candle acquisition");

              // Get markets from PT properties
              this.BuildMarketList();
              this.ValidateMarketList();

              bool normalizedExchange = BinanceFuturesAnalyticsRuntime.IsSupportedExchange(
                this.PTMagicConfiguration.GeneralSettings.Application.Exchange);
              // Futures freezes its metadata-qualified universe in GetMarketPairs.
              // Spot and Binance US freeze their exchange-eligible population here.
              if (normalizedExchange && !this.PTMagicConfiguration.GeneralSettings.Application.Exchange
                .Equals("BinanceFutures", StringComparison.OrdinalIgnoreCase))
              {
                BinanceFuturesAnalyticsRuntime.FreezeAnalyzerUniverse(
                  this.PairsLines, this.PTMagicConfiguration, this.Log);
              }
              this.InitializeMarketTrendData();
              RaidStage("universe and legacy trend preparation");

              if (normalizedExchange)
              {
                await BinanceFuturesAnalyticsRuntime.RefreshFundingHistoriesAsync(
                  this.PTMagicConfiguration, this.Log, this._recentMarketSnapshots).ConfigureAwait(false);
                RaidStage("funding history acquisition");
                BinanceFuturesAnalyticsRuntime.EvaluateConfiguredMarketTrends(
                  this.GlobalMarketTrendChanges, this.SingleMarketTrendChanges,
                  this.PTMagicConfiguration, this.Log, this._recentMarketSnapshots);
                foreach (string noTrade in this._raidMetricWarnings.BuildNoTradeDebugLines(
                  BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses))
                  this.Log.DoLogDebug(noTrade);
                RaidStage("configured MarketTrend metric evaluations");
                this.ApplyNormalizedPriceTrends();
                MarketTrendAnalyticsMonitorExporter.SaveCurrentRuntimeSnapshot(this.Log);
                RaidStage("trend overlay and Monitor snapshot");
              }
              _raidAnalysisBuilt = true;
              _decisionFresh = this.IsRaidFresh(out string raidFreshnessReason);
              if (!_decisionFresh) this._raidMetricWarnings.ReportGlobalDecision(raidFreshnessReason);

              // Check for global settings triggers
              GlobalSetting triggeredSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(s => s.SettingName.Equals(this.DefaultSettingName, StringComparison.InvariantCultureIgnoreCase));
              List<string> matchedTriggers = new List<string>();
              this.CheckGlobalSettingsTriggers(ref triggeredSetting, ref matchedTriggers);
              RaidStage("GlobalSetting trigger evaluation");
              string previousActiveSettingName;
              // Update the heartbeat under the same lock used by the watchdog.
              lock (_deliveryGate)
              {
                _decisionFresh = this.IsRaidFresh(out raidFreshnessReason);
                if (_decisionFresh)
                  _lastFreshAnalysisUtc = BinanceFuturesAnalyticsRuntime.CurrentRaidAsOfUtc ?? DateTimeOffset.UtcNow;
                previousActiveSettingName = this.ActiveSettingName;
                _provisionalDecision = !_decisionFresh || _missingGlobalData || _selectionIndeterminate;
                if (_provisionalDecision)
                {
                  GlobalSetting failSafe = FindFailSafe();
                  if (failSafe != null) triggeredSetting = failSafe;
                }
                this.ActivateSetting(ref triggeredSetting, ref matchedTriggers);
              }

              // The Global is now final, including flood protection. Its compiled
              // numeric floor is preserved; asset-specific defenses follow this overlay.
              if (_decisionFresh) ApplyHeldMarketDefense();

              // Fresh best-available Globals without FAILSAFE still have usable
              // asset observations. Evaluate SMS with its local unknown safeguards.
              if (_decisionFresh && !IncompleteGlobalPolicy.IsFailSafe(triggeredSetting.SettingName))
                this.ApplySingleMarketSettings();
              else ResetProvisionalSms();
              RaidStage("SMS selection (skipped when stale)");

              // Ignore quarterly futures
              if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("BinanceFutures", StringComparison.InvariantCultureIgnoreCase))
              {
                // Find all quarterly futures pairs
                var results = this.MarketList.FindAll(m => m.Contains("_", StringComparison.InvariantCultureIgnoreCase));

                // Create the settings lines to disable trading
                if (results.Count > 0)
                {
                  this.PairsLines.AddRange(new string[] {
                    "",
                    "# BinanceFutures Quarterly Contracts - Ignore list:",
                    "###################################################"
                  });

                  foreach (var marketPair in results)
                  {
                    this.PairsLines.Add(String.Format("{0}_trading_enabled = false", marketPair));
                  }
                }
              }

              // Save new properties to Profit Trailer
              this.SaveProfitTrailerProperties();
              RaidStage("configuration decision and delivery");
              bool globalSettingSwitchedThisRaid = _normalDecisionCommittedThisRaid && !String.Equals(
                previousActiveSettingName, this.ActiveSettingName, StringComparison.OrdinalIgnoreCase);

              // Save Single Market Settings Summary
              if (_normalDecisionCommittedThisRaid) this.SaveSingleMarketSettingsSummary();

              // Claculate raid time
              DateTime endTime = DateTime.UtcNow;
              int elapsedSeconds = (int)Math.Round(endTime.Subtract(this.LastRuntime).TotalSeconds, 0);
              this.TotalElapsedSeconds += elapsedSeconds;

              // Save Runtime Summary
              this.SaveRuntimeSummary(elapsedSeconds);
              this.RecordDecisionHistory();

              // Keep the exact RAID SUMMARY marker for existing Monitor log parsing.
              // Widen only for descriptive names that exceed the original 58-character banner.
              string raidSummaryTitle = FormatRaidSummaryTitle(
                this.PTMagicConfiguration.AnalyzerSettings?.MarketAnalyzer?.DescriptiveName,
                this.RunCount);
              int raidSummaryInnerWidth = Math.Max(56, raidSummaryTitle.Length);
              string raidSummaryBorder = new string('#', raidSummaryInnerWidth + 2);
              this.Log.DoLogInfo(raidSummaryBorder);
              this.Log.DoLogInfo("#" +
                raidSummaryTitle.PadLeft((raidSummaryInnerWidth + raidSummaryTitle.Length) / 2, '*')
                  .PadRight(raidSummaryInnerWidth, '*') + "#");
              this.Log.DoLogInfo("+ PT Magic Version: " + this.LastRuntimeSummary.Version +
                " (Build " + this.LastRuntimeSummary.BuildNumber + ")");
              if (!SystemHelper.IsRecentVersion(this.LastRuntimeSummary.Version, this.LatestVersion))
              {
                this.Log.DoLogWarn("+ Your version is out of date! The most recent version is " + this.LatestVersion);
              }
              this.Log.DoLogInfo("+ Instance name: " + PTMagicConfiguration.GeneralSettings.Application.InstanceName);
              this.Log.DoLogInfo("+ Time spent: " + SystemHelper.GetProperDurationTime(elapsedSeconds));
              this.Log.DoLogInfo("+ Selected setting: " + _desiredGlobalSettingName);
              string confirmedText = "+ Confirmed PT setting: " +
                (String.IsNullOrWhiteSpace(this.LastRuntimeSummary.AppliedGlobalSettingName)
                  ? "unknown" : this.LastRuntimeSummary.AppliedGlobalSettingName);
              if (this.LastRuntimeSummary.ConfirmedIncompleteData)
              {
                this.Log.DoLogWarn(confirmedText + " (Incomplete Data)");
                this.Log.DoLogWarn("+ Incomplete Data reason: " +
                  (String.IsNullOrWhiteSpace(this.LastRuntimeSummary.ConfirmedIncompleteDataReason)
                    ? "Previous acknowledged provisional configuration (reason not recorded by its build)."
                    : this.LastRuntimeSummary.ConfirmedIncompleteDataReason));
              }
              else
                this.Log.DoLogInfo(confirmedText);
              string deliverySummary = "+ Configuration delivery: " + _raidDelivery.Status +
                (this.LastRuntimeSummary.ConfirmedIncompleteData ? " (Incomplete Data)" : "");
              if ((_raidDelivery.Attempted && !_raidDelivery.Succeeded) ||
                  this.LastRuntimeSummary.ConfirmedIncompleteData)
                this.Log.DoLogWarn(deliverySummary);
              else
                this.Log.DoLogInfo(deliverySummary);
              this.Log.DoLogInfo("+ Startup global SOM: " + _startupGuardStatus
                + (this.PTMagicConfiguration.GeneralSettings.Application.TestMode ? " (TestMode preview)" : ""));
              if (this.ShouldShowStartupSomNotice())
                this.Log.DoLogWarn("+ PT: SOM WARNING (startup raid " + _startupGuardNoticeRaidCount +
                  "/2): PTMagic requested global SOM ON. PTMagic will NOT turn it OFF. " +
                  "Review and manually disable SOM in ProfitTrailer when ready to resume buying.");
              this.Log.DoLogInfo("+ Global setting switched: " + (globalSettingSwitchedThisRaid ? "Yes" : "No") + ((this.LastRuntimeSummary.FloodProtectedSetting != null) ? " (Flood protection!)" : ""));
              this.Log.DoLogInfo("+ Global setting reapplied: " + ((_normalDecisionCommittedThisRaid && this.GlobalSettingWritten && !globalSettingSwitchedThisRaid) ? "Yes" : "No"));
              this.Log.DoLogInfo("+ Single Market Settings changed: " + (this.SingleMarketSettingChanged ? "Yes" : "No"));
              this.Log.DoLogInfo("+ PT Config updated: " + ((_raidDelivery.Succeeded && _raidDelivery.Attempted && !_raidDelivery.Simulated) ? "Yes" : "No") + ((this.PTMagicConfiguration.GeneralSettings.Application.TestMode) ? " - TESTMODE active" : ""));
              if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("BinanceFutures", StringComparison.OrdinalIgnoreCase))
              {
                this.Log.DoLogInfo("+ Underlying types evaluated (MarketTrends and SMS): " +
                  BinanceFuturesMarketUniverse.DescribeEvaluatedUnderlyingTypes(BinanceFuturesAnalyticsRuntime.CurrentUniverse));
                this.Log.DoLogInfo("+ SMS eligibility: all other underlying types excluded.");
              }
              this.Log.DoLogInfo("+ Markets with active single market settings: " + this.TriggeredSingleMarketSettings.Count.ToString());
              // Group metric problems here instead of repeating per-pair trigger warnings.
              if (BinanceFuturesAnalyticsRuntime.IsSupportedExchange(this.PTMagicConfiguration.GeneralSettings.Application.Exchange))
              {
                var timeframeIssues = MarketTrendTimeframe.GetIssues(this.PTMagicConfiguration.AnalyzerSettings);
                this.Log.DoLogInfo("+ OHLCV candle interval: " +
                  this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.CandleIntervalMinutes + "m");
                if (timeframeIssues.Count > 0)
                {
                  this.Log.DoLogWarn("+ Invalid MarketTrends: " + timeframeIssues.Count + " (" +
                    String.Join(", ", timeframeIssues.Select(issue => issue.TrendName)) + "); affected GlobalSettings: " +
                    timeframeIssues.SelectMany(issue => issue.GlobalSettings).Distinct(StringComparer.OrdinalIgnoreCase).Count() +
                    "; affected SMS (including OffTriggers): " +
                    timeframeIssues.SelectMany(issue => issue.SingleMarketSettings).Distinct(StringComparer.OrdinalIgnoreCase).Count() +
                    "; affected held-defense levels: " + timeframeIssues.SelectMany(issue => issue.HeldDefenseLevels).Distinct().Count() +
                    ". Continuing with available evidence under existing FAILSAFE policy.");
                }
                IReadOnlyDictionary<string, Core.MarketAnalyzer.MarketData.MarketTrendAnalysisSnapshot> analyses =
                  Core.MarketAnalyzer.MarketData.BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses;
                // Only Futures supplies verified onboard dates; do not infer
                // listing age from a short local cache or suppress Spot/US warnings.
                Core.MarketAnalyzer.MarketData.NewMarketHistoryClassification newMarketHistory =
                  this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals(
                    "BinanceFutures", StringComparison.OrdinalIgnoreCase)
                    ? Core.MarketAnalyzer.MarketData.NewMarketHistoryClassification.Analyze(
                        analyses, Core.MarketAnalyzer.MarketData.BinanceFuturesAnalyticsRuntime.DataService.Store,
                        Core.MarketAnalyzer.BinanceFuturesMarketUniverse.GetOnboardDateUtc,
                        sourceInterval: MarketTrendTimeframe.SourceInterval(
                          this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.CandleIntervalMinutes),
                        deltas: BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses)
                    : null;
                IReadOnlyList<string> warnings = this._raidMetricWarnings.BuildLines(analyses, newMarketHistory,
                  BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses);
                // Caller details were logged while SMS conditions were evaluated.
                // The RAID SUMMARY contains only the short INFO aggregate.
                foreach (string flatPathInfo in this._raidMetricWarnings.BuildFlatPathInfoLines(BinanceFuturesAnalyticsRuntime.CurrentDeltaAnalyses))
                  this.Log.DoLogInfo(flatPathInfo);
                foreach (string newMarketInfo in this._raidMetricWarnings.BuildNewMarketInfoLines(newMarketHistory))
                  this.Log.DoLogInfo(newMarketInfo);
                foreach (var analysis in analyses.Values)
                  foreach (var metric in analysis.MarketMetrics.Where(m => m.Value?.VolumeCoverage?.IsPartial == true))
                  {
                    var coverage = metric.Value.VolumeCoverage;
                    this.Log.DoLogInfo("+ Volume coverage: " + analysis.MarketTrendName + "/" + metric.Key +
                      " " + metric.Value.SampleCount + "/" + metric.Value.EligibleSampleCount +
                      ", economic=" + (coverage.EstimatedVolumeWeightedCoveragePercent?.ToString("0.##") ?? "unknown") +
                      "%, valid=" + metric.Value.IsValid + ", excluded=" + String.Join(",", coverage.ExcludedAssets));
                  }
                if (warnings.Count > 0)
                {
                  foreach (string warning in warnings)
                  {
                    this.Log.DoLogWarn(warning);
                  }
                }
                else if (analyses.Count > 0)
                {
                  this.Log.DoLogInfo("+ Metric warnings: none");
                }
              }

              this.Log.DoLogInfo("");
              this.Log.DoLogInfo("DO NOT CLOSE THIS WINDOW! THIS IS THE BOT THAT ANALYZES TRENDS AND CHANGES SETTINGS!");
              this.Log.DoLogInfo("");
              this.Log.DoLogInfo("#" + new string('*', raidSummaryInnerWidth) + "#");
              this.Log.DoLogInfo(raidSummaryBorder);
              this.Log.DoLogInfo("");
            }
            else
            {
              this.State = Constants.PTMagicBotState_Idle;
              Log.DoLogWarn("PTMagic is disabled.  The scheduled raid was skipped.");
            }
          }
          catch (Exception ex)
          {
            if (!_normalDecisionCommittedThisRaid)
            {
              this.RestoreRaidState();
              if (_raidDelivery.Succeeded) _raidDelivery = ConfigurationDeliveryResult.Deferred("Raid failed before a normal configuration could be committed.");
              this.UpdateDeliverySummary();
            }
            this.PersistFailedRaidSummary();
            this.RecordDecisionHistory(ex.GetType().Name);
            WatchdogTick(force: true);
            // Error
            this.Log.DoLogCritical("A error occurred during the raid, the raid did not complete, but will try again next interval!", ex);
          }
          finally
          {
            string requests = usage.Summary();
            if (requests.Length > 0)
              this.Log.DoLogInfo("BINANCE USAGE - instance=" + PTMagicConfiguration.GeneralSettings.Application.InstanceName +
                ", raid=" + _raidId + ", " + requests);
            this.RecordDecisionHistory();
            // Cleanup to free memory in between intervals
            this.Cleanup();

            // Change state to Finished / Stopped
            this.State = Constants.PTMagicBotState_Idle;
            this.WriteStateToFile();
          }
        }
        finally
        {
          _raidSemaphore.Release();
        }
      }
      else
      {
        if (this.RunCount > 1)
        {
          Log.DoLogWarn("PTMagic has been raiding since " + this.LastRuntime.ToLocalTime().ToString() + ".  Checking things...");

          if (File.Exists(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + Constants.PTMagicPathData + Path.DirectorySeparatorChar + "LastRuntimeSummary.json"))
          {
            FileInfo fiLastSummary = new FileInfo(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + Constants.PTMagicPathData + Path.DirectorySeparatorChar + "LastRuntimeSummary.json");
            if (fiLastSummary.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-(this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.IntervalMinutes * 2)))
            {
              Log.DoLogWarn("PTMagic raid " + this.RunCount.ToString() + " is taking longer than expected.  Consider increasing your IntervalMinues setting, reducing other processes on your PC, or raising PTMagic's priority.");
              this.State = Constants.PTMagicBotState_Idle;
              this.WriteStateToFile();
              Log.DoLogInfo("PTMagic status reset, waiting for the next raid to be good to go again.");
            }
          }
          else
          {
            Log.DoLogWarn("No LastRuntimeSummary.json found after raid " + this.RunCount.ToString() + ", trying to reset PT Magic status...");
            this.State = Constants.PTMagicBotState_Idle;
            this.WriteStateToFile();
            Log.DoLogInfo("PTMagic status reset, waiting for the next raid to be good to go again.");
          }
        }
      }
    }

    private bool HaveSettingsChanged()
    {
      bool result = false;

      FileInfo generalSettingsFile = new FileInfo(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "settings.general.json");
      FileInfo analyzerSettingsFile = new FileInfo(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "settings.analyzer.json");
      if (generalSettingsFile.LastWriteTimeUtc > this.LastSettingFileCheck || analyzerSettingsFile.LastWriteTimeUtc > this.LastSettingFileCheck)
      {
        Log.DoLogInfo("Detected configuration changes. Reloading settings...");

        try
        {
          var candidate = new PTMagicConfiguration();
          if (!MarketTrendTimeframe.IsSupportedSource(candidate.AnalyzerSettings.MarketAnalyzer.CandleIntervalMinutes))
          {
            Log.DoLogError("Rejected Analyzer reload: MarketAnalyzer.CandleIntervalMinutes=" +
              candidate.AnalyzerSettings.MarketAnalyzer.CandleIntervalMinutes +
              " is invalid; select 3 or 5. Retaining the previous configuration and candle resolution.");
            return false;
          }
          var prior = PTMagicConfiguration;
          PTMagicConfiguration = candidate;

          GlobalSetting defaultSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(s => s.SettingName.Equals("default", StringComparison.InvariantCultureIgnoreCase));
          if (defaultSetting == null)
          {
            defaultSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(s => s.SettingName.IndexOf("default", StringComparison.InvariantCultureIgnoreCase) > -1);
            if (defaultSetting != null)
            {
              Log.DoLogDebug("No setting named 'default' found, taking '" + defaultSetting.SettingName + "' as default.");
              this.DefaultSettingName = defaultSetting.SettingName;
            }
            else
            {
              Log.DoLogError("No 'default' setting found! Terminating process...");
              this.Timer.Stop();
              Exception ex = new Exception("No 'default' setting found!Terminating process...");
              throw ex;
            }
          }
          else
          {
            this.DefaultSettingName = defaultSetting.SettingName;
          }

          Log.DoLogInfo("New configuration reloaded.");
          this.LastSettingFileCheck = DateTime.UtcNow;
          result = true;

          var oldSchedule = prior.AnalyzerSettings.MarketAnalyzer;
          var newSchedule = candidate.AnalyzerSettings.MarketAnalyzer;
          if (oldSchedule.IntervalMinutes != newSchedule.IntervalMinutes ||
              oldSchedule.CandleIntervalMinutes != newSchedule.CandleIntervalMinutes ||
              prior.GeneralSettings.Application.Exchange != candidate.GeneralSettings.Application.Exchange ||
              prior.GeneralSettings.Application.InstanceName != candidate.GeneralSettings.Application.InstanceName)
            ConfigureRaidTimer();

          SettingsFiles.CheckPresets(this.PTMagicConfiguration, this.Log, true);
        }
        catch (Exception ex)
        {
          Log.DoLogCritical("Error loading new configuration! " + ex.Message, ex);
        }
      }
      else
      {
        result = SettingsFiles.CheckPresets(this.PTMagicConfiguration, this.Log, false);
      }

      return result;
    }

    private void ValidateSettings()
    {
      TriggerConfigurationValidator.ThrowIfInvalid(this.PTMagicConfiguration.AnalyzerSettings);
      if (this.EnforceSettingsReapply)
        foreach (string warning in TriggerConfigurationValidator.GetMetricWarnings(this.PTMagicConfiguration.AnalyzerSettings))
          this.Log.DoLogWarn("Analyzer metric configuration: " + warning);
      Application application = this.PTMagicConfiguration.GeneralSettings.Application;
      if (application.MaxAnalysisAgeSeconds < 1 || application.MaxAnalysisAgeSeconds > 86400)
        throw new InvalidOperationException("MaxAnalysisAgeSeconds must be between 1 and 86400.");
      if (application.HistoryRetentionDays < 1 || application.HistoryRetentionDays > 3650)
        throw new InvalidOperationException("HistoryRetentionDays must be between 1 and 3650 days.");
      //Reimport Initial ProfitTrailer Information(Deactivated for now)
      //SettingsAPI.GetInitialProfitTrailerSettings(this.PTMagicConfiguration);

      // Check for a valid exchange
      if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange == null)
      {
        Log.DoLogError("Your setting for Application.Exchange in settings.general.json is invalid (null)! Terminating process.");
        this.Timer.Stop();
        Exception ex = new Exception("Your setting for Application.Exchange in settings.general.json is invalid (null)! Terminating process.");
        throw ex;
      }
      else
      {
        if (String.IsNullOrEmpty(this.PTMagicConfiguration.GeneralSettings.Application.Exchange))
        {
          Log.DoLogError("Your setting for Application.Exchange in settings.general.json is invalid (empty)! Terminating process.");
          this.Timer.Stop();
          Exception ex = new Exception("Your setting for Application.Exchange in settings.general.json is invalid (empty)! Terminating process.");
          throw ex;
        }
        else
        {
          if (!BinanceFuturesAnalyticsRuntime.IsSupportedExchange(
             this.PTMagicConfiguration.GeneralSettings.Application.Exchange))
          {
            Log.DoLogError("Your setting for Application.Exchange in settings.general.json is invalid (" + this.PTMagicConfiguration.GeneralSettings.Application.Exchange + ")! Terminating process.");
            this.Timer.Stop();
            Exception ex = new Exception("Your setting for Application.Exchange in settings.general.json is invalid (" + this.PTMagicConfiguration.GeneralSettings.Application.Exchange + ")! Terminating process.");
            throw ex;
          }
        }
      }
    }

    private async Task CheckLatestGitHubVersionAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
      // Get latest version number
      if (this.LastVersionCheck < DateTime.UtcNow.AddMinutes(-30))
      {
        this.LatestVersion = await BaseAnalyzer.GetLatestGitHubReleaseAsync(this.Log, currentVersion, cancellationToken).ConfigureAwait(false);
        this.LastVersionCheck = DateTime.UtcNow;
        if (!SystemHelper.IsRecentVersion(currentVersion, this.LatestVersion))
        {
          this.Log.DoLogWarn("Your bot is out of date! The most recent version of PTMagic is " + this.LatestVersion);
        }
      }
    }

    internal PresetTemplate GetTemplate(GlobalSetting setting)
    {
      if (!setting.UsesTemplate(PTMagicConfiguration.AnalyzerSettings)) return null;
      return _raidTemplate?.Value ?? PresetTemplate.Load(Directory.GetCurrentDirectory());
    }

    // Get current PT properties
    private void LoadCurrentProfitTrailerProperties()
    {
      // Load current PT properties from API (Valid for PT 2.x and above)
      this.Log.DoLogInfo("Loading current Profit Trailer properties from preset files...");

      // Get current preset file PT properties
      // A failed send can leave ActiveSetting referencing the acknowledged
      // pre-reload object. Always prepare the current definition for retry.
      GlobalSetting configured = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(setting =>
        String.Equals(setting.SettingName, this.ActiveSettingName, StringComparison.OrdinalIgnoreCase));
      GlobalSetting settingToLoad = configured ?? this.ActiveSetting;
      SettingsHandler.CompileProperties(this, settingToLoad, this.LastSettingsChange.ToLocalTime());

      if (this.PairsLines != null && this.DCALines != null && this.IndicatorsLines != null)
      {
        this.Log.DoLogInfo("Properties loaded - P (" + this.PairsLines.Count.ToString() + " lines) - D (" + this.DCALines.Count.ToString() + " lines) - I (" + this.IndicatorsLines.Count.ToString() + " lines).");
      }
      else
      {
        this.Log.DoLogError("Unable to load all Profit Trailer properties! Waiting for the next interval to retry...");
        Exception ex = new Exception("Unable to load all Profit Trailer properties! Waiting for the next interval to retry...");
        this.State = 0;
        throw ex;
      }

      // Get market from PT properties
      try
      {
        this.LastRuntimeSummary.MainMarket = SettingsHandler.GetMainMarket(this.PTMagicConfiguration, this.PairsLines, this.Log);
      }
      catch (InvalidOperationException error)
      {
        throw new InvalidOperationException("Unable to determine the analysis main market for GlobalSetting '" + settingToLoad.SettingName + "'. " + error.Message, error);
      }
      this.Log.DoLogInfo("Analysis main market: " + this.LastRuntimeSummary.MainMarket + " (compiled PAIRS for GlobalSetting '" + settingToLoad.SettingName + "').");
    }

    private void LoadSMSSummaries()
    {
      this.Log.DoLogInfo("Loading Single Market Setting Summaries...");
      this.SingleMarketSettingSummaries = new List<SingleMarketSettingSummary>();
      if (File.Exists(SmsSummaryPath))
      {
        try
        {
          Dictionary<string, bool> smsVerificationResult = new Dictionary<string, bool>();
          // Cleanup SMS Summaries in case a SMS got removed
          foreach (SingleMarketSettingSummary smsSummary in JsonConvert.DeserializeObject<List<SingleMarketSettingSummary>>(System.IO.File.ReadAllText(SmsSummaryPath)))
          {
            string smsName = smsSummary.SingleMarketSetting.SettingName;
            bool smsIsValid = false;
            if (smsVerificationResult.ContainsKey(smsName))
            {
              smsIsValid = smsVerificationResult[smsName];
            }
            else
            {
              SingleMarketSetting sms = this.PTMagicConfiguration.AnalyzerSettings.SingleMarketSettings.Find(s => s.SettingName.Equals(smsName));
              if (sms != null)
              {
                smsIsValid = true;
                smsVerificationResult.Add(smsName, true);
              }
              else
              {
                smsVerificationResult.Add(smsName, false);
              }
            }

            if (smsIsValid)
            {
              this.SingleMarketSettingSummaries.Add(smsSummary);
            }
          }

          this.Log.DoLogInfo("Single Market Setting Summaries loaded.");
        }
        catch { }
      }
    }

    private async Task BuildMarketDataAsync(CancellationToken cancellationToken = default)
    {
      // The source interval itself must be valid. Incompatible Exchange trends
      // remain configured but are not evaluated by the normalized runtime.
      MarketTrendTimeframe.SourceInterval(
        this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.CandleIntervalMinutes);

      if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("Binance", StringComparison.InvariantCultureIgnoreCase))
      {
        this.ExchangeMarketList = await Binance.GetMarketDataAsync(this.LastRuntimeSummary.MainMarket, this.MarketInfos, this.PTMagicConfiguration, this.Log, cancellationToken).ConfigureAwait(false);
        if (this.ExchangeMarketList != null)
        {
          await BinanceFuturesAnalyticsRuntime.RefreshObservationDataAsync(
            this.ExchangeMarketList, this.LastRuntimeSummary.MainMarket,
            this.PTMagicConfiguration, this.Log, cancellationToken, "Binance").ConfigureAwait(false);
        }
      }
      else if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("BinanceUS", StringComparison.InvariantCultureIgnoreCase))
      {
        this.ExchangeMarketList = await BinanceUS.GetMarketDataAsync(this.LastRuntimeSummary.MainMarket, this.MarketInfos, this.PTMagicConfiguration, this.Log, cancellationToken).ConfigureAwait(false);
        if (this.ExchangeMarketList != null)
        {
          await BinanceFuturesAnalyticsRuntime.RefreshObservationDataAsync(
            this.ExchangeMarketList, this.LastRuntimeSummary.MainMarket,
            this.PTMagicConfiguration, this.Log, cancellationToken, "BinanceUS").ConfigureAwait(false);
        }
      }
      else if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("BinanceFutures", StringComparison.InvariantCultureIgnoreCase))
      {
        // Get most recent market data from BinanceFutures
        this.ExchangeMarketList = await BinanceFutures.GetMarketDataAsync(this.LastRuntimeSummary.MainMarket, this.MarketInfos, this.PTMagicConfiguration, this.Log, cancellationToken, this.PairsLines).ConfigureAwait(false);
      }
      // Check if problems occured during the Exchange contact
      if (this.ExchangeMarketList == null)
      {
        Exception ex = new Exception("Unable to contact " + this.PTMagicConfiguration.GeneralSettings.Application.Exchange + " for fresh market data. Trying again in " + this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.IntervalMinutes + " minute(s).");
        Log.DoLogError(ex.Message);
        this.State = Constants.PTMagicBotState_Idle;
        throw ex;
      }
    }

    private void BuildMarketList()
    {
      string marketPairs = SettingsHandler.GetMarketPairs(this.PTMagicConfiguration, this.PairsLines, this.Log);
      if (marketPairs.ToLower().Equals("all") || marketPairs.ToLower().Equals("false") || marketPairs.ToLower().Equals("true") || String.IsNullOrEmpty(marketPairs))
      {
        this.MarketList = this.ExchangeMarketList;
      }
      else
      {
        // Since PT 2.0 the main market is no longer included in the market list so we need to rebuild the list
        List<string> originalMarketList = SystemHelper.ConvertTokenStringToList(marketPairs, ",");
        foreach (string market in originalMarketList)
        {
          this.MarketList.Add(SystemHelper.GetFullMarketName(this.LastRuntimeSummary.MainMarket, market, this.PTMagicConfiguration.GeneralSettings.Application.Exchange));
        }
      }
      // Explicit PT pair lists must not bypass the same Futures underlying-type
      // policy used by MarketTrends and historical data acquisition.
      if (this.PTMagicConfiguration.GeneralSettings.Application.Exchange.Equals("BinanceFutures", StringComparison.OrdinalIgnoreCase))
        this.MarketList = BinanceFuturesMarketUniverse.FilterMarketNames(this.MarketList, this.PTMagicConfiguration);
    }

    private void ValidateMarketList()
    {
      // Check if markets are valid for the selected main market
      if (!this.MarketList.Any(m => m.IndexOf(this.LastRuntimeSummary.MainMarket, StringComparison.InvariantCultureIgnoreCase) > -1))
      {
        Exception ex = new Exception("No valid pairs found for main market '" + this.LastRuntimeSummary.MainMarket + "' in configured pars list (" + SystemHelper.ConvertListToTokenString(this.MarketList, ",", true) + ")! Terminating process...");
        Log.DoLogError(ex.Message);
        this.State = Constants.PTMagicBotState_Idle;
        this.Timer.Stop();
        throw ex;
      }
    }



    private void InitializeMarketTrendData()
    {
      // Exchange 24-hour snapshots are still used by SMS price/volume checks
      // and compatibility summaries. No legacy price returns are calculated.
      this._recentMarketSnapshots = BaseAnalyzer.GetMarketDataFromFile(
        this.PTMagicConfiguration, this.Log, "Exchange", DateTime.UtcNow, "Recent");
      this.SingleMarketTrendChanges = new Dictionary<string, List<MarketTrendChange>>();
      this.GlobalMarketTrendChanges = new Dictionary<string, List<MarketTrendChange>>();
      this.AverageMarketTrendChanges = new Dictionary<string, double>();
    }

    // Bridge the shared normalized PriceTrend to legacy Monitor and summary
    // fields without recomputing historical exchange price snapshots.
    private void ApplyNormalizedPriceTrends()
    {
      foreach (KeyValuePair<string, MarketTrendAnalysisSnapshot> entry in
        BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses)
      {
        MarketTrendAnalysisSnapshot analysis = entry.Value;
        List<MarketTrendChange> changes = new List<MarketTrendChange>();
        foreach (KeyValuePair<string, IReadOnlyDictionary<string, FeatureValueSnapshot>> asset in analysis.AssetMetrics)
        {
          if (!asset.Value.TryGetValue(MarketTrendMetrics.PriceTrend, out FeatureValueSnapshot feature)
            || feature == null || !feature.IsValid || feature.IsStale
            || !feature.Value.HasValue || !double.IsFinite(feature.Value.Value))
          {
            continue;
          }
          this._recentMarketSnapshots.TryGetValue(asset.Key, out Market recent);
          changes.Add(new MarketTrendChange
          {
            MarketTrendName = entry.Key,
            Market = asset.Key,
            LastPrice = recent?.Price ?? 0,
            Volume24h = recent?.Volume24h ?? 0,
            TrendMinutes = analysis.TrendMinutes,
            TrendChange = feature.Value.Value,
            TrendDateTime = analysis.CalculatedAtUtc.UtcDateTime
          });
        }
        if (changes.Count > 0)
        {
          this.SingleMarketTrendChanges[entry.Key] = changes;
          HashSet<string> global = new HashSet<string>(
            analysis.GlobalSymbols, StringComparer.OrdinalIgnoreCase);
          this.GlobalMarketTrendChanges[entry.Key] =
            changes.Where(change => global.Contains(change.Market)).ToList();
        }
        if (analysis.MarketMetrics.TryGetValue(MarketTrendMetrics.PriceTrend, out FeatureValueSnapshot globalValue)
          && globalValue != null && globalValue.IsValid && !globalValue.IsStale
          && globalValue.Value.HasValue && double.IsFinite(globalValue.Value.Value))
        {
          this.AverageMarketTrendChanges[entry.Key] = globalValue.Value.Value;
        }
      }
    }

    private static int? EffectiveDeltaLookback(MarketTrend trend, string relation, int? configuredMinutes)
    {
      if (!MarketTrendDeltaSelection.IsDeltaRelation(relation)) return null;
      return configuredMinutes ?? (trend?.TrendMinutes > 0 ? trend.TrendMinutes : (int?)null);
    }

    private static string DeltaLabel(int? minutes) => minutes.HasValue ? " [Delta " + minutes.Value + "m]" : "";

    // Small changes can decide a trigger even when rounding to two decimals would show zero.
    private static string FormatTriggerValue(double value, int? minutes) =>
      value.ToString(minutes.HasValue ? "G8" : "#,#0.00", System.Globalization.CultureInfo.InvariantCulture);

    private void LogSmsDelta(string scope, string setting, string market, int index, MarketTrend trend,
      string metric, string relation, int? lookback, bool? result, double value, ComparisonEvidence evidence)
    {
      if (evidence != null)
      {
        Log.DoLogDebug(scope + " '" + setting + "' #" + index + " " + market + " " + evidence + " " +
          (result?.ToString() ?? "UNAVAILABLE"));
        return;
      }
      if (EffectiveDeltaLookback(trend, relation, lookback) is not int minutes) return;
      string reading = result.HasValue
        ? FormatTriggerValue(value, minutes) + MarketTrendMetricTriggerResolver.GetUnit(metric) + " " + result
        : "UNAVAILABLE";
      Log.DoLogDebug(scope + " '" + setting + "' #" + index + " " + market + " " + trend.Name +
        " [" + MarketTrendMetrics.Normalize(metric) + "]" + DeltaLabel(minutes) + " " + reading);
    }

    private void CheckGlobalSettingsTriggers(ref GlobalSetting triggeredSetting, ref List<string> matchedTriggers)
    {
        _selectionIndeterminate = false;
        _missingGlobalData = false;
        _selectedGlobalTriggerDetails = new List<GlobalSettingTriggerSummary>();
        _selectedGlobalTriggerConnection = "";
        _selectedGlobalSelectionBasis = "Default fallback: no global trigger expression matched";
        this.Log.DoLogInfo("Checking global settings triggers...");
        bool unavailableNormalizedTriggerFound = false;
        bool foundMatchingSetting = false;
        var candidates = new List<IncompleteGlobalCandidate>();

        foreach (GlobalSetting globalSetting in this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings)
        {
            if (IncompleteGlobalPolicy.IsFailSafe(globalSetting.SettingName)) continue;
            // Reset triggers for each setting
            matchedTriggers = new List<string>();

            if (globalSetting.Triggers.Count > 0)
            {
                this.Log.DoLogInfo("Checking triggers for '" + globalSetting.SettingName + "'...");
                Dictionary<string, Core.MarketAnalyzer.MarketData.TriggerTruthValue> triggerResults =
                  new Dictionary<string, Core.MarketAnalyzer.MarketData.TriggerTruthValue>(StringComparer.OrdinalIgnoreCase);
                List<Core.MarketAnalyzer.MarketData.TriggerTruthValue> orderedTriggerResults =
                  new List<Core.MarketAnalyzer.MarketData.TriggerTruthValue>();
                List<GlobalSettingTriggerSummary> settingTriggerDetails = new List<GlobalSettingTriggerSummary>();
                foreach (Trigger trigger in globalSetting.Triggers)
                {
                    MarketTrend marketTrend = this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends.Find(mt => String.Equals(mt.Name, trigger.MarketTrendName, StringComparison.OrdinalIgnoreCase));
                    GlobalSettingTriggerSummary triggerDetail = new GlobalSettingTriggerSummary
                    {
                      Tag = trigger.Tag ?? "",
                      MarketTrendName = trigger.MarketTrendName ?? "",
                      Metric = Core.MarketAnalyzer.MarketData.MarketTrendMetrics.Normalize(trigger.Metric),
                      MetricWasExplicit = !String.IsNullOrWhiteSpace(trigger.Metric),
                      MarketTrendRelation = trigger.MarketTrendRelation,
                      DeltaLookbackMinutes = EffectiveDeltaLookback(marketTrend, trigger.MarketTrendRelation, trigger.DeltaLookbackMinutes),
                      MinChange = trigger.MinChange,
                      MaxChange = trigger.MaxChange,
                      Unit = Core.MarketAnalyzer.MarketData.MarketTrendMetricTriggerResolver.GetUnit(trigger.Metric)
                    };
                    settingTriggerDetails.Add(triggerDetail);
                    if (marketTrend != null)
                    {
                        var comparison = MarketTrendMetricTriggerResolver.Evaluate(PTMagicConfiguration, marketTrend, trigger);
                        comparison.Describe(triggerDetail);
                        bool hasMetricValue = comparison.Available;
                        double resolvedMetricValue = comparison.Value;
                        string metricError = comparison.Error;
                        this.CaptureDecisionMetric(marketTrend, trigger.Metric, null, trigger.MarketTrendRelation,
                          hasMetricValue ? resolvedMetricValue : (double?)null, metricError,
                          "GlobalSetting", globalSetting.SettingName, "#" + (orderedTriggerResults.Count + 1),
                          trigger.DeltaLookbackMinutes, comparison.Evidence);
                        if (!hasMetricValue && comparison.Evidence != null)
                          Log.DoLogDebug(triggerDetail.ComparisonDetail + " UNAVAILABLE " + metricError);
                        if (hasMetricValue)
                        {
                            double averageMarketTrendChange = resolvedMetricValue;
                            bool isTriggered = comparison.Triggered;
                            triggerDetail.Value = averageMarketTrendChange;
                            triggerDetail.Result = isTriggered ? "TRUE" : "FALSE";
                            Core.MarketAnalyzer.MarketData.TriggerTruthValue value = isTriggered
                              ? Core.MarketAnalyzer.MarketData.TriggerTruthValue.True
                              : Core.MarketAnalyzer.MarketData.TriggerTruthValue.False;
                            orderedTriggerResults.Add(value);
                            if (!String.IsNullOrWhiteSpace(trigger.Tag))
                            {
                              triggerResults[trigger.Tag] = value;
                            }

                            string metricLabel = triggerDetail.ComparisonDetail != null ? " [" + triggerDetail.ComparisonDetail + "]"
                              : " [" + triggerDetail.Metric + "]" + DeltaLabel(triggerDetail.DeltaLookbackMinutes);
                            string triggerUnit = triggerDetail.Unit;
                            string formattedValue = FormatTriggerValue(averageMarketTrendChange, triggerDetail.DeltaLookbackMinutes) + triggerUnit;
                            if (isTriggered)
                            {
                                this.Log.DoLogInfo("Trigger '" + trigger.MarketTrendName + "'" + metricLabel + " triggered! Value = " + formattedValue);

                                string triggerContent = trigger.MarketTrendName + metricLabel + " - ";
                                if (trigger.MinChangeFrom != null || trigger.MinChange != Constants.MinTrendChange)
                                {
                                    triggerContent += " - Min: " + FormatTriggerValue(triggerDetail.MinChange, triggerDetail.DeltaLookbackMinutes) + triggerUnit;
                                }

                                if (trigger.MaxChangeFrom != null || trigger.MaxChange != Constants.MaxTrendChange)
                                {
                                    triggerContent += " - Max: " + FormatTriggerValue(triggerDetail.MaxChange, triggerDetail.DeltaLookbackMinutes) + triggerUnit;
                                }

                                matchedTriggers.Add(triggerContent);
                            }
                            else
                            {
                                this.Log.DoLogDebug("Trigger '" + trigger.MarketTrendName + "'" + metricLabel + " not triggered. Value = " + formattedValue);
                            }
                        }
                        else
                        {
                            triggerDetail.UnavailableReason = metricError ?? "";
                            Core.MarketAnalyzer.MarketData.TriggerTruthValue unavailableValue = Core.MarketAnalyzer.MarketData.TriggerTruthValue.Unavailable;
                            orderedTriggerResults.Add(unavailableValue);
                            if (!String.IsNullOrWhiteSpace(trigger.Tag))
                            {
                              triggerResults[trigger.Tag] = unavailableValue;
                            }
                            this._raidMetricWarnings.ReportUnavailable(
                              trigger.MarketTrendName, trigger.Metric, metricError,
                              "GlobalSetting", globalSetting.SettingName, null, trigger.MarketTrendRelation,
                              String.IsNullOrWhiteSpace(trigger.Tag) ? "(untagged)" : "tag=" + trigger.Tag, trigger.DeltaLookbackMinutes);
                        }
                    }
                    else
                    {
                        triggerDetail.UnavailableReason = "Referenced MarketTrend does not exist.";
                        this.CaptureDecisionMetric(new MarketTrend { Name = trigger.MarketTrendName }, trigger.Metric, null,
                          trigger.MarketTrendRelation, null, "Referenced MarketTrend does not exist.",
                          "GlobalSetting", globalSetting.SettingName, "#" + (orderedTriggerResults.Count + 1), trigger.DeltaLookbackMinutes);
                        orderedTriggerResults.Add(Core.MarketAnalyzer.MarketData.TriggerTruthValue.Unavailable);
                        if (!String.IsNullOrWhiteSpace(trigger.Tag))
                        {
                          triggerResults[trigger.Tag] = Core.MarketAnalyzer.MarketData.TriggerTruthValue.Unavailable;
                        }
                        this._raidMetricWarnings.ReportUnavailable(trigger.MarketTrendName, trigger.Metric,
                          "Referenced MarketTrend does not exist.", "GlobalSetting", globalSetting.SettingName,
                          null, trigger.MarketTrendRelation, trigger.Tag, trigger.DeltaLookbackMinutes);
                    }
                }

                // Evaluate the complete Boolean expression using three-valued
                // logic. An unavailable metric is unknown, but a conclusive
                // true OR unknown remains true (and false AND unknown is false).
                // A negated unknown never becomes true.
                Core.MarketAnalyzer.MarketData.TriggerTruthValue settingResult;
                try
                {
                    settingResult = Core.MarketAnalyzer.MarketData.ThreeValuedTriggerLogic.Evaluate(
                        globalSetting.TriggerConnection,
                        orderedTriggerResults,
                        triggerResults);
                }
                catch (Exception ex)
                {
                    this.Log.DoLogError("ERROR: Trigger Connection for global setting " +
                      globalSetting.SettingName + " is invalid or missing. Program halted. " + ex.Message);
                    Environment.Exit(1);
                    return;
                }

                candidates.Add(new IncompleteGlobalCandidate
                {
                    SettingName = globalSetting.SettingName, Result = settingResult,
                    KnownMatches = orderedTriggerResults.Count(value => value == TriggerTruthValue.True)
                });
                if (settingResult == Core.MarketAnalyzer.MarketData.TriggerTruthValue.True)
                {
                    triggeredSetting = globalSetting;
                    _selectedGlobalTriggerDetails = settingTriggerDetails;
                    _selectedGlobalTriggerConnection = globalSetting.TriggerConnection ?? "";
                    _selectedGlobalSelectionBasis = "Trigger expression matched";
                    foundMatchingSetting = true;
                    break;
                }
                if (settingResult == Core.MarketAnalyzer.MarketData.TriggerTruthValue.Unavailable)
                {
                    unavailableNormalizedTriggerFound = true;
                    // Each unavailable metric is already collected for the raid summary.
                }
            }
        }

        // An earlier unavailable expression is diagnostic evidence, not proof
        // that a subsequent definite match is incomplete.
        _missingGlobalData = !foundMatchingSetting && unavailableNormalizedTriggerFound;
        if (_missingGlobalData)
        {
            _selectionIndeterminate = true;
            string chosen = IncompleteGlobalPolicy.SelectBestAvailable(candidates,
              this.ActiveSettingName, this.DefaultSettingName);
            triggeredSetting = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings
              .Find(setting => String.Equals(setting.SettingName, chosen, StringComparison.OrdinalIgnoreCase))
              ?? triggeredSetting;
            matchedTriggers = new List<string>();
            _selectedGlobalTriggerDetails = new List<GlobalSettingTriggerSummary>();
            _selectedGlobalTriggerConnection = "";
            _selectedGlobalSelectionBasis = "Best available evidence; incomplete metrics";
            this._raidMetricWarnings.ReportGlobalDecision(
              "incomplete global evidence; provisional selection '" + triggeredSetting.SettingName + "'.");
        }
        _lastBestAvailableGlobalName = triggeredSetting?.SettingName ?? "";
    }

    private void ActivateSetting(ref GlobalSetting triggeredSetting, ref List<string> matchedTriggers)
    {
      // Prepare the desired preset. Applied state is committed only after delivery.
      bool changed = !String.Equals(this.ActiveSettingName, triggeredSetting.SettingName, StringComparison.OrdinalIgnoreCase);
      // Only a confirmed incomplete delivery puts the next raid into recovery.
      bool recovering = _configurationDelivery.Confirmed.IncompleteData;
      if (changed && !recovering && !_provisionalDecision && !this.EnforceSettingsReapply && !_firstSuccessfulRaidPending
        && this.LastSettingsChange > DateTime.UtcNow.AddMinutes(-PTMagicConfiguration.GeneralSettings.Application.FloodProtectionMinutes))
      {
        this.LastRuntimeSummary.FloodProtectedSetting = triggeredSetting;
        triggeredSetting = this.ActiveSetting;
        matchedTriggers = new List<string>();
        _selectedGlobalTriggerDetails = new List<GlobalSettingTriggerSummary>();
        _selectedGlobalTriggerConnection = "";
        _selectedGlobalSelectionBasis = "Retained by flood protection";
        changed = false;
        this.Log.DoLogInfo("Flood protection retained the confirmed global setting '" + this.ActiveSettingName + "'.");
      }
      this.GlobalSettingWritten = this.EnforceSettingsReapply || changed || _provisionalDecision || recovering;
      if (this.GlobalSettingWritten)
        SettingsHandler.CompileProperties(this, triggeredSetting, changed ? DateTime.Now : this.LastSettingsChange.ToLocalTime());
      this.LastRuntimeSummary.CurrentGlobalSetting = triggeredSetting;
      this.ActiveSetting = triggeredSetting;
      this.ActiveSettingName = triggeredSetting.SettingName;
      _desiredGlobalSettingName = triggeredSetting.SettingName;
    }

    private void ApplyHeldMarketDefense()
    {
      AnalyzerSettings settings = PTMagicConfiguration.AnalyzerSettings;
      if (settings.HeldMarketDefense == null || settings.HeldMarketDefense.Count == 0) return;

      var observations = new List<(int Level, TriggerTruthValue Result)>();
      foreach (HeldMarketDefenseRule rule in settings.HeldMarketDefense)
      {
        var ordered = new List<TriggerTruthValue>();
        var tagged = new Dictionary<string, TriggerTruthValue>(StringComparer.OrdinalIgnoreCase);
        foreach (Trigger trigger in rule.Triggers)
        {
          MarketTrend trend = settings.MarketAnalyzer.MarketTrends.Find(item =>
            String.Equals(item.Name, trigger.MarketTrendName, StringComparison.OrdinalIgnoreCase));
          var comparison = MarketTrendMetricTriggerResolver.Evaluate(PTMagicConfiguration, trend, trigger);
          TriggerTruthValue result = !comparison.Available ? TriggerTruthValue.Unavailable :
            comparison.Triggered ? TriggerTruthValue.True : TriggerTruthValue.False;
          ordered.Add(result);
          if (!String.IsNullOrWhiteSpace(trigger.Tag)) tagged[trigger.Tag] = result;
          CaptureDecisionMetric(trend, trigger.Metric, null, trigger.MarketTrendRelation,
            comparison.Available ? comparison.Value : (double?)null, comparison.Error, "HeldMarketDefense", rule.Level.ToString(),
            "#" + ordered.Count, trigger.DeltaLookbackMinutes, comparison.Evidence);
          if (comparison.Evidence != null && LastRuntimeSummary != null)
          {
            LastRuntimeSummary.HeldDefenseComparisons ??= new List<string>();
            LastRuntimeSummary.HeldDefenseComparisons.Add(
              $"Level {rule.Level} #{ordered.Count} {result} • {comparison.Evidence} {comparison.Error}".TrimEnd());
          }
          if (Log.IsDebugEnabled && comparison.Evidence != null)
            Log.DoLogDebug("Held market defense " + rule.Level + " " + comparison.Evidence + " " + result);
          else if (Log.IsDebugEnabled && EffectiveDeltaLookback(trend, trigger.MarketTrendRelation, trigger.DeltaLookbackMinutes) is int minutes)
            Log.DoLogDebug("Held market defense " + rule.Level + " " + trigger.MarketTrendName + " [" +
              MarketTrendMetrics.Normalize(trigger.Metric) + "]" + DeltaLabel(minutes) + " " + result + " " +
              (comparison.Available ? FormatTriggerValue(comparison.Value, minutes) +
                MarketTrendMetricTriggerResolver.GetUnit(trigger.Metric) : comparison.Error));
        }
        observations.Add((rule.Level, ThreeValuedTriggerLogic.Evaluate(rule.TriggerConnection, ordered, tagged)));
      }

      var prior = _configurationDelivery.StateFor(PTMagicConfiguration.GeneralSettings.Application.TestMode);
      // A different side or revised evidence definition may use the same numeric PT property.
      _desiredHeldPolicyHash = HeldMarketDefensePolicy.PolicyHash(settings.HeldMarketDefense);
      int? previous = prior?.PreviousDefenseFor(DestinationFingerprint(), settings.HeldMarketDefenseProperty, _desiredHeldPolicyHash);
      _desiredHeldDefense = HeldMarketDefensePolicy.Apply(PairsLines, settings.HeldMarketDefenseProperty,
        previous, observations);
      Log.DoLogInfo("Held market defense: " + String.Join(", ", observations.Select(o => o.Level + "=" + o.Result))
        + "; effective level " + _desiredHeldDefense + ".");
    }

    // An unavailable monitoring-only SMS cannot change PT properties and
    // must not prevent a conclusive global/other SMS configuration decision.
    // Unknown SMS with overrides or stop-process precedence still blocks
    // an uncertain initial delivery.
    private static bool SmsCanAffectTradingProperties(SingleMarketSetting setting)
    {
      return setting != null &&
        (setting.StopProcessWhenTriggered ||
         (setting.PairsProperties?.Count ?? 0) > 0 ||
         (setting.DCAProperties?.Count ?? 0) > 0 ||
         (setting.IndicatorsProperties?.Count ?? 0) > 0);
    }

    // Preserve UNAVAILABLE and the previously active SMS state. Restrict
    // additional exposure on just the market whose actionable SMS is unknown.
    private void TrackUnavailableSms(string marketPair, SingleMarketSetting setting, string phase)
    {
      if (!SmsCanAffectTradingProperties(setting)) return;
      if (!_smsUnavailableMarkets.TryGetValue(marketPair, out HashSet<string> reasons))
      {
        reasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _smsUnavailableMarkets[marketPair] = reasons;
      }
      reasons.Add(setting.SettingName + " (" + phase + ")");
    }

    private void ApplyUnavailableSmsSafeguards()
    {
      if (_smsUnavailableMarkets.Count == 0) return;
      string mainMarket = this.LastRuntimeSummary?.MainMarket;
      if (String.IsNullOrWhiteSpace(mainMarket))
        throw new InvalidOperationException("Unavailable SMS protection requires a valid PAIRS main market.");

      // Use the existing SMS overlay delimiter so a subsequent raid can
      // remove these temporary restrictions without leaving stale properties.
      if (!this.PairsLines.Any(line => line.Contains("PTMagic_SingleMarketSettings", StringComparison.OrdinalIgnoreCase)))
        this.PairsLines.Add("# PTMagic_SingleMarketSettings - unavailable SMS protection");

      foreach (KeyValuePair<string, HashSet<string>> entry in
        _smsUnavailableMarkets.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
      {
        string symbol = entry.Key;
        if (!symbol.EndsWith(mainMarket, StringComparison.OrdinalIgnoreCase) ||
            symbol.Length <= mainMarket.Length)
          throw new InvalidOperationException("Invalid market identity in unavailable SMS protection.");
        string pair = symbol.Substring(0, symbol.Length - mainMarket.Length).Replace("_", "").Replace("-", "");
        if (pair.Length == 0 || !pair.All(char.IsLetterOrDigit))
          throw new InvalidOperationException("Invalid pair prefix in unavailable SMS protection.");

        string som = pair + "_sell_only_mode_enabled";
        string oldSom = pair + "_sell_only_mode";
        string dca = pair + "_DCA_enabled";
        // Apply after normal SMS property compilation. Do not send another
        // earlier per-market value that would contradict the protective one.
        this.PairsLines.RemoveAll(line =>
        {
          int equals = line.IndexOf('=');
          if (equals <= 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) return false;
          string property = line.Substring(0, equals).Trim();
          return property.Equals(som, StringComparison.OrdinalIgnoreCase) ||
            property.Equals(oldSom, StringComparison.OrdinalIgnoreCase) ||
            property.Equals(dca, StringComparison.OrdinalIgnoreCase);
        });
        this.PairsLines.Add("# SMS data unavailable for " + symbol + ": " +
          String.Join(", ", entry.Value.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)));
        this.PairsLines.Add(som + " = true");
        this.PairsLines.Add(dca + " = false");
      }

      string[] examples = _smsUnavailableMarkets.Keys
        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
      this.Log.DoLogWarn("Unresolved property-changing SMS for " +
        _smsUnavailableMarkets.Count + " markets; new and DCA buying suspended for: " +
        String.Join(", ", examples) +
        (_smsUnavailableMarkets.Count > examples.Length ? ", ..." : "") +
        ". Other market settings remain eligible for PT delivery.");
    }

    private void ApplySingleMarketSettings()
    {
      _smsUnavailableMarkets.Clear();
      if (this.PTMagicConfiguration.AnalyzerSettings.SingleMarketSettings.Count > 0)
      {
        // SMS status is logged once when evaluation finishes. No per-market
        // progress dots or console fragments.
        Dictionary<string, List<string>> matchedMarketTriggers = new Dictionary<string, List<string>>();
        // Avoid constructing per-market diagnostic strings in ordinary raids.
        bool debugSmsDeltas = Log.IsDebugEnabled;
        // Metric warnings are aggregated in the raid summary.
        string mainMarket = this.LastRuntimeSummary.MainMarket;

        List<(SingleMarketSetting Setting, HashSet<string> IgnoredMarkets, HashSet<string> AllowedMarkets, HashSet<string> IgnoredGlobalSettings, HashSet<string> AllowedGlobalSettings)> marketSettingFilters =
          new List<(SingleMarketSetting Setting, HashSet<string> IgnoredMarkets, HashSet<string> AllowedMarkets, HashSet<string> IgnoredGlobalSettings, HashSet<string> AllowedGlobalSettings)>();

        foreach (SingleMarketSetting marketSetting in this.PTMagicConfiguration.AnalyzerSettings.SingleMarketSettings)
        {
          string ignored = marketSetting.IgnoredMarkets.ToUpper();
          ignored = ignored.Replace(mainMarket, "");


          string allowed = marketSetting.AllowedMarkets.ToUpper();
          allowed = allowed.Replace(mainMarket, "");


          marketSettingFilters.Add((
            marketSetting,
            new HashSet<string>(SystemHelper.ConvertTokenStringToList(ignored, ","), StringComparer.Ordinal),
            new HashSet<string>(SystemHelper.ConvertTokenStringToList(allowed, ","), StringComparer.Ordinal),
            new HashSet<string>(SystemHelper.ConvertTokenStringToList(marketSetting.IgnoredGlobalSettings, ","), StringComparer.Ordinal),
            new HashSet<string>(SystemHelper.ConvertTokenStringToList(marketSetting.AllowedGlobalSettings, ","), StringComparer.Ordinal)));
        }

        // Loop through markets
        foreach (string marketPair in this.MarketList)
        {
          string market = marketPair.Replace(mainMarket, "");

          bool stopTriggers = false;
          string permittedFallback = null;

          // Loop through single market settings
          foreach (var marketSettingFilter in marketSettingFilters)
          {
            SingleMarketSetting marketSetting = marketSettingFilter.Setting;
            List<string> matchedSingleMarketTriggers = new List<string>();

            // Check ignore markets
            if (marketSettingFilter.IgnoredMarkets.Contains(market))
            {
              continue;
            }

            // Check allowed markets
            if (marketSettingFilter.AllowedMarkets.Count > 0 && !marketSettingFilter.AllowedMarkets.Contains(market))
            {
              continue;
            }

            // Check ignore global settings
            if (marketSettingFilter.IgnoredGlobalSettings.Contains(this.ActiveSettingName))
            {
              continue;
            }

            // Check allowed global settings
            if (marketSettingFilter.AllowedGlobalSettings.Count > 0 && !marketSettingFilter.AllowedGlobalSettings.Contains(this.ActiveSettingName))
            {
              continue;
            }

            // Trigger checking
            SingleMarketSettingSummary smss = this.SingleMarketSettingSummaries.Find(s => s.Market.Equals(marketPair, StringComparison.InvariantCultureIgnoreCase) && s.SingleMarketSetting.SettingName.Equals(marketSetting.SettingName, StringComparison.InvariantCultureIgnoreCase));
            if (smss != null)
            {
              if (marketSetting.OffTriggers != null)
              {
                if (marketSetting.OffTriggers.Count > 0)
                {


                  List<bool?> offTriggerResults = new List<bool?>();
                  int offTriggerIndex = 0;
                  foreach (OffTrigger offTrigger in marketSetting.OffTriggers)
                  {
                    offTriggerIndex++;
                    if (offTrigger.HoursSinceTriggered > 0)
                    {
                      // Check for Activation time period trigger
                      int smsActiveHours = (int)Math.Floor(DateTime.UtcNow.Subtract(smss.ActivationDateTimeUTC).TotalHours);
                      this.CaptureDecisionObservation("HoursSinceTriggered", marketPair, smsActiveHours, "",
                        "SMS OffTrigger", marketSetting.SettingName, "#" + offTriggerIndex);
                      if (smsActiveHours >= offTrigger.HoursSinceTriggered)
                      {

                        // Trigger met!

                        offTriggerResults.Add(true);
                      }
                      else
                      {
                        // Trigger not met!

                        offTriggerResults.Add(false);
                      }
                    }
                    else if (offTrigger.Min24hVolume > 0 || offTrigger.Max24hVolume < Constants.Max24hVolume)
                    {
                      // Check for 24h volume trigger
                      if (this._recentMarketSnapshots.TryGetValue(marketPair, out Market recentMarket)
                        && double.IsFinite(recentMarket.Volume24h) && recentMarket.Volume24h >= 0)
                      {
                        double volume24h = recentMarket.Volume24h;
                        this.CaptureDecisionObservation("Volume24h", marketPair, volume24h, "",
                          "SMS OffTrigger", marketSetting.SettingName, "#" + offTriggerIndex);
                        {
                          if (volume24h >= offTrigger.Min24hVolume && volume24h <= offTrigger.Max24hVolume)
                          {
                            // Trigger met!

                            offTriggerResults.Add(true);
                          }
                          else
                          {
                            // Trigger not met!

                            offTriggerResults.Add(false);
                          }
                        }
                      }
                      else
                      {
                        offTriggerResults.Add(null);
                        this.CaptureDecisionObservation("Volume24h", marketPair, null, "Recent market volume is unavailable.",
                          "SMS OffTrigger", marketSetting.SettingName, "#" + offTriggerIndex);
                      }
                    }
                    else
                    {
                      // Missing Metric retains PriceTrend and legacy relation semantics via the normalized resolver.
                      MarketTrend metricTrend = this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends
                        .Find(mt => mt.Name.Equals(offTrigger.MarketTrendName, StringComparison.OrdinalIgnoreCase));
                      if (Core.MarketAnalyzer.MarketData.MarketTrendMetricTriggerResolver.UsesNormalizedMetric(metricTrend, offTrigger.Metric, this.PTMagicConfiguration.GeneralSettings.Application.Exchange))
                      {
                        this._recentMarketSnapshots.TryGetValue(marketPair, out Market currentMarket);
                        var comparison = MarketTrendMetricTriggerResolver.Evaluate(PTMagicConfiguration, metricTrend,
                          offTrigger, marketPair, currentMarket?.Price ?? 0, smss?.TriggerSnapshot?.LastPrice ?? 0);
                        bool validMetric = comparison.Available;
                        double metricValue = comparison.Value;
                        string metricError = comparison.Error;
                        this.CaptureDecisionMetric(metricTrend, offTrigger.Metric, marketPair,
                          offTrigger.MarketTrendRelation, validMetric ? metricValue : (double?)null, metricError,
                          "SMS OffTrigger", marketSetting.SettingName, "#" + offTriggerIndex, offTrigger.DeltaLookbackMinutes, comparison.Evidence);
                        if (!validMetric)
                        {
                          this._raidMetricWarnings.ReportUnavailable(
                            offTrigger.MarketTrendName, offTrigger.Metric, metricError,
                            "SMS OffTrigger", marketSetting.SettingName, marketPair,
                            offTrigger.MarketTrendRelation, "#" + offTriggerIndex, offTrigger.DeltaLookbackMinutes);
                        }
                        bool? result = validMetric ? comparison.Triggered : null;
                        if (comparison.Evidence != null && LastRuntimeSummary != null)
                        {
                          var reading = new GlobalSettingTriggerSummary
                          {
                            Tag = offTrigger.Tag, MarketTrendName = metricTrend.Name,
                            Metric = MarketTrendMetrics.Normalize(offTrigger.Metric),
                            MarketTrendRelation = offTrigger.MarketTrendRelation,
                            DeltaLookbackMinutes = comparison.Evidence.Reading.LookbackMinutes,
                            MinChange = offTrigger.MinChange, MaxChange = offTrigger.MaxChange
                          };
                          comparison.Describe(reading);
                          LastRuntimeSummary.OffTriggerReadings ??= new Dictionary<string, GlobalSettingTriggerSummary>();
                          LastRuntimeSummary.OffTriggerReadings[Summary.OffTriggerKey(
                            marketSetting.SettingName, marketPair, offTriggerIndex)] = reading;
                        }
                        offTriggerResults.Add(result);
                        if (debugSmsDeltas)
                          LogSmsDelta("SMS OffTrigger", marketSetting.SettingName, marketPair, offTriggerIndex, metricTrend,
                            offTrigger.Metric, offTrigger.MarketTrendRelation, offTrigger.DeltaLookbackMinutes, result, metricValue, comparison.Evidence);
                      }
                      else
                      {
                        offTriggerResults.Add(null);
                        this.CaptureDecisionMetric(metricTrend ?? new MarketTrend { Name = offTrigger.MarketTrendName },
                          offTrigger.Metric, marketPair, offTrigger.MarketTrendRelation, null,
                          "Referenced MarketTrend is missing or cannot supply normalized metrics.",
                          "SMS OffTrigger", marketSetting.SettingName, "#" + offTriggerIndex, offTrigger.DeltaLookbackMinutes);
                        this._raidMetricWarnings.ReportUnavailable(offTrigger.MarketTrendName, offTrigger.Metric,
                          "Referenced MarketTrend is missing or cannot supply normalized metrics.",
                          "SMS OffTrigger", marketSetting.SettingName, marketPair,
                          offTrigger.MarketTrendRelation, "#" + offTriggerIndex, offTrigger.DeltaLookbackMinutes);
                      }
                    }
                  }

                  // Preserve the result slot even for an unavailable observation.
                  var orderedOff = offTriggerResults.Select(value => !value.HasValue
                    ? TriggerTruthValue.Unavailable
                    : value.Value ? TriggerTruthValue.True : TriggerTruthValue.False).ToArray();
                  var taggedOff = new Dictionary<string, TriggerTruthValue>(StringComparer.OrdinalIgnoreCase);
                  for (int index = 0; index < orderedOff.Length; index++)
                  {
                    string tag = marketSetting.OffTriggers[index].Tag;
                    if (!String.IsNullOrWhiteSpace(tag)) taggedOff.Add(tag, orderedOff[index]);
                  }
                  TriggerTruthValue offResult = ThreeValuedTriggerLogic.Evaluate(
                    marketSetting.OffTriggerConnection, orderedOff, taggedOff);
                  bool settingOffTriggered = offResult == TriggerTruthValue.True;
                  if (offResult == TriggerTruthValue.Unavailable)
                    TrackUnavailableSms(marketPair, marketSetting, "OffTrigger");
                  // Setting got off triggered, remove it from the summary
                  if (settingOffTriggered)
                  {
                    this.SingleMarketSettingSummaries.Remove(smss);
                    smss = null;
                  }
                  else
                  {
                  }
                }
                else
                {
                }
              }
            }

            // Do we have triggers 
            if (marketSetting.Triggers.Count > 0 && (!stopTriggers ||
                String.Equals(marketSetting.SettingName, permittedFallback, StringComparison.OrdinalIgnoreCase)))
            {
              #region Checking Triggers

              List<bool?> triggerResults = new List<bool?>();
              Dictionary<int, double> relevantTriggers = new Dictionary<int, double>();
              int triggerIndex = 0;

              // Create a dictionary to store the tag and its corresponding result
              Dictionary<string, bool?> triggerTagsResults = new Dictionary<string, bool?>();
              // Initialize all tags with a value of false
              foreach (Trigger trigger in marketSetting.Triggers)
              {
                  triggerTagsResults[trigger.Tag] = false;
              }

              // Loop through SMS triggers
              foreach (Trigger trigger in marketSetting.Triggers)
              {

                if (trigger.Min24hVolume > 0 || trigger.Max24hVolume < Constants.Max24hVolume)
                {
                  #region Check for 24h volume trigger
                  if (this._recentMarketSnapshots.TryGetValue(marketPair, out Market recentMarket)
                    && double.IsFinite(recentMarket.Volume24h) && recentMarket.Volume24h >= 0)
                  {
                    double volume24h = recentMarket.Volume24h;
                    this.CaptureDecisionObservation("Volume24h", marketPair, volume24h, "",
                      "SMS activation", marketSetting.SettingName, "#" + (triggerIndex + 1));
                    {

                      if (volume24h >= trigger.Min24hVolume && volume24h <= trigger.Max24hVolume)
                      {
                        // Trigger met!

                        relevantTriggers.Add(triggerIndex, volume24h);

                        string triggerContent = "24h Volume";
                        if (trigger.Min24hVolume > 0)
                        {
                          triggerContent += " - Min: " + trigger.Min24hVolume.ToString(new System.Globalization.CultureInfo("en-US")) + " " + this.LastRuntimeSummary.MainMarket;
                        }

                        if (trigger.Max24hVolume < Constants.Max24hVolume)
                        {
                          triggerContent += " - Max: " + trigger.Max24hVolume.ToString(new System.Globalization.CultureInfo("en-US")) + " " + this.LastRuntimeSummary.MainMarket;
                        }

                        matchedSingleMarketTriggers.Add(marketSetting.SettingName + ": " + triggerContent + " - 24h volume = " + volume24h.ToString(new System.Globalization.CultureInfo("en-US")) + " " + this.LastRuntimeSummary.MainMarket);

                        triggerResults.Add(true);
                        triggerTagsResults[trigger.Tag] = true;
                      }
                      else
                      {
                        triggerResults.Add(false);
                      }
                    }
                  }
                  else
                  {
                    triggerResults.Add(null);
                    triggerTagsResults[trigger.Tag] = null;
                    this.CaptureDecisionObservation("Volume24h", marketPair, null, "Recent market volume is unavailable.",
                      "SMS activation", marketSetting.SettingName, "#" + (triggerIndex + 1));
                  }

                  #endregion
                }
                else if (trigger.AgeDaysLowerThan > 0)
                {
                  #region Check for age trigger
                  MarketInfo marketInfo = null;
                  if (this.MarketInfos.ContainsKey(marketPair))
                  {
                    marketInfo = this.MarketInfos[marketPair];
                  }

                  if (marketInfo != null && marketInfo.FirstSeen > Constants.confMinDate
                    && marketInfo.FirstSeen <= DateTime.UtcNow)
                  {
                    int marketAge = (int)Math.Floor(DateTime.UtcNow.Subtract(marketInfo.FirstSeen).TotalDays);
                    this.CaptureDecisionObservation("MarketAgeDays", marketPair, marketAge, "",
                      "SMS activation", marketSetting.SettingName, "#" + (triggerIndex + 1));
                    if (marketAge < trigger.AgeDaysLowerThan)
                    {
                      matchedSingleMarketTriggers.Add(marketSetting.SettingName + ": '" + marketPair + "' is only " + marketAge.ToString() + " days old on this exchange. Trigger matched!");

                      relevantTriggers.Add(triggerIndex, marketAge);
                      triggerResults.Add(true);
                      triggerTagsResults[trigger.Tag] = true;
                    }
                    else
                    {
                      triggerResults.Add(false);
                    }
                  }
                  else
                  {
                    triggerResults.Add(null);
                    triggerTagsResults[trigger.Tag] = null;
                    this.CaptureDecisionObservation("MarketAgeDays", marketPair, null, "Market age is unavailable.",
                      "SMS activation", marketSetting.SettingName, "#" + (triggerIndex + 1));
                  }

                  #endregion
                }
                else
                {
                  #region Check for market trend triggers
                  MarketTrend metricTrend = this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends
                    .Find(mt => mt.Name.Equals(trigger.MarketTrendName, StringComparison.OrdinalIgnoreCase));
                  if (Core.MarketAnalyzer.MarketData.MarketTrendMetricTriggerResolver.UsesNormalizedMetric(metricTrend, trigger.Metric, this.PTMagicConfiguration.GeneralSettings.Application.Exchange))
                  {
                    this._recentMarketSnapshots.TryGetValue(marketPair, out Market currentMarket);
                    var comparison = MarketTrendMetricTriggerResolver.Evaluate(PTMagicConfiguration, metricTrend,
                      trigger, marketPair, currentMarket?.Price ?? 0);
                    bool validMetric = comparison.Available;
                    double metricValue = comparison.Value;
                    string metricError = comparison.Error;
                    this.CaptureDecisionMetric(metricTrend, trigger.Metric, marketPair,
                      trigger.MarketTrendRelation, validMetric ? metricValue : (double?)null, metricError,
                      "SMS activation", marketSetting.SettingName, "#" + (triggerIndex + 1), trigger.DeltaLookbackMinutes, comparison.Evidence);
                    bool metricTriggered = comparison.Triggered;
                    triggerResults.Add(validMetric ? (bool?)metricTriggered : null);
                    triggerTagsResults[trigger.Tag] = validMetric ? (bool?)metricTriggered : null;
                    if (debugSmsDeltas)
                      LogSmsDelta("SMS activation", marketSetting.SettingName, marketPair, triggerIndex + 1, metricTrend,
                        trigger.Metric, trigger.MarketTrendRelation, trigger.DeltaLookbackMinutes, validMetric ? metricTriggered : null, metricValue, comparison.Evidence);
                    if (metricTriggered)
                    {
                      int? minutes = EffectiveDeltaLookback(metricTrend, trigger.MarketTrendRelation, trigger.DeltaLookbackMinutes);
                      relevantTriggers.Add(triggerIndex, metricValue);
                      matchedSingleMarketTriggers.Add(marketSetting.SettingName + ": " +
                        (comparison.Evidence?.ToString() ?? (trigger.MarketTrendName +
                          " [" + MarketTrendMetrics.Normalize(trigger.Metric) + "]" +
                          DeltaLabel(minutes) + " - Value: " + FormatTriggerValue(metricValue, minutes) +
                          MarketTrendMetricTriggerResolver.GetUnit(trigger.Metric))));
                    }
                    else if (!validMetric)
                    {
                      this._raidMetricWarnings.ReportUnavailable(
                        trigger.MarketTrendName, trigger.Metric, metricError,
                        "SMS activation", marketSetting.SettingName, marketPair,
                        trigger.MarketTrendRelation,
                        String.IsNullOrWhiteSpace(trigger.Tag) ? "#" + (triggerIndex + 1) : "tag=" + trigger.Tag, trigger.DeltaLookbackMinutes);
                    }
                  }
                  
                  else
                  {
                    triggerResults.Add(null);
                    triggerTagsResults[trigger.Tag] = null;
                    this.CaptureDecisionMetric(metricTrend ?? new MarketTrend { Name = trigger.MarketTrendName },
                      trigger.Metric, marketPair, trigger.MarketTrendRelation, null,
                      "Referenced MarketTrend is missing or cannot supply normalized metrics.",
                      "SMS activation", marketSetting.SettingName, "#" + (triggerIndex + 1), trigger.DeltaLookbackMinutes);
                    this._raidMetricWarnings.ReportUnavailable(trigger.MarketTrendName, trigger.Metric,
                      "Referenced MarketTrend is missing or cannot supply normalized metrics.",
                      "SMS activation", marketSetting.SettingName, marketPair,
                      trigger.MarketTrendRelation, "#" + (triggerIndex + 1), trigger.DeltaLookbackMinutes);
                  }
                  #endregion
                }
                triggerIndex++;
              } // End loop SMS triggers


              // The complete condition, not any single trigger, determines
              // eligibility. Unknown branches can be masked by true OR /
              // false AND, but a final unknown cannot freshly activate SMS.
              bool settingTriggered;
              bool activationIndeterminate;
              try
              {
                Core.MarketAnalyzer.MarketData.TriggerTruthValue smsResult =
                  Core.MarketAnalyzer.MarketData.ThreeValuedTriggerLogic.Evaluate(
                    marketSetting.TriggerConnection,
                    triggerResults.Select(value => !value.HasValue
                      ? Core.MarketAnalyzer.MarketData.TriggerTruthValue.Unavailable
                      : value.Value
                        ? Core.MarketAnalyzer.MarketData.TriggerTruthValue.True
                        : Core.MarketAnalyzer.MarketData.TriggerTruthValue.False).ToList(),
                    triggerTagsResults.ToDictionary(pair => pair.Key,
                      pair => !pair.Value.HasValue
                        ? Core.MarketAnalyzer.MarketData.TriggerTruthValue.Unavailable
                        : pair.Value.Value
                          ? Core.MarketAnalyzer.MarketData.TriggerTruthValue.True
                          : Core.MarketAnalyzer.MarketData.TriggerTruthValue.False));
                settingTriggered = smsResult == Core.MarketAnalyzer.MarketData.TriggerTruthValue.True;
                activationIndeterminate = smsResult == TriggerTruthValue.Unavailable;
                if (activationIndeterminate)
                {
                  TrackUnavailableSms(marketPair, marketSetting, "activation");
                  // A possibly true StopProcess policy must also prevent
                  // later SMS activation on this particular market.
                  if (marketSetting.StopProcessWhenTriggered)
                  {
                    stopTriggers = true;
                    // Keep an already applied stronger rule on unknown. For a fresh
                    // candidate allow only its explicitly paired lower tier to qualify.
                    permittedFallback = smss == null ? marketSetting.IndeterminateFallbackSetting : null;
                  }
                }
              }
              catch (Exception ex)
              {
                this.Log.DoLogError("ERROR: Trigger Connection for single market setting " +
                  marketSetting.SettingName + " is invalid or missing. Program halted. " + ex.Message);
                Environment.Exit(1);
                return;
              }
              #endregion

              bool isFreshTrigger = true;

              // Missing observations cannot prove that a previously applied SMS
              // ended. Keep its activation snapshot until the result is known.
              if (!settingTriggered && activationIndeterminate && smss != null)
              {
                settingTriggered = true;
                isFreshTrigger = false;
                matchedSingleMarketTriggers = MatchedMarketTriggerContent.CopyForSnapshot(
                  smss.TriggerSnapshot?.MatchedTriggersContent ?? new List<string>());
              }

              // Setting not triggered -> Check if it is already active as a long term SMS using Off Triggers
              if (!settingTriggered)
              {
                if (smss != null)
                {
                  if (marketSetting.OffTriggers != null)
                  {
                    if (marketSetting.OffTriggers.Count > 0)
                    {
                      // Setting already active and using off triggers -> set as triggered
                      settingTriggered = true;
                      isFreshTrigger = false;

                      matchedSingleMarketTriggers = new List<string>();
                      foreach (string matchedTriggerContent in smss.TriggerSnapshot.MatchedTriggersContent)
                      {
                        if (matchedTriggerContent.StartsWith(marketSetting.SettingName + ":"))
                        {
                          matchedSingleMarketTriggers.Add(matchedTriggerContent);
                        }
                      }

                      int removalLength = matchedSingleMarketTriggers.Count - marketSetting.Triggers.Count;
                      if (removalLength > 0)
                      {
                        matchedSingleMarketTriggers.RemoveRange(0, removalLength);
                      }

                    }
                  }
                }
              }

              // Setting got triggered -> Activate it!
              if (settingTriggered)
              {

                // Aggregate comment-line triggers without sharing a mutable
                // list with this setting's persisted trigger snapshot.
                MatchedMarketTriggerContent.Append(matchedMarketTriggers, marketPair, matchedSingleMarketTriggers);

                if (!this.TriggeredSingleMarketSettings.ContainsKey(marketPair))
                {
                  List<SingleMarketSetting> smsList = new List<SingleMarketSetting>();
                  smsList.Add(marketSetting);
                  this.TriggeredSingleMarketSettings.Add(marketPair, smsList);
                }
                else
                {
                  this.TriggeredSingleMarketSettings[marketPair].Add(marketSetting);
                }

                // Counting triggered setting
                if (!this.SingleMarketSettingsCount.ContainsKey(marketSetting.SettingName))
                {
                  this.SingleMarketSettingsCount.Add(marketSetting.SettingName, 1);
                }
                else
                {
                  this.SingleMarketSettingsCount[marketSetting.SettingName]++;
                }

                if (isFreshTrigger)
                {

                  // Check if this setting is already active for this market
                  if (smss == null || marketSetting.RefreshOffTriggers)
                  {
                    if (smss == null)
                    {
                      smss = new SingleMarketSettingSummary();
                    }
                    else
                    {
                      this.SingleMarketSettingSummaries.Remove(smss);
                    }

                    smss.ActivationDateTimeUTC = DateTime.UtcNow;
                    smss.Market = marketPair;
                    smss.SingleMarketSetting = marketSetting;
                    smss.TriggerSnapshot = new TriggerSnapshot();
                    smss.TriggerSnapshot.Last24hVolume = 0;
                    smss.TriggerSnapshot.LastPrice = 0;
                    smss.TriggerSnapshot.RelevantTriggers = relevantTriggers;
                    smss.TriggerSnapshot.MatchedTriggersContent = MatchedMarketTriggerContent.CopyForSnapshot(matchedSingleMarketTriggers);

                    if (this._recentMarketSnapshots.TryGetValue(marketPair, out Market recentMarket))
                    {
                      smss.TriggerSnapshot.Last24hVolume = recentMarket.Volume24h;
                      smss.TriggerSnapshot.LastPrice = recentMarket.Price;
                    }

                    this.SingleMarketSettingSummaries.Add(smss);

                  }
                  else
                  {
                  }
                }

                // Stop processing other settings if configured
                if (marketSetting.StopProcessWhenTriggered)
                {
                  stopTriggers = true;
                }
              }
              else
              {
                if (smss != null) this.SingleMarketSettingSummaries.Remove(smss);
              }
            }
          } // End loop single market settings

        } // End loop through markets

        // Ordinary INFO line in both the Analyzer log file and console.
        this.Log.DoLogInfo("SMS evaluation (" + this.MarketList.Count + " markets): done (" +
          this.TriggeredSingleMarketSettings.Count + " active markets).");

        // Persist only SMS that are actually part of this raid's desired
        // configuration; filtered/removed settings must not remain latched.
        this.SingleMarketSettingSummaries.RemoveAll(summary =>
          !this.TriggeredSingleMarketSettings.TryGetValue(summary.Market, out List<SingleMarketSetting> active)
          || !active.Any(setting => String.Equals(setting.SettingName, summary.SingleMarketSetting.SettingName,
            StringComparison.OrdinalIgnoreCase)));

        // Did we trigger any SMS?
        if (this.TriggeredSingleMarketSettings.Count > 0)
        {
          this.Log.DoLogInfo("Building single market settings...");

          // Write single market settings
          var newSingleMarketSettings = SettingsHandler.CompileSingleMarketProperties(this, matchedMarketTriggers);

          // Compare against last run to see if they have changed or not
          if (_lastActiveSingleMarketSettings == null || haveSingleMarketSettingsHaveChanged(_lastActiveSingleMarketSettings, newSingleMarketSettings))
          {
            // Single market settings differ from the last raid, so update
            this.SingleMarketSettingChanged = true;
          }

          // Buffer for next raid
          _lastActiveSingleMarketSettings = newSingleMarketSettings;

          this.Log.DoLogInfo("Building single market settings completed.");
        }
        else
        {
          this.Log.DoLogInfo("No settings triggered for single markets.");

          // Remove single market settings if no triggers are met - if necessary
          bool hadAppliedSms = _lastActiveSingleMarketSettings != null && _lastActiveSingleMarketSettings.Count > 0;
          this.SingleMarketSettingChanged = SettingsHandler.RemoveSingleMarketSettings(this) || hadAppliedSms;
          _lastActiveSingleMarketSettings = new List<KeyValuePair<string, string>>();
        }
      }
      else
      {
        this.Log.DoLogInfo("No single market settings found.");
        this.SingleMarketSettingSummaries.Clear();
        this.SingleMarketSettingChanged = SettingsHandler.RemoveSingleMarketSettings(this)
          || (_lastActiveSingleMarketSettings != null && _lastActiveSingleMarketSettings.Count > 0);
        _lastActiveSingleMarketSettings = new List<KeyValuePair<string, string>>();
      }
      ApplyUnavailableSmsSafeguards();
    }

    private bool haveSingleMarketSettingsHaveChanged(List<KeyValuePair<string, string>> oldMarketTriggers, List<KeyValuePair<string, string>> newMarketTriggers)
    {
      // Check if the SMS settings have changed between raids
      string oldSms = "", newSms = "";

      foreach (var entry in oldMarketTriggers)
      {
        oldSms += string.Format("{0}: {1}|", entry.Key, entry.Value);
      }

      foreach (var entry in newMarketTriggers)
      {
        newSms += string.Format("{0}: {1}|", entry.Key, entry.Value);
      }

      return !string.Equals(oldSms, newSms, StringComparison.OrdinalIgnoreCase);
    }

    private string DeliveryCheckpointPath => Path.Combine(Directory.GetCurrentDirectory(), Constants.PTMagicPathData, "ConfigurationDeliveryState.json");
    private string StartupGuardCheckpointPath => Path.Combine(Directory.GetCurrentDirectory(), Constants.PTMagicPathData, "StartupSellOnlyModeState.json");

    private string StartupGuardDestinationFingerprint()
    {
      Application app = this.PTMagicConfiguration.GeneralSettings.Application;
      // Ownership follows the destinations, not a particular token or preset.
      return ConfigurationPayload.Hash(JsonConvert.SerializeObject(new[]
      {
        app.ProfitTrailerMonitorURL?.Trim().TrimEnd('/'), app.ProfitTrailerMonitorURLXtra?.Trim()
      }));
    }

    private string DestinationFingerprint()
    {
      Application app = this.PTMagicConfiguration.GeneralSettings.Application;
      return ConfigurationPayload.Hash(JsonConvert.SerializeObject(new[]
      {
        app.ProfitTrailerMonitorURL, app.ProfitTrailerMonitorURLXtra,
        app.ProfitTrailerLicense, app.ProfitTrailerLicenseXtra, app.ProfitTrailerDefaultSettingName
      }));
    }

    private void InitializeDeliveryTracking()
    {
      _deliveryDestinationHash = DestinationFingerprint();
      _deliveryTestMode = this.PTMagicConfiguration.GeneralSettings.Application.TestMode;
      ConfigurationDeliveryState state = null;
      try
      {
        state = ConfigurationDeliveryCoordinator.Load(DeliveryCheckpointPath);
        if (state != null && state.DestinationHash != DestinationFingerprint()) state = null;
      }
      catch (Exception exception)
      {
        this.Log.DoLogWarn("Configuration acknowledgement checkpoint could not be restored: " + exception.GetType().Name + ".");
      }
      _configurationDelivery = new ConfigurationDeliveryCoordinator(state);
      _firstSuccessfulRaidPending = true;
      StartupSellOnlyModeState guardState = null;
      try
      {
        guardState = StartupSellOnlyModeState.Load(StartupGuardCheckpointPath);
        if (guardState != null && guardState.DestinationHash != StartupGuardDestinationFingerprint()) guardState = null;
      }
      catch (Exception exception)
      {
        this.Log.DoLogWarn("Startup global SOM checkpoint could not be restored: " + exception.GetType().Name + ".");
      }
      // A legacy PendingRelease never authorizes global SOM OFF.
      _startupGuardPending = guardState?.EnableIntentPending == true;
      _startupGuardManualReviewRequired = guardState?.ManualReviewRequired == true ||
        _startupGuardPending || guardState?.EnabledAcknowledged == true;
      _startupGuardActive = guardState?.EnabledAcknowledged == true;
      // The user-facing notice belongs to THIS process startup, not to
      // a previous process. The checkpoint continues to record manual review.
      _startupGuardNoticeRaidCount = _startupEnableAttemptedThisProcess
        ? _startupGuardNoticeRaidCount : 0;
      _startupGuardStatus = _startupGuardPending
        ? "SOM enable uncertain; inspect PT manually"
        : _startupGuardManualReviewRequired ? "SOM left to user; review manually in PT" : "Inactive";
      _startupGuardDelivery = ConfigurationDeliveryResult.Deferred("Startup global SOM has not been checked in this process.");
      _lastEffectivePayload = null;
      GlobalSetting confirmed = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings
        .Find(setting => String.Equals(setting.SettingName, state?.AppliedSettingName, StringComparison.OrdinalIgnoreCase));
      if (confirmed != null)
      {
        this.ActiveSetting = confirmed;
        this.ActiveSettingName = confirmed.SettingName;
        this.LastSettingsChange = state.AppliedAtUtc?.UtcDateTime ?? Constants.confMinDate;
      }
    }

    private void EnsureDeliveryContext()
    {
      bool testMode = this.PTMagicConfiguration.GeneralSettings.Application.TestMode;
      if (_deliveryDestinationHash != DestinationFingerprint() || (_deliveryTestMode.HasValue && _deliveryTestMode.Value != testMode))
        this.InitializeDeliveryTracking();
      _deliveryTestMode = testMode;
    }

    private ConfigurationDeliveryResult SendConfiguration(ConfigurationPayload payload) =>
      _configurationSender != null ? _configurationSender(payload) :
      SettingsAPI.SendPropertyLinesToAPI(payload.Pairs.ToList(), payload.Dca.ToList(), payload.Indicators.ToList(),
        this.PTMagicConfiguration, this.Log,
        canSend: () => _provisionalDecision || (_decisionFresh = this.IsRaidFresh(out _)));

    // Global SOM is enable-only. A plain boolean setter cannot tell a user
    // switch from PTMagic's startup request; never issue enabled=false.
    private ConfigurationDeliveryResult EnableStartupGlobalSellOnlyMode()
    {
      if (this.PTMagicConfiguration.GeneralSettings.Application.TestMode)
        return new ConfigurationDeliveryResult { Succeeded = true, Simulated = true,
          Status = "TestMode startup global SOM enable preview" };
      return _globalSellOnlyModeSender != null ? _globalSellOnlyModeSender(true)
        : GlobalSellOnlyModeAPI.Set(this.PTMagicConfiguration, true, this.Log);
    }

    private void SaveDeliveryCheckpoint()
    {
      if (this.PTMagicConfiguration.GeneralSettings.Application.TestMode) return;
      try { _configurationDelivery.SaveConfirmed(DeliveryCheckpointPath); }
      catch (Exception exception)
      {
        this.Log.DoLogError("PT acknowledged configuration, but its checkpoint could not be saved: " + exception.GetType().Name + ".");
      }
    }

    private ConfigurationPayload _lastEffectivePayload;

    private void SaveStartupGuardCheckpoint()
    {
      if (this.PTMagicConfiguration.GeneralSettings.Application.TestMode) return;
      new StartupSellOnlyModeState
      {
        DestinationHash = StartupGuardDestinationFingerprint(), EnableIntentPending = _startupGuardPending,
        EnabledAcknowledged = _startupGuardActive,
        ManualReviewRequired = _startupGuardManualReviewRequired,
        NoticeRaidCount = _startupGuardNoticeRaidCount
      }.Save(StartupGuardCheckpointPath);
    }

    private void SaveAcknowledgedStartupGuardCheckpoint()
    {
      try { this.SaveStartupGuardCheckpoint(); }
      catch (Exception exception)
      {
        // An HTTP acknowledgement remains real even if its metadata cannot be
        // saved. A prior pending marker causes conservative replay on restart.
        this.Log.DoLogError("Global SOM command acknowledged, but its checkpoint could not be saved: " + exception.GetType().Name + ".");
      }
    }

    private bool ShouldShowStartupSomNotice() =>
      this.PTMagicConfiguration?.GeneralSettings?.Application?.TestMode == false &&
      _startupGuardManualReviewRequired && _startupGuardNoticeRaidCount >= 1 &&
      _startupGuardNoticeRaidCount <= 2;

    private void CountStartupSomNoticeRaid()
    {
      if (this.PTMagicConfiguration.GeneralSettings.Application.TestMode ||
          !_startupGuardManualReviewRequired) return;
      if (_startupGuardNoticeRaidCount < 3)
      {
        _startupGuardNoticeRaidCount++;
        this.SaveAcknowledgedStartupGuardCheckpoint();
      }
      this.UpdateDeliverySummary();
    }

    private void EnsureStartupSellOnlyMode()
    {
      if (!_firstSuccessfulRaidPending) return;
      Application app = this.PTMagicConfiguration.GeneralSettings.Application;
      if (!app.StartupSellOnlyMode)
      {
        // Turning the option off never requests an automatic SOM release.
        this.UpdateDeliverySummary();
        return;
      }
      if (app.TestMode)
      {
        _startupGuardStatus = "TestMode SOM preview (PT unchanged)";
        _startupGuardDelivery = new ConfigurationDeliveryResult
        {
          Succeeded = true, Simulated = true, Status = "TestMode SOM enable preview"
        };
        this.Log.DoLogInfo("TESTMODE: startup global SOM preview; no PT API command was sent.");
        this.UpdateDeliverySummary();
        return;
      }
      // A previous successful or uncertain command is never replayed on
      // restart or later raids: it could overwrite the user's manual choice.
      if (_startupEnableAttemptedThisProcess && _startupGuardPending)
      {
        _startupGuardStatus = "SOM enable unconfirmed; manually inspect PT";
        this.UpdateDeliverySummary();
        throw new InvalidOperationException("Startup global SOM remains unconfirmed; bootstrap deferred.");
      }
      if (_startupEnableAttemptedThisProcess)
      {
        this.UpdateDeliverySummary();
        return;
      }
      if (_startupGuardPending)
      {
        _startupGuardStatus = "Previous SOM enable uncertain; inspect PT manually";
        this.UpdateDeliverySummary();
        throw new InvalidOperationException("Prior startup SOM enable is unconfirmed; manually inspect PT before continuing.");
      }

      _startupGuardPending = true;
      _startupGuardManualReviewRequired = true;
      _startupGuardStatus = "SOM enable pending; manual PT review required";
      this.SaveStartupGuardCheckpoint(); // intent before the external command
      _startupEnableAttemptedThisProcess = true;
      try
      {
        _startupGuardDelivery = this.EnableStartupGlobalSellOnlyMode() ??
          ConfigurationDeliveryResult.Failed("Global SOM API returned no acknowledgement.");
      }
      catch (Exception exception)
      {
        _startupGuardDelivery = ConfigurationDeliveryResult.Failed(
          "Global SOM enable exception: " + exception.GetType().Name);
      }
      if (!_startupGuardDelivery.Succeeded)
      {
        _startupGuardStatus = "SOM enable unconfirmed; inspect PT manually";
        this.Log.DoLogError(_startupGuardDelivery.Error);
        this.UpdateDeliverySummary();
        throw new InvalidOperationException(
          "Startup global SOM was not acknowledged. Check PT before continuing.");
      }
      _startupGuardPending = false;
      _startupGuardActive = true;
      _startupGuardStatus = "PTMagic requested SOM ON; manual release required in PT";
      this.SaveAcknowledgedStartupGuardCheckpoint();
      this.Log.DoLogWarn("PTMagic enabled global SOM. PTMagic will NOT disable SOM automatically. " +
        "Manually turn it off in ProfitTrailer when ready to resume new and DCA buys.");
      this.UpdateDeliverySummary();
    }

    private void CompleteStartupSellOnlyMode()
    {
      // The normal configuration acknowledgement is independent of the PT
      // global SOM flag. Leave its state entirely under the user's control.
      if (!_startupGuardManualReviewRequired) return;
      _startupGuardStatus = "Analysis complete; SOM unchanged; release manually in PT";
      this.SaveAcknowledgedStartupGuardCheckpoint();
    }

    private bool IsRaidFresh(out string reason)
    {
      // Even a volume/age-only configuration needs a completed, current raid.
      // Never reuse the preceding raid's timestamp before this one has built.
      if (!_raidAnalysisBuilt)
      {
        reason = "The current raid has not completed its market-data analysis.";
        return false;
      }
      return BinanceFuturesAnalyticsRuntime.IsDecisionFresh(this.PTMagicConfiguration, out reason);
    }

    private void RestoreRaidState()
    {
      if (_raidPriorSetting != null)
      {
        this.ActiveSetting = _raidPriorSetting;
        this.ActiveSettingName = _raidPriorSetting.SettingName;
        this.LastSettingsChange = _raidPriorSettingsChange;
        if (this.LastRuntimeSummary != null) this.LastRuntimeSummary.CurrentGlobalSetting = _raidPriorSetting;
      }
      if (_raidPriorSms != null) this.SingleMarketSettingSummaries = _raidPriorSms;
      this.TriggeredSingleMarketSettings = _raidPriorSms == null
        ? new Dictionary<string, List<SingleMarketSetting>>()
        : _raidPriorSms.Where(summary => summary?.SingleMarketSetting != null)
          .GroupBy(summary => summary.Market, StringComparer.OrdinalIgnoreCase)
          .ToDictionary(group => group.Key, group => group.Select(summary => summary.SingleMarketSetting).ToList(), StringComparer.OrdinalIgnoreCase);
      this.SingleMarketSettingsCount = this.TriggeredSingleMarketSettings.Values.SelectMany(settings => settings)
        .GroupBy(setting => setting.SettingName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
      if (_lastEffectivePayload != null)
      {
        this.PairsLines = _lastEffectivePayload.Pairs.ToList();
        this.DCALines = _lastEffectivePayload.Dca.ToList();
        this.IndicatorsLines = _lastEffectivePayload.Indicators.ToList();
      }
      else if (this.ActiveSetting != null)
      {
        try { SettingsHandler.CompileProperties(this, this.ActiveSetting, this.LastSettingsChange.ToLocalTime()); }
        catch (Exception exception) { this.Log.DoLogWarn("Unable to reconstruct the previous preset for display: " + exception.GetType().Name + ". Confirmed delivery was not changed."); }
      }
    }

    private static void EnforceFailSafeSellOnly(List<string> pairs)
    {
      if (pairs == null) throw new InvalidOperationException("FAILSAFE requires compiled PAIRS properties.");
      bool found = false;
      for (int i = 0; i < pairs.Count; i++)
      {
        string line = pairs[i] ?? "";
        int equal = line.IndexOf('=');
        if (equal < 0 || !line.Substring(0, equal).Trim().Equals(
              "DEFAULT_sell_only_mode_enabled", StringComparison.OrdinalIgnoreCase)) continue;
        pairs[i] = "DEFAULT_sell_only_mode_enabled = true";
        found = true;
      }
      // The ordinary property override engine cannot insert a missing key.
      // An explicitly configured FAILSAFE must nevertheless prohibit buys.
      if (!found) pairs.Add("DEFAULT_sell_only_mode_enabled = true");
    }

    private GlobalSetting FindFailSafe() =>
      this.PTMagicConfiguration?.AnalyzerSettings?.GlobalSettings?
        .Find(setting => IncompleteGlobalPolicy.IsFailSafe(setting.SettingName));

    private void ResetProvisionalSms()
    {
      this.TriggeredSingleMarketSettings.Clear();
      this.SingleMarketSettingsCount.Clear();
      bool removed = SettingsHandler.RemoveSingleMarketSettings(this)
        || this.SingleMarketSettingSummaries.Count > 0;
      this.SingleMarketSettingChanged = this.SingleMarketSettingChanged || removed;
      this.SingleMarketSettingSummaries.Clear();
    }

    private void PrepareProvisionalDelivery()
    {
      _decisionFresh = this.IsRaidFresh(out string reason);
      _provisionalDecision = !_decisionFresh || _selectionIndeterminate || _missingGlobalData;
      _incompleteDataReason = !_decisionFresh ? reason :
        _provisionalDecision ? "No ordinary Global expression matched conclusively; using best available evidence." : "";
      _smsSuppressed = false;
      if (!_provisionalDecision) return;
      GlobalSetting failSafe = FindFailSafe();
      if (failSafe == null && _decisionFresh) return;
      _smsSuppressed = true;
      if (failSafe != null)
      {
        this.GlobalSettingWritten = true;
        SettingsHandler.CompileProperties(this, failSafe, DateTime.Now);
        EnforceFailSafeSellOnly(this.PairsLines);
        this.ActiveSetting = failSafe;
        this.ActiveSettingName = failSafe.SettingName;
        this.LastRuntimeSummary.CurrentGlobalSetting = failSafe;
      }
      else if (this.ActiveSetting != null)
      {
        this.GlobalSettingWritten = true;
        SettingsHandler.CompileProperties(this, this.ActiveSetting, DateTime.Now);
      }
      _desiredHeldDefense = null;
      _desiredHeldPolicyHash = null;
      ResetProvisionalSms();
    }

    // The watchdog reports missing analysis, but does not infer a replacement
    // trading policy from absence of new data. In particular DEFAULT may be
    // more permissive than the last valid Global. Only a completed raid may
    // compile and deliver Global/SMS settings to ProfitTrailer.
    private void WatchdogTick(bool force = false)
    {
      try
      {
        Application app = this.PTMagicConfiguration?.GeneralSettings?.Application;
        if (app == null || !app.IsEnabled) return;
        lock (_deliveryGate)
        {
          DateTimeOffset now = DateTimeOffset.UtcNow;
          double ageSeconds = (now - _lastFreshAnalysisUtc).TotalSeconds;
          double scheduledSeconds = Math.Max(0,
            this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.IntervalMinutes) * 60.0;
          // An ordinary scheduled analysis needs time to finish before it can
          // be considered missing. A warning never changes delivered settings.
          double warningAgeSeconds = Math.Max(app.MaxAnalysisAgeSeconds, scheduledSeconds + 30);
          if (!force && ageSeconds <= warningAgeSeconds) return;
          if ((now - _lastWatchdogAttemptUtc).TotalSeconds < 60) return;
          _lastWatchdogAttemptUtc = now;
          string reason = force ? "An analysis raid failed." :
            "No fresh completed analysis for " +
            ageSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) +
            " seconds (warning threshold " +
            warningAgeSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds).";
          this.Log.DoLogWarn("Analysis watchdog warning: " + reason +
            " Retaining last delivered PT configuration; no fallback Global applied.");
        }
      }
      catch (Exception exception)
      {
        this.Log?.DoLogWarn("Analysis watchdog monitoring failed: " +
          exception.GetType().Name + ".");
      }
    }

    private void SaveProfitTrailerProperties()
    {
      lock (_deliveryGate) SaveProfitTrailerPropertiesCore();
    }

    private void SaveProfitTrailerPropertiesCore()
    {
      // Recheck observation age and the Global result immediately before delivery.
      PrepareProvisionalDelivery();
      _desiredGlobalSettingName = this.ActiveSettingName;
      _desiredSms = this.TriggeredSingleMarketSettings
        .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
        .SelectMany(pair => pair.Value.Select(setting => pair.Key + "/" + setting.SettingName)).ToArray();
      // A new observation can change PAIRS without a Global switch. Late FAILSAFE selection
      // and SMS suppression must be settled before resolving the selected Global.
      if (_smsSuppressed) PairsRecorder?.SuppressSms();
      this.PairsLines = PairsMetricFormula.RenderGlobal(this, this.PairsLines, _decisionFresh, PairsRecorder);
      ConfigurationPayload desired = new ConfigurationPayload(this.ActiveSettingName, this.PairsLines,
        this.DCALines, this.IndicatorsLines, DestinationFingerprint(),
        this.PTMagicConfiguration.AnalyzerSettings.HeldMarketDefenseProperty, _desiredHeldDefense, _desiredHeldPolicyHash,
        _provisionalDecision, _incompleteDataReason, _smsSuppressed);
      _desiredPayloadHash = desired.PayloadHash;
      _decisionFresh = this.IsRaidFresh(out string freshnessReason);
      if (_startupGuardPending)
      {
        _raidDelivery = ConfigurationDeliveryResult.Deferred(
          "Startup SOM enable is unconfirmed; manually inspect PT before configuration delivery.");
        this.RestoreRaidState();
        this.UpdateDeliverySummary();
        this.Log.DoLogWarn("PT configuration deferred: " + _raidDelivery.Error);
        return;
      }

      // Compare the full desired payload against the last acknowledgement. This
      // covers removal of the last SMS and retries even when selection is unchanged.
      var decisionUtc = DateTimeOffset.UtcNow;
      _raidDelivery = _configurationDelivery.Deliver(desired, SendConfiguration,
        this.PTMagicConfiguration.GeneralSettings.Application.TestMode,
        this.EnforceSettingsReapply || _firstSuccessfulRaidPending);
      LogCandleTiming(BinanceFuturesAnalyticsRuntime.CurrentRaidAsOfUtc, decisionUtc, DateTimeOffset.UtcNow);
      if (_raidDelivery.Succeeded)
      {
        _normalDecisionCommittedThisRaid = true;
        _firstSuccessfulRaidPending = false;
        _lastEffectivePayload = desired;
        if (_raidTemplate?.IsValueCreated == true && ActiveSetting.UsesTemplate(PTMagicConfiguration.AnalyzerSettings))
          _lastTemplate = _raidTemplate.Value;
        bool switched = !String.Equals(_raidPriorSetting?.SettingName, this.ActiveSettingName, StringComparison.OrdinalIgnoreCase);
        if (switched || this.GlobalSettingWritten) this.LastSettingsChange = DateTime.UtcNow;
        if (switched) this.LastRuntimeSummary.LastGlobalSettingSwitch = this.LastRuntime;
        this.SaveDeliveryCheckpoint();
        this.CompleteStartupSellOnlyMode();
        this.Log.DoLogInfo(_raidDelivery.Simulated
          ? "TESTMODE: configuration evaluated; no updates sent to PT."
          : _raidDelivery.Attempted ? "Complete configuration acknowledged by all PT targets."
          : "Confirmed PT configuration unchanged; no update required.");
        if (switched && !_raidDelivery.Simulated && this.PTMagicConfiguration.GeneralSettings.Telegram.IsEnabled)
        {
          try
          {
            TelegramHelper.SendMessage(this.PTMagicConfiguration.GeneralSettings.Telegram.BotToken,
              this.PTMagicConfiguration.GeneralSettings.Telegram.ChatId,
              this.PTMagicConfiguration.GeneralSettings.Application.InstanceName + ": Setting applied: " + this.ActiveSettingName + ".",
              this.PTMagicConfiguration.GeneralSettings.Telegram.SilentMode, this.Log);
          }
          catch (Exception exception) { this.Log.DoLogCritical("Failed to send setting confirmation", exception); }
        }
      }
      else
      {
        this.RestoreRaidState();
        this.Log.DoLogError("PT configuration delivery failed; the desired update remains pending and will be retried after a fresh raid.");
      }
      this.UpdateDeliverySummary();
    }

    private void SetRuntimeIdentity(Summary summary)
    {
      summary.Version = this.CurrentVersion?.ToString(3) ?? "";
      summary.BuildNumber = BuildIdentity.CommitBuildNumber;
      summary.SourceRevision = BuildIdentity.SourceRevision;
    }

    private void UpdateDeliverySummary()
    {
      if (this.LastRuntimeSummary == null) return;
      this.LastRuntimeSummary.DesiredGlobalSettingName = _desiredGlobalSettingName;
      this.LastRuntimeSummary.AppliedGlobalSettingName = _configurationDelivery.Confirmed.AppliedSettingName;
      this.LastRuntimeSummary.ConfigurationDeliveryStatus = _raidDelivery.Status;
      this.LastRuntimeSummary.ConfirmedIncompleteData = _configurationDelivery.Confirmed.IncompleteData;
      this.LastRuntimeSummary.ConfirmedIncompleteDataReason = _configurationDelivery.Confirmed.IncompleteDataReason;
      this.LastRuntimeSummary.ConfirmedSmsSuppressed = _configurationDelivery.Confirmed.SmsSuppressed;
      this.LastRuntimeSummary.StartupSellOnlyModeActive = _startupGuardActive;
      this.LastRuntimeSummary.StartupSellOnlyModePending = _startupGuardPending;
      this.LastRuntimeSummary.StartupSellOnlyModeManualReviewRequired = _startupGuardManualReviewRequired;
      this.LastRuntimeSummary.StartupSellOnlyModeNoticeVisible = this.ShouldShowStartupSomNotice();
      this.LastRuntimeSummary.StartupSellOnlyModeStatus = _startupGuardStatus;
      this.LastRuntimeSummary.AnalysisAsOfUtc = _raidAnalysisBuilt ? BinanceFuturesAnalyticsRuntime.CurrentRaidAsOfUtc : null;
      SetRuntimeIdentity(this.LastRuntimeSummary);
      this.LastRuntimeSummary.CurrentGlobalSetting ??= this.ActiveSetting;
    }

    private void PersistFailedRaidSummary()
    {
      // Failures before the full market summary must still be visible in the
      // Monitor. Preserve the last market data while updating delivery state.
      try
      {
        string directory = Path.Combine(Directory.GetCurrentDirectory(), Constants.PTMagicPathData);
        string path = Path.Combine(directory, RuntimeSummaryFile.FileName);
        Summary summary = File.Exists(path)
          ? JsonConvert.DeserializeObject<Summary>(File.ReadAllText(path)) ?? new Summary() : new Summary();
        summary.LastRuntime = this.LastRuntime;
        summary.LastRuntimeSeconds = (int)Math.Max(0, Math.Ceiling((DateTime.UtcNow - this.LastRuntime).TotalSeconds));
        SetRuntimeIdentity(summary);
        summary.OffTriggerReadings = null;
        summary.HeldDefenseComparisons = null;
        summary.CurrentGlobalSetting = this.ActiveSetting;
        summary.DesiredGlobalSettingName = _desiredGlobalSettingName;
        summary.AppliedGlobalSettingName = _configurationDelivery.Confirmed.AppliedSettingName;
        summary.ConfigurationDeliveryStatus = _raidDelivery.Status;
        summary.ConfirmedIncompleteData = _configurationDelivery.Confirmed.IncompleteData;
        summary.ConfirmedIncompleteDataReason = _configurationDelivery.Confirmed.IncompleteDataReason;
        summary.ConfirmedSmsSuppressed = _configurationDelivery.Confirmed.SmsSuppressed;
        summary.StartupSellOnlyModeActive = _startupGuardActive;
        summary.StartupSellOnlyModePending = _startupGuardPending;
        summary.StartupSellOnlyModeManualReviewRequired = _startupGuardManualReviewRequired;
        summary.StartupSellOnlyModeNoticeVisible = this.ShouldShowStartupSomNotice();
        summary.StartupSellOnlyModeStatus = _startupGuardStatus;
        summary.AnalysisAsOfUtc = _raidAnalysisBuilt ? BinanceFuturesAnalyticsRuntime.CurrentRaidAsOfUtc : null;
        RuntimeSummaryFile.Publish(directory, JsonConvert.SerializeObject(summary));
      }
      catch (Exception exception)
      {
        this.Log.DoLogWarn("Failed raid status could not be saved: " + exception.GetType().Name + ".");
      }
    }

    private void CaptureDecisionMetric(MarketTrend trend, string metric, string symbol, string relation,
      double? value, string reason, string scope, string settingName, string triggerId, int? deltaLookbackMinutes,
      ComparisonEvidence evidence = null)
    {
      if (!this.PTMagicConfiguration.GeneralSettings.Application.DecisionHistoryEnabled) return;
      string name = MarketTrendMetrics.Normalize(metric);
      FeatureValueSnapshot feature;
      DateTimeOffset? previousSourceTime = null;
      double? currentMatchedValue = null, previousMatchedValue = null;
      if (MarketTrendDeltaSelection.IsDeltaRelation(relation))
      {
        // Keep the exact comparison's timestamps and matched-volume evidence, even when unavailable.
        BinanceFuturesAnalyticsRuntime.TryGetDelta(trend?.Name, name, symbol,
          out MetricDeltaObservation comparison, deltaLookbackMinutes);
        previousSourceTime = comparison?.PreviousSourceDataTimestampUtc;
        feature = comparison?.Delta;
        if (VolumeDistributionCoverage.IsMetric(name))
        {
          currentMatchedValue = comparison?.Current?.Value;
          previousMatchedValue = comparison?.Previous?.Value;
        }
      }
      else
        BinanceFuturesAnalyticsRuntime.TryGetMetric(trend?.Name, name, symbol, out feature);
      string key = scope + "|" + settingName + "|" + triggerId + "|" + (trend?.Name ?? "")
        + "|" + name + "|" + (symbol ?? "") + "|" + (relation ?? "");
      _decisionInputs[key] = new DecisionMetricInput
      {
        Scope = scope, SettingName = settingName, TriggerId = triggerId,
        MarketTrend = trend?.Name, Metric = name, Market = symbol, Relation = relation,
        DeltaLookbackMinutes = EffectiveDeltaLookback(trend, relation, deltaLookbackMinutes),
        Comparison = evidence,
        Value = value.HasValue && double.IsFinite(value.Value) ? value : null,
        Available = value.HasValue && double.IsFinite(value.Value), Reason = reason ?? "",
        SourceDataTimestampUtc = feature?.SourceDataTimestampUtc,
        PreviousSourceDataTimestampUtc = previousSourceTime,
        CoveragePercent = feature?.CoveragePercent,
        VolumeCoverage = feature?.VolumeCoverage,
        PreviousVolumeCoverage = feature?.PreviousVolumeCoverage,
        CurrentMatchedValue = currentMatchedValue,
        PreviousMatchedValue = previousMatchedValue
      };
    }

    private void CaptureDecisionObservation(string metric, string symbol, double? value, string reason,
      string scope, string settingName, string triggerId)
    {
      if (!this.PTMagicConfiguration.GeneralSettings.Application.DecisionHistoryEnabled) return;
      string key = scope + "|" + settingName + "|" + triggerId + "|" + metric + "|" + symbol;
      _decisionInputs[key] = new DecisionMetricInput
      {
        Scope = scope, SettingName = settingName, TriggerId = triggerId,
        Metric = metric, Market = symbol, Value = value.HasValue && double.IsFinite(value.Value) ? value : null,
        Available = value.HasValue && double.IsFinite(value.Value), Reason = reason
      };
    }

    private void RecordDecisionHistory(string errorCategory = "")
    {
      if (_historyWritten || this.PTMagicConfiguration?.GeneralSettings?.Application == null) return;
      Application app = this.PTMagicConfiguration.GeneralSettings.Application;
      if (!app.DecisionHistoryEnabled) return;
      string historyStage = "building the raid record";
      try
      {
        DecisionHistoryRecord record = new DecisionHistoryRecord
        {
          RaidId = _raidId, StartedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(this.LastRuntime, DateTimeKind.Utc)),
          RecordedAtUtc = DateTimeOffset.UtcNow, ApplicationVersion = this.CurrentVersion?.ToString(3) ?? "",
          SourceRevision = BuildIdentity.SourceRevision, Exchange = app.Exchange,
          ConfigurationHash = ConfigurationPayload.Hash(JsonConvert.SerializeObject(new
          {
            Analyzer = this.PTMagicConfiguration.AnalyzerSettings,
            app.Exchange, app.MaxAnalysisAgeSeconds, app.StartupSellOnlyMode
          })),
          DesiredPayloadHash = _desiredPayloadHash, ConfirmedPayloadHash = _configurationDelivery.Confirmed.AppliedPayloadHash,
          PairsMetrics = String.IsNullOrEmpty(_desiredPayloadHash) ? null :
            _pairsRecorder?.Snapshot(app, _deliveryDestinationHash, _smsSuppressed, _incompleteDataReason,
              _configurationDelivery.Pending, _raidDelivery.Trace),
          AnalysisAsOfUtc = _raidAnalysisBuilt ? BinanceFuturesAnalyticsRuntime.CurrentRaidAsOfUtc : null,
          DecisionFresh = _decisionFresh, SelectionIndeterminate = _selectionIndeterminate,
          ProvisionalDecision = _provisionalDecision,
          ConfirmedIncompleteData = _configurationDelivery.Confirmed.IncompleteData,
          StartupSellOnlyModeActive = _startupGuardActive, StartupSellOnlyModePending = _startupGuardPending,
          StartupSellOnlyModeStatus = _startupGuardStatus, TestMode = app.TestMode,
          DesiredGlobalSetting = _desiredGlobalSettingName, ConfirmedGlobalSetting = _configurationDelivery.Confirmed.AppliedSettingName,
          DesiredSingleMarketSettings = _desiredSms, DeliveryStatus = _raidDelivery.Status,
          ErrorCategory = String.IsNullOrWhiteSpace(errorCategory) ? (_raidDelivery.Succeeded ? "" : _raidDelivery.Status) : errorCategory,
          DesiredHeldMarketDefense = _desiredHeldDefense,
          ConfirmedHeldMarketDefense = _configurationDelivery.Confirmed.HeldMarketDefenseLevel,
          MetricInputs = _decisionInputs.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Value).ToArray(),
          Universes = !_raidAnalysisBuilt ? Array.Empty<DecisionTrendUniverse>() :
            BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses.Values.Select(analysis => new DecisionTrendUniverse
            {
              Name = analysis.MarketTrendName, TrendMinutes = analysis.TrendMinutes, AsOfUtc = analysis.CalculatedAtUtc,
              FundingLookbackMinutes = analysis.FundingLookbackMinutes,
              ExpectedClosedCandleTimeUtc = analysis.ExpectedClosedCandleTimeUtc,
              GlobalSymbols = analysis.GlobalSymbols.ToArray(), AssetSymbols = analysis.AssetSymbols.ToArray()
            }).ToArray()
        };
        historyStage = "serializing or writing the raid record";
        _decisionHistoryWriter ??= new DecisionHistoryWriter(Path.Combine(
          Directory.GetCurrentDirectory(), Constants.PTMagicPathData, "DecisionHistory"));
        _decisionHistoryWriter.Append(record, app.HistoryRetentionDays);
        _historyWritten = true;
      }
      catch (Exception exception)
      {
        this.Log.DoLogWarn("Decision history could not be appended: " + exception.GetType().Name +
          " while " + historyStage + " (" + _decisionInputs.Count + " metric inputs). Configuration delivery status is unchanged.");
      }
    }

    private string SmsSummaryPath => Path.Combine(Directory.GetCurrentDirectory(), Constants.PTMagicPathData,
      this.PTMagicConfiguration.GeneralSettings.Application.TestMode
        ? "SingleMarketSettingSummary.TestMode.json" : "SingleMarketSettingSummary.json");

    private void SaveSingleMarketSettingsSummary()
    {
      JsonSerializerSettings smsSummaryJsonSettings = new JsonSerializerSettings();
      smsSummaryJsonSettings.NullValueHandling = NullValueHandling.Ignore;
      smsSummaryJsonSettings.DefaultValueHandling = DefaultValueHandling.Ignore;

      FileHelper.WriteTextToFile(Path.GetDirectoryName(SmsSummaryPath) + Path.DirectorySeparatorChar,
        Path.GetFileName(SmsSummaryPath), JsonConvert.SerializeObject(this.SingleMarketSettingSummaries, Formatting.None, smsSummaryJsonSettings));

      this.Log.DoLogInfo("Single Market Settings Summary saved.");
    }

    private void SaveRuntimeSummary(int elapsedSeconds)
    {
      this.Log.DoLogInfo("Building LastRuntimeSummary.json for your monitor...");

      this.LastRuntimeSummary.LastRuntimeSeconds = elapsedSeconds;

      // Load existing runtime summary and read ongoing data
      string dataDirectory = Path.Combine(Directory.GetCurrentDirectory(), Constants.PTMagicPathData);
      string summaryPath = Path.Combine(dataDirectory, RuntimeSummaryFile.FileName);
      if (File.Exists(summaryPath))
      {
        try
        {
          Summary summary = JsonConvert.DeserializeObject<Summary>(File.ReadAllText(summaryPath));
          if (summary != null)
          {

            // Last setting switch in case the app got restarted and has no history
            if (this.LastRuntimeSummary.LastGlobalSettingSwitch == Constants.confMinDate)
            {
              this.LastRuntimeSummary.LastGlobalSettingSwitch = summary.LastGlobalSettingSwitch;
            }

            // Market trend changes history for graph data
            foreach (string key in summary.MarketTrendChanges.Keys)
            {
              // Do not rehydrate obsolete legacy graph values for Metrics-only
              // trends whose legacy averages were deliberately not calculated.
              if (!this.AverageMarketTrendChanges.ContainsKey(key))
              {
                continue;
              }

              this.LastRuntimeSummary.MarketTrendChanges.Add(key, summary.MarketTrendChanges[key].FindAll(mtc => mtc.TrendDateTime >= DateTime.UtcNow.AddHours(-PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.StoreDataMaxHours)));
            }

            // Global setting summary to be kept
            this.LastRuntimeSummary.GlobalSettingSummary.AddRange(summary.GlobalSettingSummary.FindAll(gss => gss.SwitchDateTime >= DateTime.UtcNow.AddHours(-96)));

            this.Log.DoLogInfo("Summary: Loaded old LastRuntimeSummary.json to keep data.");
          }
        }
        catch (Exception ex)
        {
          this.Log.DoLogCritical("Summary: Error loading old summary (" + ex.Message + "). Creating new one.", ex);
        }
      }

      this.Log.DoLogInfo("Summary: Building global settings summary...");

      // Change setting summary
      GlobalSettingSummary lastSettingSummary = null;
      if (this.LastRuntimeSummary.LastGlobalSettingSwitch == this.LastRuntimeSummary.LastRuntime || this.LastRuntimeSummary.GlobalSettingSummary.Count == 0)
      {

        // Setting got switched this run, add a new setting summary
        GlobalSettingSummary gss = new GlobalSettingSummary();
        gss.SettingName = this.LastRuntimeSummary.CurrentGlobalSetting.SettingName;
        gss.SwitchDateTime = this.LastRuntimeSummary.LastRuntime.ToUniversalTime();
        gss.TriggerConnection = _selectedGlobalTriggerConnection;
        gss.SelectionBasis = _selectedGlobalSelectionBasis;
        gss.TriggerDetails = new List<GlobalSettingTriggerSummary>(_selectedGlobalTriggerDetails);
        gss.MarketMetricSnapshots = GlobalSettingMetricLogSnapshotBuilder.Capture(
          this.PTMagicConfiguration.AnalyzerSettings.MarketAnalyzer.MarketTrends,
          BinanceFuturesAnalyticsRuntime.CurrentTrendAnalyses,
          _selectedGlobalTriggerDetails);

        if (this.LastRuntimeSummary.GlobalSettingSummary.Count > 0)
        {
          lastSettingSummary = this.LastRuntimeSummary.GlobalSettingSummary.OrderByDescending(lss => lss.SwitchDateTime).First();
          lastSettingSummary.ActiveSeconds = (int)Math.Ceiling(DateTime.UtcNow.Subtract(lastSettingSummary.SwitchDateTime).TotalSeconds);
        }

        this.LastRuntimeSummary.GlobalSettingSummary.Add(gss);

        lastSettingSummary = this.LastRuntimeSummary.GlobalSettingSummary.OrderByDescending(lss => lss.SwitchDateTime).First();
      }
      else
      {

        // Setting did not get switched, update data
        if (this.LastRuntimeSummary.GlobalSettingSummary.Count > 0)
        {
          lastSettingSummary = this.LastRuntimeSummary.GlobalSettingSummary.OrderByDescending(lss => lss.SwitchDateTime).First();
          lastSettingSummary.ActiveSeconds = (int)Math.Ceiling(DateTime.UtcNow.Subtract(lastSettingSummary.SwitchDateTime).TotalSeconds);
        }
      }

      this.Log.DoLogInfo("Summary: Built global settings summary.");

      this.Log.DoLogInfo("Summary: Save market trend changes for summary.");
      // Save market trend changes for the summary
      foreach (string key in this.AverageMarketTrendChanges.Keys)
      {
        List<MarketTrendChange> mtChanges = new List<MarketTrendChange>();
        if (this.LastRuntimeSummary.MarketTrendChanges.ContainsKey(key))
        {
          mtChanges = this.LastRuntimeSummary.MarketTrendChanges[key];
        }

        MarketTrendChange newChange = new MarketTrendChange();
        newChange.MarketTrendName = key;
        newChange.TrendChange = this.AverageMarketTrendChanges[key];
        newChange.TrendDateTime = this.LastRuntimeSummary.LastRuntime;

        mtChanges.Add(newChange);
        if (lastSettingSummary != null)
        {
          if (!lastSettingSummary.MarketTrendChanges.ContainsKey(key))
          {
            GlobalSetting gs = this.PTMagicConfiguration.AnalyzerSettings.GlobalSettings.Find(g => g.SettingName.Equals(lastSettingSummary.SettingName));
            if (gs != null)
            {
              if (gs.SettingName.Equals("Default", StringComparison.InvariantCultureIgnoreCase) || gs.Triggers.Find(t => t.MarketTrendName.Equals(key)) != null)
              {
                lastSettingSummary.MarketTrendChanges.Add(key, newChange);
              }
            }
          }
        }

        this.LastRuntimeSummary.MarketTrendChanges[key] = mtChanges;
      }
      this.Log.DoLogInfo("Summary: Market trends saved.");

      this.Log.DoLogInfo("Summary: Getting current global properties...");

      // Get current global settings from PAIRS.PROPERTIES
      Dictionary<string, string> pairsProperties = SettingsHandler.GetPropertiesAsDictionary(this.PairsLines);
      Dictionary<string, string> dcaProperties = SettingsHandler.GetPropertiesAsDictionary(this.DCALines);

      string defaultBuyValueString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_buy_value", "DEFAULT_A_buy_value");
      double defaultBuyValue = SystemHelper.TextToDouble(defaultBuyValueString, 0, "en-US");

      string defaultTrailingBuyString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_trailing_buy", "DEFAULT_trailing_buy");
      double defaultTrailingBuy = SystemHelper.TextToDouble(defaultTrailingBuyString, 0, "en-US");

      string defaultSellValueString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_sell_value", "DEFAULT_A_sell_value");
      double defaultSellValue = SystemHelper.TextToDouble(defaultSellValueString, 0, "en-US");

      string defaultTrailingProfitString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_trailing_profit", "DEFAULT_trailing_profit");
      double defaultTrailingProfit = SystemHelper.TextToDouble(defaultTrailingProfitString, 0, "en-US");

      string defaultMaxTradingPairsString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_max_trading_pairs", "max_trading_pairs");
      double defaultMaxTradingPairs = SystemHelper.TextToDouble(defaultMaxTradingPairsString, 0, "en-US");

      string defaultMaxCostString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_max_cost", "DEFAULT_initial_cost");
      double defaultMaxCost = SystemHelper.TextToDouble(defaultMaxCostString, 0, "en-US");

      string defaultMaxCostPercentageString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_max_cost_percentage", "DEFAULT_initial_cost_percentage");
      double defaultMaxCostPercentage = SystemHelper.TextToDouble(defaultMaxCostPercentageString, 0, "en-US");

      string defaultMinBuyVolumeString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_min_buy_volume", "DEFAULT_min_buy_volume");
      double defaultMinBuyVolume = SystemHelper.TextToDouble(defaultMinBuyVolumeString, 0, "en-US");

      string defaultDCALevelString = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "max_buy_times", "DEFAULT_DCA_max_buy_times");
      double defaultDCALevel = SystemHelper.TextToDouble(defaultDCALevelString, 0, "en-US");

      string defaultBuyStrategy = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_buy_strategy", "DEFAULT_A_buy_strategy");

      string defaultSellStrategy = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_sell_strategy", "DEFAULT_A_sell_strategy");

      string defaultDCAEnabledString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_DCA_enabled", "DEFAULT_DCA_enabled");
      bool defaultDCAEnabled = (defaultDCAEnabledString.Equals("false", StringComparison.InvariantCultureIgnoreCase)) ? false : true;

      string defaultSOMActiveString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "ALL_sell_only_mode", "DEFAULT_sell_only_mode_enabled");
      bool defaultSOMActive = (defaultSOMActiveString.Equals("false", StringComparison.InvariantCultureIgnoreCase)) ? false : true;
      this.LastRuntimeSummary.IsSOMActive = defaultSOMActive;

      string dcaBuyStrategyString = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "buy_strategy", "DEFAULT_DCA_A_buy_strategy");
      this.LastRuntimeSummary.DCABuyStrategy = dcaBuyStrategyString;

      this.LastRuntimeSummary.BuyValue = defaultBuyValue;
      this.LastRuntimeSummary.TrailingBuy = defaultTrailingBuy;
      this.LastRuntimeSummary.SellValue = defaultSellValue;
      this.LastRuntimeSummary.TrailingProfit = defaultTrailingProfit;
      this.LastRuntimeSummary.MaxTradingPairs = defaultMaxTradingPairs;
      this.LastRuntimeSummary.MaxCost = defaultMaxCost;
      this.LastRuntimeSummary.MaxCostPercentage = defaultMaxCostPercentage;
      this.LastRuntimeSummary.MinBuyVolume = defaultMinBuyVolume;
      this.LastRuntimeSummary.BuyStrategy = defaultBuyStrategy;
      this.LastRuntimeSummary.SellStrategy = defaultSellStrategy;
      this.LastRuntimeSummary.DCALevels = defaultDCALevel;

      double maxDCALevel = this.LastRuntimeSummary.DCALevels;
      if (maxDCALevel == 0) maxDCALevel = 1000;

      string dcaDefaultTriggerString = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "buy_trigger", "DEFAULT_DCA_buy_trigger");
      double dcaDefaultTrigger = SystemHelper.TextToDouble(dcaDefaultTriggerString, 0, "en-US");

      this.LastRuntimeSummary.DCATrigger = dcaDefaultTrigger;


      // Get PROFITPERCENTAGE strategy label
      string ProfitPercentageLabel = "";
      for (char c = 'A'; c <= 'Z'; c++)
      {

        string buyStrategyName = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_" + c + "_buy_strategy", "");
        if (buyStrategyName.Contains("PROFITPERCENTAGE"))
        {

          ProfitPercentageLabel = "" + c;
        }
      }

      // Get configured DCA triggers
      for (int dca = 1; dca <= maxDCALevel; dca++)
      {
        string dcaTriggerString = SettingsHandler.GetCurrentPropertyValue(dcaProperties, ProfitPercentageLabel + "buy_value_" + dca.ToString(), "DEFAULT_DCA_" + ProfitPercentageLabel + "_buy_value_" + dca.ToString());
        if (!String.IsNullOrEmpty(dcaTriggerString))
        {
          double dcaTrigger = SystemHelper.TextToDouble(dcaTriggerString, 0, "en-US");

          this.LastRuntimeSummary.DCATriggers.Add(dca, dcaTrigger);
        }
        else
        {
          if (this.LastRuntimeSummary.DCALevels == 0) this.LastRuntimeSummary.DCALevels = dca - 1;
          break;
        }
      }

      // Get configured DCA percentages
      string dcaDefaultPercentageString = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_buy_percentage", "");
      double dcaDefaultPercentage = SystemHelper.TextToDouble(dcaDefaultPercentageString, 0, "en-US");

      this.LastRuntimeSummary.DCAPercentage = dcaDefaultPercentage;

      for (int dca = 1; dca <= maxDCALevel; dca++)
      {
        string dcaPercentageString = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_buy_percentage_" + dca.ToString(), "");
        if (!String.IsNullOrEmpty(dcaPercentageString))
        {
          double dcaPercentage = SystemHelper.TextToDouble(dcaPercentageString, 0, "en-US");

          this.LastRuntimeSummary.DCAPercentages.Add(dca, dcaPercentage);
        }
        else
        {
          if (this.LastRuntimeSummary.DCALevels == 0) this.LastRuntimeSummary.DCALevels = dca - 1;
          break;
        }
      }

      // Get configured Buy Strategies
      for (char c = 'A'; c <= 'Z'; c++)
      {
        string buyStrategyName = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "DEFAULT_" + c + "_buy_strategy", "");
        if (!String.IsNullOrEmpty(buyStrategyName))
        {
          StrategySummary buyStrategy = new StrategySummary();
          buyStrategy.Name = buyStrategyName;
          buyStrategy.Value = SystemHelper.TextToDouble(SettingsHandler.GetCurrentPropertyValue(pairsProperties, "DEFAULT_" + c + "_buy_value", ""), 0, "en-US");

          this.LastRuntimeSummary.BuyStrategies.Add(buyStrategy);
        }
        else
        {
          break;
        }
      }

      // Get configured Sell Strategies
      for (char c = 'A'; c <= 'Z'; c++)
      {
        string sellStrategyName = SettingsHandler.GetCurrentPropertyValue(pairsProperties, "DEFAULT_" + c + "_sell_strategy", "");
        if (!String.IsNullOrEmpty(sellStrategyName))
        {
          StrategySummary sellStrategy = new StrategySummary();
          sellStrategy.Name = sellStrategyName;
          sellStrategy.Value = SystemHelper.TextToDouble(SettingsHandler.GetCurrentPropertyValue(pairsProperties, "DEFAULT_" + c + "_sell_value", ""), 0, "en-US");

          this.LastRuntimeSummary.SellStrategies.Add(sellStrategy);
        }
        else
        {
          break;
        }
      }

      // Get configured DCA Buy Strategies
      for (char c = 'A'; c <= 'Z'; c++)
      {
        string buyStrategyName = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_" + c + "_buy_strategy", "");
        if (!String.IsNullOrEmpty(buyStrategyName))
        {
          StrategySummary buyStrategy = new StrategySummary();
          buyStrategy.Name = buyStrategyName;
          buyStrategy.Value = SystemHelper.TextToDouble(SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_" + c + "_buy_value", ""), 0, "en-US");

          this.LastRuntimeSummary.DCABuyStrategies.Add(buyStrategy);
        }
        else
        {
          break;
        }
      }

      // Get configured DCA Sell Strategies
      for (char c = 'A'; c <= 'Z'; c++)
      {
        string sellStrategyName = SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_" + c + "_sell_strategy", "");
        if (!String.IsNullOrEmpty(sellStrategyName))
        {
          StrategySummary sellStrategy = new StrategySummary();
          sellStrategy.Name = sellStrategyName;
          sellStrategy.Value = SystemHelper.TextToDouble(SettingsHandler.GetCurrentPropertyValue(dcaProperties, "DEFAULT_DCA_" + c + "_sell_value", ""), 0, "en-US");

          this.LastRuntimeSummary.DCASellStrategies.Add(sellStrategy);
        }
        else
        {
          break;
        }
      }

      // Get current main currency price
      Dictionary<string, Market> recentMarkets = BaseAnalyzer.GetMarketDataFromFile(this.PTMagicConfiguration, this.Log, "Exchange", DateTime.UtcNow, "Recent");
      if (recentMarkets.Keys.Count > 0)
      {
        this.LastRuntimeSummary.MainMarketPrice = recentMarkets.First().Value.MainCurrencyPriceUSD;

        if (!this.LastRuntimeSummary.MainFiatCurrency.Equals("USD", StringComparison.InvariantCultureIgnoreCase))
        {
          this.LastRuntimeSummary.MainMarketPrice = this.LastRuntimeSummary.MainMarketPrice * this.LastRuntimeSummary.MainFiatCurrencyExchangeRate;
        }
      }

      this.Log.DoLogInfo("Summary: Current global properties saved.");

      // Get current single market settings from PAIRS.PROPERTIES for each configured market
      this.Log.DoLogInfo("Summary: Getting current single market properties...");

      foreach (string marketPair in this.MarketList)
      {
        MarketPairSummary mpSummary = new MarketPairSummary();
        mpSummary.CurrentBuyValue = defaultBuyValue;
        mpSummary.CurrentTrailingBuy = defaultTrailingBuy;
        mpSummary.CurrentSellValue = defaultSellValue;
        mpSummary.CurrentTrailingProfit = defaultTrailingProfit;
        mpSummary.IsDCAEnabled = defaultDCAEnabled;
        mpSummary.IsSOMActive = defaultSOMActive;
        mpSummary.ActiveSingleSettings = new List<SingleMarketSetting>();

        if (this.MarketList.Contains(marketPair))
        {

          // Pair is allowed for trading, check for individual values
          mpSummary.IsTradingEnabled = true;

          if (this.TriggeredSingleMarketSettings.Count > 0)
          {
            if (this.TriggeredSingleMarketSettings.ContainsKey(marketPair))
            {
              mpSummary.ActiveSingleSettings = this.TriggeredSingleMarketSettings[marketPair];
            }
          }

          string marketPairSimple = marketPair.Replace(this.LastRuntimeSummary.MainMarket, "").Replace("_", "").Replace("-", "");

          // Get configured Buy Strategies
          for (char c = 'A'; c <= 'Z'; c++)
          {
            string buyStrategyName = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPairSimple + "_" + c + "_buy_strategy", "");
            if (!String.IsNullOrEmpty(buyStrategyName))
            {
              StrategySummary buyStrategy = new StrategySummary();
              buyStrategy.Name = buyStrategyName;
              buyStrategy.Value = SystemHelper.TextToDouble(SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_" + c + "_buy_value", ""), 0, "en-US");

              mpSummary.BuyStrategies.Add(buyStrategy);
            }
            else
            {
              break;
            }
          }
          if (mpSummary.BuyStrategies.Count == 0) mpSummary.BuyStrategies = this.LastRuntimeSummary.BuyStrategies;

          // Get configured Sell Strategies
          for (char c = 'A'; c <= 'Z'; c++)
          {
            string sellStrategyName = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPairSimple + "_" + c + "_sell_strategy", "");
            if (!String.IsNullOrEmpty(sellStrategyName))
            {
              StrategySummary sellStrategy = new StrategySummary();
              sellStrategy.Name = sellStrategyName;
              sellStrategy.Value = SystemHelper.TextToDouble(SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPairSimple + "_" + c + "_sell_value", ""), 0, "en-US");

              mpSummary.SellStrategies.Add(sellStrategy);
            }
            else
            {
              break;
            }
          }
          if (mpSummary.SellStrategies.Count == 0) mpSummary.SellStrategies = this.LastRuntimeSummary.SellStrategies;

          string pairBuyValueString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPairSimple + "_buy_value", marketPairSimple + "_A_buy_value");
          double pairBuyValue = SystemHelper.TextToDouble(pairBuyValueString, 100, "en-US");
          if (pairBuyValue < 100) mpSummary.CurrentBuyValue = pairBuyValue;

          string pairTrailingBuyString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_trailing_buy", marketPairSimple + "_trailing_buy");
          double pairTrailingBuy = SystemHelper.TextToDouble(pairTrailingBuyString, -1, "en-US");
          if (pairTrailingBuy > -1) mpSummary.CurrentTrailingBuy = pairTrailingBuy;

          string pairSellValueString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_sell_value", marketPairSimple + "_A_sell_value");
          double pairSellValue = SystemHelper.TextToDouble(pairSellValueString, 0, "en-US");
          if (pairSellValue > -1) mpSummary.CurrentSellValue = pairSellValue;

          string pairTrailingProfitString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_trailing_profit", marketPairSimple + "_trailing_profit");
          double pairTrailingProfit = SystemHelper.TextToDouble(pairTrailingProfitString, 0, "en-US");
          if (pairTrailingProfit > -1) mpSummary.CurrentTrailingProfit = pairTrailingProfit;

          string pairTradingEnabledString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_trading_enabled", marketPairSimple + "_trading_enabled");
          mpSummary.IsTradingEnabled = (pairTradingEnabledString.Equals("false", StringComparison.InvariantCultureIgnoreCase)) ? false : true;

          string pairDCAEnabledString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_DCA_enabled", marketPairSimple + "_DCA_enabled");
          mpSummary.IsDCAEnabled = (pairDCAEnabledString.Equals("false", StringComparison.InvariantCultureIgnoreCase)) ? false : defaultDCAEnabled;

          string pairSOMActiveString = SettingsHandler.GetCurrentPropertyValue(pairsProperties, marketPair + "_sell_only_mode", marketPairSimple + "_sell_only_mode_enabled");
          mpSummary.IsSOMActive = (pairSOMActiveString.Equals("true", StringComparison.InvariantCultureIgnoreCase)) ? true : false;
        }

        // Get market trend values for each market pair
        foreach (string marketTrendName in this.SingleMarketTrendChanges.Keys)
        {
          if (this.SingleMarketTrendChanges.ContainsKey(marketTrendName))
          {
            MarketTrendChange mtc = this.SingleMarketTrendChanges[marketTrendName].Find(m => m.Market == marketPair);
            if (mtc != null)
            {
              double marketTrendChange = mtc.TrendChange;
              mpSummary.MarketTrendChanges.Add(marketTrendName, marketTrendChange);

              mpSummary.LatestPrice = mtc.LastPrice;
              mpSummary.Latest24hVolume = mtc.Volume24h;
            }
          }
        }

        if (this._recentMarketSnapshots.TryGetValue(marketPair, out Market recentMarket))
        {
          mpSummary.LatestPrice = recentMarket.Price;
          mpSummary.Latest24hVolume = recentMarket.Volume24h;
        }
        this.LastRuntimeSummary.MarketSummary.TryAdd(marketPair, mpSummary);
      }

      this.Log.DoLogInfo("Summary: Current single market properties saved.");

      string serializedJson = JsonConvert.SerializeObject(this.LastRuntimeSummary);

      // Save the summary JSON file
      try
      {
        RuntimeSummaryFile.Publish(dataDirectory, serializedJson);

        this.Log.DoLogInfo("Summary: LastRuntimeSummary.json saved.");
      }
      catch (Exception ex)
      {
        this.Log.DoLogCritical("Exception while writing LastRuntimeSummary.json", ex);

        try
        {
          this.Log.DoLogInfo("Summary: Retrying one more time to save LastRuntimeSummary.json.");
          RuntimeSummaryFile.Publish(dataDirectory, serializedJson);

          this.Log.DoLogInfo("Summary: LastRuntimeSummary.json saved.");
        }
        catch (Exception ex2)
        {
          this.Log.DoLogCritical("Nope, another Exception while writing LastRuntimeSummary.json", ex2);
        }
      }
    }

    private void Cleanup()
    {
      // Clear down memory
      this.GlobalSettingWritten = false;
      this.SingleMarketSettingChanged = false;
      this.EnforceSettingsReapply = false;
      _raidTemplate = null;

      this.PairsLines = null;
      this.DCALines = null;
      this.IndicatorsLines = null;

      this.SingleMarketTrendChanges = new Dictionary<string, List<MarketTrendChange>>();
      this.GlobalMarketTrendChanges = new Dictionary<string, List<MarketTrendChange>>();
      this.AverageMarketTrendChanges = new Dictionary<string, double>();
      this._recentMarketSnapshots = new Dictionary<string, Market>(StringComparer.OrdinalIgnoreCase);
      this.SingleMarketSettingsCount = new Dictionary<string, int>();
      this.TriggeredSingleMarketSettings = new Dictionary<string, List<SingleMarketSetting>>();
      this.ExchangeMarketList = null;
      this.MarketList = new List<string>();
      this.LastRuntimeSummary = null;

      // Cleanup log files
      string logsPath = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + Constants.PTMagicPathLogs + Path.DirectorySeparatorChar;
      if (Directory.Exists(logsPath))
      {
        FileHelper.CleanupFiles(logsPath, 24 * 3);
        this.Log.DoLogInfo("Cleaned up logfiles.");
      }
    }
    #endregion
  }
}
