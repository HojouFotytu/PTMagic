using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Core.Main;
using Core.Helper;
using Core.ProfitTrailer;
using Core.Main.DataObjects.PTMagicData;


namespace Monitor.Pages
{
  public class SettingsGeneralModel : _Internal.BasePageModelSecure
  {
    public string ValidationMessage = "";

    private string GetTimezoneOffsetString(TimeZoneInfo tzi)
    {
      string result = "";

      result += (tzi.BaseUtcOffset >= TimeSpan.Zero) ? "+" : "-";
      result += Math.Abs(tzi.BaseUtcOffset.Hours).ToString().Trim();
      result += ":";
      result += Math.Abs(tzi.BaseUtcOffset.Minutes).ToString("00").Trim();

      return result;
    }

    public void OnGet()
    {
      base.Init();

      string notification = GetStringParameter("n", "");
      if (notification.Equals("BackupRestored"))
      {
        NotifyHeadline = "Backup restored!";
        NotifyMessage = "Your backup of settings.general.json was successfully restored.";
        NotifyType = "success";
      }
    }

    public void OnPost()
    {
      base.Init();

      if (!IsLoggedIn(HttpContext)) return;

      Application application = PTMagicConfiguration.GeneralSettings.Application;
      string key = Request.Form["Application_ProfitTrailerAPIKey"].ToString().Trim();
      string token = Request.Form["Application_ProfitTrailerServerAPIToken"].ToString().Trim();
      bool removeKey = Request.Form["Application_RemoveProfitTrailerAPIKey"].Equals("on");
      string url = Request.Form["Application_ProfitTrailerMonitorURL"].ToString().Trim();

      if (key.Length > 0 && !SettingsAPI.IsValidAPIKey(key))
      {
        ValidationMessage = "Settings unchanged. Enter the Configuration key without spaces or the Bearer prefix.";
        return;
      }
      if (removeKey && (key.Length != 0 || String.IsNullOrWhiteSpace(application.ProfitTrailerLicense)))
      {
        ValidationMessage = "Settings unchanged. To remove the key, leave its field empty and configure a legacy license first.";
        return;
      }

      // Do not transfer a saved credential to a different bot through a URL-only edit.
      bool hasSettingsCredential = !String.IsNullOrWhiteSpace(application.ProfitTrailerAPIKey)
        || !String.IsNullOrWhiteSpace(application.ProfitTrailerLicense);
      bool keepingToken = token.Length == 0 && !String.IsNullOrWhiteSpace(application.ProfitTrailerServerAPIToken);
      if (url.TrimEnd('/') != application.ProfitTrailerMonitorURL.TrimEnd('/')
        && ((key.Length == 0 && hasSettingsCredential) || keepingToken))
      {
        ValidationMessage = "Settings unchanged. For a new bot, supply its credentials or edit the URL and credentials together in settings.general.json.";
        return;
      }
      if (removeKey) application.ProfitTrailerAPIKey = "";
      else if (key.Length != 0) application.ProfitTrailerAPIKey = key;
      if (token.Length != 0) application.ProfitTrailerServerAPIToken = token;

      // Read the new settings
      PTMagicConfiguration.GeneralSettings.Application.IsEnabled = HttpContext.Request.Form["Application_IsEnabled"].Equals("on");
      PTMagicConfiguration.GeneralSettings.Application.TestMode = HttpContext.Request.Form["Application_TestMode"].Equals("on");
      PTMagicConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName = HttpContext.Request.Form["Application_ProfitTrailerDefaultSettingName"];
      PTMagicConfiguration.GeneralSettings.Application.Exchange = HttpContext.Request.Form["Application_Exchange"];
      application.ProfitTrailerMonitorURL = url;
      PTMagicConfiguration.GeneralSettings.Application.FloodProtectionMinutes = SystemHelper.TextToInteger(HttpContext.Request.Form["Application_FloodProtectionMinutes"], PTMagicConfiguration.GeneralSettings.Application.FloodProtectionMinutes);
      PTMagicConfiguration.GeneralSettings.Application.InstanceName = HttpContext.Request.Form["Application_InstanceName"];
      PTMagicConfiguration.GeneralSettings.Application.CoinMarketCapAPIKey = HttpContext.Request.Form["Application_CoinMarketCapAPIKey"];
      PTMagicConfiguration.GeneralSettings.Monitor.IsPasswordProtected = HttpContext.Request.Form["Monitor_IsPasswordProtected"].Equals("on");
      PTMagicConfiguration.GeneralSettings.Monitor.OpenBrowserOnStart = HttpContext.Request.Form["Monitor_OpenBrowserOnStart"].Equals("on");
      PTMagicConfiguration.GeneralSettings.Monitor.AnalyzerChart = HttpContext.Request.Form["Monitor_AnalyzerChart"];
      PTMagicConfiguration.GeneralSettings.Monitor.Port = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_Port"], PTMagicConfiguration.GeneralSettings.Monitor.Port);
      PTMagicConfiguration.GeneralSettings.Monitor.LiveTCVTimeframeMinutes = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_LiveTCVTimeframeMinutes"], PTMagicConfiguration.GeneralSettings.Monitor.LiveTCVTimeframeMinutes);
      PTMagicConfiguration.GeneralSettings.Monitor.GraphIntervalMinutes = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_GraphIntervalMinutes"], PTMagicConfiguration.GeneralSettings.Monitor.GraphIntervalMinutes);
      PTMagicConfiguration.GeneralSettings.Monitor.GraphMaxTimeframeHours = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_GraphMaxTimeframeHours"], PTMagicConfiguration.GeneralSettings.Monitor.GraphMaxTimeframeHours);
      PTMagicConfiguration.GeneralSettings.Monitor.ProfitsMaxTimeframeDays = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_ProfitsMaxTimeframeDays"], PTMagicConfiguration.GeneralSettings.Monitor.ProfitsMaxTimeframeDays);
      PTMagicConfiguration.GeneralSettings.Monitor.DashboardChartsRefreshSeconds = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_RefreshSeconds"], PTMagicConfiguration.GeneralSettings.Monitor.DashboardChartsRefreshSeconds);
      PTMagicConfiguration.GeneralSettings.Monitor.BagAnalyzerRefreshSeconds = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_BagAnalyzerRefreshSeconds"], PTMagicConfiguration.GeneralSettings.Monitor.BagAnalyzerRefreshSeconds);
      PTMagicConfiguration.GeneralSettings.Monitor.BuyAnalyzerRefreshSeconds = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_BuyAnalyzerRefreshSeconds"], PTMagicConfiguration.GeneralSettings.Monitor.BuyAnalyzerRefreshSeconds);
      PTMagicConfiguration.GeneralSettings.Monitor.LinkPlatform = HttpContext.Request.Form["Monitor_LinkPlatform"];
      PTMagicConfiguration.GeneralSettings.Monitor.TVCustomLayout = HttpContext.Request.Form["Monitor_TVCustomLayout"];
      PTMagicConfiguration.GeneralSettings.Monitor.MaxTopMarkets = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_MaxTopMarkets"], PTMagicConfiguration.GeneralSettings.Monitor.MaxTopMarkets);
      PTMagicConfiguration.GeneralSettings.Monitor.MaxDailySummaries = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_MaxDailySummaries"], PTMagicConfiguration.GeneralSettings.Monitor.MaxDailySummaries);
      PTMagicConfiguration.GeneralSettings.Monitor.MaxMonthlySummaries = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_MaxMonthlySummaries"], PTMagicConfiguration.GeneralSettings.Monitor.MaxMonthlySummaries);
      PTMagicConfiguration.GeneralSettings.Monitor.MaxDashboardBuyEntries = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_MaxDashboardBuyEntries"], PTMagicConfiguration.GeneralSettings.Monitor.MaxDashboardBuyEntries);
      PTMagicConfiguration.GeneralSettings.Monitor.MaxDashboardBagEntries = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_MaxDashboardBagEntries"], PTMagicConfiguration.GeneralSettings.Monitor.MaxDashboardBagEntries);
      PTMagicConfiguration.GeneralSettings.Monitor.MaxDCAPairs = SystemHelper.TextToInteger(HttpContext.Request.Form["Monitor_MaxDCAPairs"], PTMagicConfiguration.GeneralSettings.Monitor.MaxDCAPairs);
      PTMagicConfiguration.GeneralSettings.Monitor.DefaultDCAMode = HttpContext.Request.Form["Monitor_DefaultDCAMode"];

      PTMagicConfiguration.GeneralSettings.Backup.IsEnabled = HttpContext.Request.Form["Backup_IsEnabled"].Equals("on");
      PTMagicConfiguration.GeneralSettings.Backup.MaxHours = SystemHelper.TextToInteger(HttpContext.Request.Form["Backup_MaxHours"], PTMagicConfiguration.GeneralSettings.Backup.MaxHours);

      PTMagicConfiguration.GeneralSettings.Telegram.IsEnabled = HttpContext.Request.Form["Telegram_IsEnabled"].Equals("on");
      PTMagicConfiguration.GeneralSettings.Telegram.BotToken = HttpContext.Request.Form["Telegram_BotToken"].ToString().Trim();
      PTMagicConfiguration.GeneralSettings.Telegram.ChatId = SystemHelper.TextToInteger64(HttpContext.Request.Form["Telegram_ChatId"], PTMagicConfiguration.GeneralSettings.Telegram.ChatId);
      PTMagicConfiguration.GeneralSettings.Telegram.SilentMode = HttpContext.Request.Form["Telegram_SilentMode"].Equals("on");

      // Save and reload the settings
      PTMagicConfiguration.WriteGeneralSettings();
      PTMagicConfiguration.RefreshSettings();

      // Notify
      NotifyHeadline = "Settings saved!";
      NotifyMessage = "Settings saved successfully to settings.general.json.";
      NotifyType = "success";
    }
  }
}
