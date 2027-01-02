using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;

namespace Core.ProfitTrailer
{
  public static class SettingsAPI
  {
    private static readonly HttpClient Client = new HttpClient(new SocketsHttpHandler
    {
      AllowAutoRedirect = false,
      UseCookies = false,
      UseProxy = false,
      PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private sealed class Target
    {
      public Uri Endpoint { get; init; }
      public AuthenticationHeaderValue Authorization { get; init; }
      public string License { get; init; }
    }

    private static string[] SplitExtras(string values)
    {
      // Empty positions keep credentials paired with their own URLs during migration.
      return String.IsNullOrWhiteSpace(values) ? Array.Empty<string>() : values.Split(',', StringSplitOptions.TrimEntries);
    }

    public static bool IsValidAPIKey(string key)
    {
      return !String.IsNullOrEmpty(key) && key.All(c => c > ' ' && c < 127 && c != ',');
    }

    internal static bool ValidateSettings(Application application, LogHelper log)
    {
      return TryBuildTargets(application, log, out _);
    }

    private static bool TryBuildTargets(Application application, LogHelper log, out List<Target> targets)
    {
      targets = new List<Target>();
      string[] urls = SplitExtras(application.ProfitTrailerMonitorURLXtra);
      string[] keys = SplitExtras(application.ProfitTrailerAPIKeyXtra);
      string[] licenses = SplitExtras(application.ProfitTrailerLicenseXtra);

      if ((keys.Length != 0 && keys.Length != urls.Length) || (licenses.Length != 0 && licenses.Length != urls.Length))
      {
        log.DoLogError("ProfitTrailerAPIKeyXtra and ProfitTrailerLicenseXtra must be blank or have one position per extra URL. Keep empty positions in mixed lists.");
        return false;
      }

      HashSet<Uri> destinations = new HashSet<Uri>();
      for (int i = 0; i <= urls.Length; i++)
      {
        string url = i == 0 ? application.ProfitTrailerMonitorURL : urls[i - 1];
        string key = i == 0 ? application.ProfitTrailerAPIKey?.Trim() : keys.ElementAtOrDefault(i - 1);
        string license = i == 0 ? application.ProfitTrailerLicense?.Trim() : licenses.ElementAtOrDefault(i - 1);
        if (!Uri.TryCreate(url?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out Uri address)
          || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
          || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
          || !destinations.Add(address))
        {
          log.DoLogError($"ProfitTrailer target {i + 1} needs a distinct HTTP or HTTPS base URL without credentials, query or fragment.");
          return false;
        }

        if (!String.IsNullOrEmpty(key))
        {
          if (!IsValidAPIKey(key))
          {
            log.DoLogError($"Invalid ProfitTrailer API key format for target {i + 1}. Enter the key without the Bearer prefix.");
            return false;
          }
          targets.Add(new Target
          {
            Endpoint = new Uri(address, "settingsapi/v2/settings/saveAll"),
            Authorization = new AuthenticationHeaderValue("Bearer", key)
          });
        }
        else if (!String.IsNullOrEmpty(license))
        {
          targets.Add(new Target
          {
            Endpoint = new Uri(address, "settingsapi/settings/saveAll"),
            License = license
          });
        }
        else
        {
          log.DoLogError($"ProfitTrailer target {i + 1} needs a Configuration API key or a legacy license.");
          return false;
        }
      }
      return true;
    }

    public static bool SendPropertyLinesToAPI(List<string> pairsLines, List<string> dcaLines, List<string> indicatorsLines, PTMagicConfiguration systemConfiguration, LogHelper log)
    {
      Application application = systemConfiguration.GeneralSettings.Application;
      if (!TryBuildTargets(application, log, out List<Target> targets)) return false;

      Dictionary<string, string> properties = new Dictionary<string, string>
      {
        { "configName", application.ProfitTrailerDefaultSettingName },
        { "pairsData", SystemHelper.ConvertListToTokenString(pairsLines, Environment.NewLine, false) },
        { "dcaData", SystemHelper.ConvertListToTokenString(dcaLines, Environment.NewLine, false) },
        { "indicatorsData", SystemHelper.ConvertListToTokenString(indicatorsLines, Environment.NewLine, false) }
      };

      bool succeeded = true;
      for (int i = 0; i < targets.Count; i++)
      {
        if (!SendToTarget(targets[i], i + 1, properties, log)) succeeded = false;
      }
      return succeeded;
    }

    private static bool SendToTarget(Target target, int number, Dictionary<string, string> properties, LogHelper log)
    {
      Dictionary<string, string> form = new Dictionary<string, string>(properties);
      if (target.Authorization == null) form.Add("license", target.License);

      string mode = target.Authorization == null ? "legacy license" : "Configuration API key";
      string label = $"ProfitTrailer target {number} ({mode})";
      const int maxRetries = 3;
      for (int attempt = 0; ; attempt++)
      {
        try
        {
          using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint);
          request.Headers.Authorization = target.Authorization;
          request.Content = new FormUrlEncodedContent(form);
          using HttpResponseMessage response = Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();

          if (response.StatusCode == HttpStatusCode.NotModified)
          {
            log.DoLogInfo(label + ": properties already up to date.");
            return true;
          }

          if (!response.IsSuccessStatusCode)
          {
            string reason = response.StatusCode switch
            {
              HttpStatusCode.Gone when target.Authorization == null =>
                "The legacy settings API has expired. Create a Configuration key in ProfitTrailer under Settings > Security > API Keys and configure ProfitTrailerAPIKey or ProfitTrailerAPIKeyXtra.",
              HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when target.Authorization != null =>
                "Check the API key and its Configuration permission. No license was sent.",
              HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                "Check the legacy license or configure a Configuration API key.",
              _ => "Settings were not acknowledged."
            };
            log.DoLogError($"{label}: HTTP {(int)response.StatusCode} {response.StatusCode}. {reason}");
            return false;
          }

          string mediaType = response.Content.Headers.ContentType?.MediaType;
          if (String.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
            || String.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
          {
            log.DoLogError(label + ": received a web page instead of a settings acknowledgement.");
            return false;
          }
          log.DoLogInfo(label + ": properties sent.");
          return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is TimeoutException)
        {
          if (attempt >= maxRetries)
          {
            log.DoLogError(label + ": settings request timed out after all retries.");
            return false;
          }
          log.DoLogWarn($"{label}: settings request timed out. Retrying {attempt + 1}/{maxRetries}.");
        }
        catch (Exception ex)
        {
          // Do not copy request details or server responses into logs.
          log.DoLogError($"{label}: settings transfer failed ({ex.GetType().Name}).");
          return false;
        }
      }
    }
  }
}
