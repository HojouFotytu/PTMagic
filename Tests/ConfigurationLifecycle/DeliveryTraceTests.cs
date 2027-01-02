using System.Net;
using Core.ProfitTrailer;
using Newtonsoft.Json;

internal static partial class Program
{
  private static void CheckDeliveryTrace()
  {
    Check("partial delivery tracks each target, retries, recovery and local reuse across a restart", () =>
    {
      using var fixture = new Fixture();
      fixture.AddSecondTarget();
      var wire = new FakeHttp(index => new HttpResponseMessage(index switch
      {
        2 => HttpStatusCode.InternalServerError,
        3 => HttpStatusCode.NotModified,
        4 => HttpStatusCode.ServiceUnavailable,
        _ => HttpStatusCode.OK
      }) { Content = new StringContent("sensitive-response") });
      var desired = new ConfigurationPayload("A", new[] { "ETH_A_FORMULA = 0" },
        Array.Empty<string>(), Array.Empty<string>(), "destination");
      ConfigurationDeliveryResult Send(ConfigurationPayload payload) =>
        SettingsAPI.SendPropertyLinesToAPI(payload.Pairs.ToList(), payload.Dca.ToList(),
          payload.Indicators.ToList(), fixture.Configuration, Log, wire.Client, waitBefore503Retry: _ => { });
      var coordinator = new ConfigurationDeliveryCoordinator();
      var partial = coordinator.Deliver(desired, Send, false);
      Require(!partial.Succeeded && coordinator.Pending && coordinator.Confirmed.AppliedAtUtc == null);
      Require(partial.Trace is { TargetCount: 2, AppliedAtUtc: null, Truncated: false } &&
        partial.Trace.Attempts is [
          { Target: 1, Attempt: 1, HttpStatus: 200, Status: "Acknowledged" },
          { Target: 2, Attempt: 1, HttpStatus: 500, Status: "HttpError" } ]);

      var recovered = coordinator.Deliver(desired, Send, false);
      Require(recovered.Succeeded && !coordinator.Pending &&
        coordinator.Confirmed.AppliedPayloadHash == desired.PayloadHash &&
        recovered.Trace.AppliedAtUtc.HasValue && recovered.Trace.AppliedAtUtc == coordinator.Confirmed.AppliedAtUtc);
      Require(recovered.Trace.Attempts is [
        { Target: 1, Attempt: 1, HttpStatus: 304, Status: "NotModified" },
        { Target: 2, Attempt: 1, HttpStatus: 503, Status: "HttpError" },
        { Target: 2, Attempt: 2, HttpStatus: 200, Status: "Acknowledged" } ]);
      Require(wire.Hosts.SequenceEqual(new[] { "pt-one.invalid", "pt-two.invalid", "pt-one.invalid", "pt-two.invalid", "pt-two.invalid" }));
      Require(wire.Bodies.All(body => WebUtility.UrlDecode(body).Contains("ETH_A_FORMULA = 0")));
      var snapshot = JsonConvert.SerializeObject(recovered.Trace);
      var restored = JsonConvert.DeserializeObject<DeliveryTrace>(snapshot);
      Require(restored.Attempts.SequenceEqual(recovered.Trace.Attempts) &&
        restored.Attempts.All(row => row.AtUtc != default && row.AtUtc.Offset == TimeSpan.Zero));
      Require(!snapshot.Contains(".invalid") && !snapshot.Contains("dummy-license") &&
        !snapshot.Contains("ETH_A_FORMULA") && !snapshot.Contains("sensitive-response"));

      coordinator.SaveConfirmed(fixture.Checkpoint);
      coordinator = new ConfigurationDeliveryCoordinator(ConfigurationDeliveryCoordinator.Load(fixture.Checkpoint));
      var reused = coordinator.Deliver(desired, Send, false);
      Require(reused.Status == "Unchanged" && !reused.Attempted && reused.Trace.TargetCount == 2 &&
        reused.Trace.AppliedAtUtc == recovered.Trace.AppliedAtUtc && reused.Trace.Attempts.Length == 0);
      foreach (var preview in new[] { coordinator.Deliver(desired, Send, true), coordinator.Deliver(desired, Send, true) })
        Require(preview.Simulated && !preview.Attempted && preview.Trace.AppliedAtUtc == null && preview.Trace.Attempts.Length == 0);
      Require(wire.Calls == 5);
    });

    Check("timeouts remain unconfirmed and freshness expiry identifies skipped targets", () =>
    {
      using var fixture = new Fixture();
      fixture.AddSecondTarget();
      var wire = new FakeHttp(index => index == 1 ? throw new TimeoutException("private-timeout")
        : new HttpResponseMessage(HttpStatusCode.OK));
      var result = Http(fixture, wire, () => wire.Calls < 2);
      Require(!result.Succeeded && wire.Calls == 2 && result.Trace.AppliedAtUtc == null &&
        result.Trace.Attempts is [
          { Target: 1, Attempt: 1, HttpStatus: null, Status: "Timeout" },
          { Target: 1, Attempt: 2, HttpStatus: 200, Status: "Acknowledged" },
          { Target: 2, Attempt: 0, HttpStatus: null, Status: "Expired" } ]);
      Require(!JsonConvert.SerializeObject(result.Trace).Contains("private-timeout"));
    });

    Check("diagnostic cap never limits actual PT delivery", () =>
    {
      using var fixture = new Fixture();
      var application = fixture.Configuration.GeneralSettings.Application;
      application.ProfitTrailerMonitorURLXtra = string.Join(",", Enumerable.Repeat("http://pt-two.invalid/", DeliveryTrace.MaxAttempts));
      application.ProfitTrailerLicenseXtra = string.Join(",", Enumerable.Repeat("dummy-license", DeliveryTrace.MaxAttempts));
      var wire = new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
      var result = Http(fixture, wire);
      Require(result.Succeeded && result.Trace.Truncated && result.Trace.TargetCount == DeliveryTrace.MaxAttempts + 1 &&
        result.Trace.Attempts.Length == DeliveryTrace.MaxAttempts && wire.Calls == result.Trace.TargetCount);
    });
  }
}
