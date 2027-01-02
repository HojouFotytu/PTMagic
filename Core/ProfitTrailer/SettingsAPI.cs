using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Core.Main;
using Core.Helper;

namespace Core.ProfitTrailer
{
  public static class SettingsAPI
  {
    private static readonly TimeSpan[] ServiceUnavailableRetryDelays =
      { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) };
    private static readonly TimeSpan ServiceUnavailableWaitBudget = TimeSpan.FromSeconds(17);

    // Save config back to Profit Trailer
    public static ConfigurationDeliveryResult SendPropertyLinesToAPI(List<string> pairsLines, List<string> dcaLines, List<string> indicatorsLines, PTMagicConfiguration systemConfiguration, LogHelper log, Func<HttpClient> clientFactory = null, Func<bool> canSend = null, Action<TimeSpan> waitBefore503Retry = null)
    {
      int retryCount = 0;
      int maxRetries = ServiceUnavailableRetryDelays.Length;
      bool transferCompleted = false;
      bool transferCanceled = false;
      bool allTransfersCompleted = true;

      // get PT license list
      string licenses = systemConfiguration.GeneralSettings.Application.ProfitTrailerLicense;
      if (systemConfiguration.GeneralSettings.Application.ProfitTrailerLicenseXtra != "")
      {
        licenses = licenses + ", " + systemConfiguration.GeneralSettings.Application.ProfitTrailerLicenseXtra;
      }
      List<string> licenseList = SystemHelper.ConvertTokenStringToList(licenses, ",");
      int licenseCount = licenseList.Count;

      // get URL list
      string urls = systemConfiguration.GeneralSettings.Application.ProfitTrailerMonitorURL;
      if (systemConfiguration.GeneralSettings.Application.ProfitTrailerMonitorURLXtra != "")
      {
        urls = urls + ", " + systemConfiguration.GeneralSettings.Application.ProfitTrailerMonitorURLXtra;
      }
      List<string> urlList = SystemHelper.ConvertTokenStringToList(urls, ",");
      int urlCount = urlList.Count;

      // Keep the outcome of each POST, even when a later target or retry fails.
      // The cap limits history only, never the number of targets or requests.
      var attempts = new List<DeliveryAttempt>();
      bool truncated = false;
      void Record(int target, int attempt, string status, HttpStatusCode? code = null)
      {
        if (attempts.Count >= DeliveryTrace.MaxAttempts) { truncated = true; return; }
        attempts.Add(new DeliveryAttempt(target, attempt, status, (int?)code, DateTimeOffset.UtcNow));
      }
      DeliveryTrace Trace(bool applied = false) => new DeliveryTrace(urlCount, attempts.ToArray(), truncated,
        applied ? DateTimeOffset.UtcNow : null);
      DeliveryTrace SkipRemaining(int first, string status)
      {
        for (int target = first; target <= urlCount && !truncated; target++)
          Record(target, 0, status);
        return Trace();
      }

      log.DoLogInfo("Found " + licenseCount + " licenses and " + urlCount + " URLs");
      if (licenseCount == 0 || urlCount != licenseCount
        || licenseList.Any(String.IsNullOrWhiteSpace) || urlList.Any(String.IsNullOrWhiteSpace))
      {
        log.DoLogWarn("ERROR - urlCount must match licenseCount");
        return ConfigurationDeliveryResult.Failed("Configuration target and license counts must match and be nonzero.",
          SkipRemaining(1, "InvalidTargets"));
      }
      for (int i = 0; i < licenseCount; i++)
      {
        transferCompleted = false;
        transferCanceled = false;
        retryCount = 0;
        TimeSpan waitedFor503 = TimeSpan.Zero;
        while (!transferCompleted && !transferCanceled)
        {
          // Recheck before every target and retry: a slow earlier request must
          // not authorize a new transfer from an expired analysis.
          if (canSend != null && !canSend())
          {
            log.DoLogWarn("Configuration delivery stopped because the analysis is no longer fresh; a fresh raid will retry.");
            return ConfigurationDeliveryResult.Failed("Analysis expired during configuration delivery.",
              SkipRemaining(i + 1, "Expired"));
          }
          TimeSpan? serverRetryAfter = null;
          int attempt = 0;
          try
          {
            using (HttpClientHandler handler = new HttpClientHandler())
            {
              handler.UseProxy = false;
              handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;

              using (HttpClient httpClient = clientFactory != null ? clientFactory() : new HttpClient(handler))
              {
                httpClient.Timeout = TimeSpan.FromSeconds(30);

                // PT is using ordinary POST data, not JSON
                string query = "configName=" + WebUtility.UrlEncode(systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName);
                query = query + "&license=" + WebUtility.UrlEncode(licenseList[i]);
                string pairsPropertiesString = SystemHelper.ConvertListToTokenString(pairsLines, Environment.NewLine, false);
                string dcaPropertiesString = SystemHelper.ConvertListToTokenString(dcaLines, Environment.NewLine, false);
                string indicatorsPropertiesString = SystemHelper.ConvertListToTokenString(indicatorsLines, Environment.NewLine, false);
                query += "&pairsData=" + WebUtility.UrlEncode(pairsPropertiesString) + "&dcaData=" + WebUtility.UrlEncode(dcaPropertiesString) + "&indicatorsData=" + WebUtility.UrlEncode(indicatorsPropertiesString);

                byte[] formData = Encoding.UTF8.GetBytes(query);
                using (ByteArrayContent content = new ByteArrayContent(formData))
                {
                  content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

                  log.DoLogDebug("Built POST request for Properties");
                  int adjustedCount = i + 1;
                  log.DoLogInfo("Sending Properties to PT target " + adjustedCount + "/" + licenseCount);

                  string endpoint = urlList[i].TrimEnd('/') + "/settingsapi/settings/saveAll";
                  attempt = retryCount + 1;
                  using (HttpResponseMessage response = httpClient.PostAsync(endpoint, content).GetAwaiter().GetResult())
                  {
                    if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                      serverRetryAfter = RetryAfterDelay(response);
                    if (response.StatusCode == HttpStatusCode.NotModified)
                    {
                      Record(i + 1, attempt, "NotModified", response.StatusCode);
                      log.DoLogInfo("Properties already up to date in ProfitTrailer.");
                    }
                    else
                    {
                      response.EnsureSuccessStatusCode();
                      Record(i + 1, attempt, "Acknowledged", response.StatusCode);
                      log.DoLogInfo("Properties sent!");
                    }
                    log.DoLogDebug("Properties response object closed.");
                  }
                }
              }
            }

            transferCompleted = true;
          }
          catch (HttpRequestException ex)
          {
            Record(i + 1, attempt, ex.StatusCode.HasValue ? "HttpError" : "TransportError", ex.StatusCode);
            // Manual error handling as PT doesn't seem to provide a proper error response...
            if (ex.StatusCode == HttpStatusCode.Unauthorized || ex.Message.IndexOf("401") > -1)
            {
              log.DoLogError("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': Unauthorized! The specified Profit Trailer license key '" + systemConfiguration.GetProfitTrailerLicenseKeyMasked() + "' is invalid!");
              transferCanceled = true;
            }
            else if (ex.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
              if (retryCount >= maxRetries)
              {
                transferCanceled = true;
                log.DoLogError("Saving Properties failed for setting '" +
                  systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName +
                  "': HTTP 503 after " + (retryCount + 1) +
                  " attempts. Configuration remains pending until a fresh raid.");
              }
              else
              {
                TimeSpan delay = ServiceUnavailableRetryDelays[retryCount];
                if (serverRetryAfter.HasValue && serverRetryAfter.Value > delay)
                  delay = serverRetryAfter.Value;
                if (delay > ServiceUnavailableWaitBudget - waitedFor503)
                {
                  transferCanceled = true;
                  log.DoLogWarn("Saving Properties for setting '" +
                    systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName +
                    "' returned HTTP 503; Retry-After exceeds the bounded retry wait budget. " +
                    "Configuration remains pending until a fresh raid.");
                }
                else
                {
                  retryCount++;
                  waitedFor503 += delay;
                  log.DoLogWarn("Saving Properties for setting '" +
                    systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName +
                    "' returned HTTP 503; retry " + retryCount + "/" + maxRetries +
                    " after " + delay.TotalSeconds + " seconds.");
                  if (waitBefore503Retry != null) waitBefore503Retry(delay);
                  else Thread.Sleep(delay);
                  // The existing freshness gate runs before every new POST.
                }
              }
            }
            else
            {
              log.DoLogCritical("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': " + ex.Message, ex);
              transferCanceled = true;
            }
          }
          catch (TaskCanceledException ex)
          {
            Record(i + 1, attempt, "Timeout");
            retryCount++;
            if (retryCount <= maxRetries)
            {
              log.DoLogError("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': Timeout (" + ex.Message + ")! Starting retry number " + retryCount + "/" + maxRetries.ToString() + "!");
            }
            else
            {
              transferCanceled = true;
              log.DoLogError("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': Timeout (" + ex.Message + ")! Canceling transfer after " + maxRetries.ToString() + " failed retries.");
            }
          }
          catch (TimeoutException ex)
          {
            Record(i + 1, attempt, "Timeout");
            retryCount++;
            if (retryCount <= maxRetries)
            {
              log.DoLogError("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': Timeout (" + ex.Message + ")! Starting retry number " + retryCount + "/" + maxRetries.ToString() + "!");
            }
            else
            {
              transferCanceled = true;
              log.DoLogError("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': Timeout (" + ex.Message + ")! Canceling transfer after " + maxRetries.ToString() + " failed retries.");
            }
          }
          catch (Exception ex)
          {
            Record(i + 1, attempt, attempt == 0 ? "SetupError" : "TransportError");
            log.DoLogCritical("Saving Properties failed for setting '" + systemConfiguration.GeneralSettings.Application.ProfitTrailerDefaultSettingName + "': " + ex.Message, ex);
            transferCanceled = true;
          }
        }
        allTransfersCompleted &= transferCompleted;
      }
      return allTransfersCompleted ? ConfigurationDeliveryResult.Applied(Trace(applied: true))
        : ConfigurationDeliveryResult.Failed("One or more ProfitTrailer targets did not acknowledge the complete configuration.", Trace());
    }

    private static TimeSpan? RetryAfterDelay(HttpResponseMessage response)
    {
      var header = response.Headers.RetryAfter;
      if (header == null) return null;
      TimeSpan delay = header.Delta ??
        (header.Date.HasValue ? header.Date.Value - DateTimeOffset.UtcNow : TimeSpan.Zero);
      return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }
  }
}
