using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Core.Helper;
using Core.Main;
using Core.ProfitTrailer;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
await using var server = builder.Build();
var requests = new ConcurrentQueue<Received>();
int status = 200;
bool rejectExtra = false;
server.Run(async context =>
{
  var request = context.Request;
  if (request.Method == "GET" && request.Path == "/bot/") return;
  var form = request.HasFormContentType ? await request.ReadFormAsync() : null;
  requests.Enqueue(new Received(request.Method, request.Path + request.QueryString,
    request.Headers.Authorization.ToString(), request.ContentType, form));
  context.Response.StatusCode = rejectExtra && request.Path.StartsWithSegments("/new") ? 403 : status;
  if (status == 307) context.Response.Headers.Location = "/redirected";
  if (status != 304) await context.Response.WriteAsync("private-response-body");
});

await server.StartAsync();
string address = server.Urls.Single();
string directory = Directory.CreateTempSubdirectory("ptm-settings-").FullName + Path.DirectorySeparatorChar;
int checks = 0;
void Check(bool condition, string description)
{
  if (!condition) throw new Exception("FAILED: " + description);
  Console.WriteLine("PASS " + description);
  checks++;
}

try
{
  File.WriteAllText(directory + "settings.general.json", """
    {"GeneralSettings":{"Application":{"Exchange":"BinanceFutures","TestMode":false}}}
    """);
  File.WriteAllText(directory + "settings.analyzer.json", """
    {"AnalyzerSettings":{"GlobalSettings":[{"SettingName":"default"}]}}
    """);
  var config = new PTMagicConfiguration(directory);
  var app = config.GeneralSettings.Application;
  app.ProfitTrailerMonitorURL = address + "/bot/";
  app.ProfitTrailerLicense = "private-license+&=";
  app.ProfitTrailerDefaultSettingName = "first & second+한";
  var logger = new CaptureLog();
  var log = new LogHelper(logger);
  var bot = new PTMagic(log)
  {
    PTMagicConfiguration = config, GlobalSettingWritten = true,
    PairsLines = ["  A = 2&3+4%  ", "가격 = €"], DCALines = ["D = true"], IndicatorsLines = ["I = 5"]
  };
  var save = typeof(PTMagic).GetMethod("SaveProfitTrailerProperties", BindingFlags.NonPublic | BindingFlags.Instance);
  bool Send()
  {
    requests.Clear();
    logger.Messages.Clear();
    return (bool)save.Invoke(bot, null);
  }
  bool HasLog(string value) => logger.Messages.Any(line => line.Contains(value, StringComparison.OrdinalIgnoreCase));
  bool NoSecrets() => !HasLog("private-");

  Check(bot.RunConfigurationChecks(), "legacy startup without new fields");
  Check(Send() && requests.Count == 1, "legacy delivery");
  var legacy = requests.Single();
  Check(legacy.Method == "POST" && legacy.Path == "/bot/settingsapi/settings/saveAll"
    && legacy.Authorization == "" && legacy.Form["license"] == app.ProfitTrailerLicense
    && legacy.Form.Count == 5, "only legacy sends an encoded license");
  status = 410;
  Check(!Send() && requests.Count == 1 && HasLog("410") && HasLog("ProfitTrailerAPIKey")
    && !HasLog("Settings updates sent") && NoSecrets(), "expired legacy API reports migration without success");
  status = 200;
  app.ProfitTrailerAPIKey = "private-key";
  app.ProfitTrailerServerAPIToken = "private-monitor";
  Check(Send() && requests.Count == 1 && NoSecrets(), "key takes precedence over saved license");
  var keyed = requests.Single();
  Check(keyed.Method == "POST" && keyed.Path == "/bot/settingsapi/v2/settings/saveAll"
    && keyed.Authorization == "Bearer private-key" && keyed.ContentType == "application/x-www-form-urlencoded"
    && !keyed.Form.ContainsKey("license") && keyed.Form.Count == 4, "v2 Bearer request has no license or query");
  Check(keyed.Form["configName"] == app.ProfitTrailerDefaultSettingName
    && keyed.Form["pairsData"] == "A = 2&3+4%" + Environment.NewLine + "가격 = €"
    && keyed.Form["dcaData"] == "D = true" && keyed.Form["indicatorsData"] == "I = 5"
    && keyed.Form.All(field => legacy.Form[field.Key].Equals(field.Value)), "all four form values match legacy including UTF-8");

  foreach (int error in new[] { 401, 403, 410, 429, 500, 307 })
  {
    status = error;
    Check(!Send() && requests.Count == 1 && requests.Single().Authorization == "Bearer private-key"
      && !requests.Single().Form.ContainsKey("license") && HasLog(error.ToString())
      && NoSecrets() && !HasLog("Settings updates sent"), $"HTTP {error} fails without fallback, redirect or secret logging");
  }
  status = 304;
  Check(Send() && HasLog("up to date"), "unchanged properties acknowledged");
  status = 200;
  app.ProfitTrailerLicense = "";
  app.ProfitTrailerServerAPIToken = "";
  Check(bot.RunConfigurationChecks() && Send(), "Configuration key alone is enough for the Analyzer");
  app.TestMode = true;
  Check(!Send() && requests.IsEmpty, "TestMode suppresses all sends");
  app.TestMode = false;
  bot.GlobalSettingWritten = false;
  Check(!Send() && requests.IsEmpty, "no changes suppress sends");
  bot.SingleMarketSettingChanged = true;
  Check(Send() && requests.Single().Authorization == "Bearer private-key", "single market update uses v2");
  app.ProfitTrailerMonitorURLXtra = address + "/old," + address + "/new/";
  app.ProfitTrailerAPIKeyXtra = ", private-extra";
  app.ProfitTrailerLicenseXtra = "private-old,";
  Check(Send() && requests.Count == 3, "mixed targets preserve empty positions");
  var extra = requests.ToArray();
  Check(extra[0].Authorization == "Bearer private-key"
    && extra[1].Path == "/old/settingsapi/settings/saveAll" && extra[1].Authorization == ""
    && extra[1].Form["license"] == "private-old"
    && extra[2].Path == "/new/settingsapi/v2/settings/saveAll" && extra[2].Authorization == "Bearer private-extra"
    && !extra[2].Form.ContainsKey("license") && NoSecrets(), "credentials stay with their own URLs");
  rejectExtra = true;
  Check(!Send() && requests.Count == 3 && HasLog("target 3") && HasLog("403")
    && !HasLog("Settings updates sent") && NoSecrets(), "partial rejection identifies the bot and fails the overall update");
  rejectExtra = false;
  config.WriteGeneralSettings();
  var saved = new PTMagicConfiguration(directory).GeneralSettings.Application;
  Check(saved.ProfitTrailerAPIKey == app.ProfitTrailerAPIKey && saved.ProfitTrailerAPIKeyXtra == app.ProfitTrailerAPIKeyXtra,
    "configuration round trip preserves both keys");
  app.ProfitTrailerAPIKeyXtra = "private-extra";
  Check(!Send() && requests.IsEmpty, "ambiguous extra key count rejected before any request");
  app.ProfitTrailerAPIKeyXtra = "";
  app.ProfitTrailerLicenseXtra = "";
  app.ProfitTrailerMonitorURLXtra = address + "/bot";
  app.ProfitTrailerLicenseXtra = "private-other";
  Check(!Send() && requests.IsEmpty, "duplicate target cannot retry the same URL with a license");
  app.ProfitTrailerMonitorURLXtra = "";
  app.ProfitTrailerLicenseXtra = "";
  app.ProfitTrailerLicense = "private-license";
  app.ProfitTrailerAPIKey = "Bearer private-invalid";
  Check(!Send() && requests.IsEmpty && NoSecrets(), "malformed key cannot select license authentication");
  app.ProfitTrailerAPIKey = " ";
  Check(Send() && requests.Single().Authorization == "", "blank optional field retains legacy mode");
  app.ProfitTrailerLicense = "";
  Check(!bot.RunConfigurationChecks() && !Send() && requests.IsEmpty, "missing credentials rejected");
  Console.WriteLine($"{checks} checks passed.");
}
finally
{
  await server.StopAsync();
  Directory.Delete(directory, true);
}

record Received(string Method, string Path, string Authorization, string ContentType, IFormCollection Form);

sealed class CaptureLog : ILogger<LogHelper>
{
  public List<string> Messages { get; } = new();
  public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
  public bool IsEnabled(LogLevel logLevel) => true;
  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
    Func<TState, Exception, string> formatter) => Messages.Add(formatter(state, exception));
}
