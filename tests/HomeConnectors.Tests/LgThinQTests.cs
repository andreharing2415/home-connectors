using System.Collections.Immutable;
using System.Net;
using System.Net.Http;
using HomeConnectors;
using HomeConnectors.Adapters;
using Microsoft.Extensions.Time.Testing;

namespace HomeConnectors.Tests;

/// <summary>The LG air conditioner against a fake handler replaying the ThinQ Connect state captured on 2026-12-26.</summary>
[TestClass]
public sealed class LgThinQTests
{
    private const string Off = """
        {"messageId":"m","timestamp":"t","response":{"runState":{"currentState":"NORMAL"},"airConJobMode":{"currentJobMode":"AUTO"},
        "temperature":{"currentTemperature":27.5,"targetTemperature":25,"unit":"C","minTargetTemperature":16,"maxTargetTemperature":30},
        "airFlow":{"windStrength":"MID"},"operation":{"airConOperationMode":"POWER_OFF"}}}
        """;

    private static readonly HomeDevice Device = new("lg-1", "Ar do escritório", "Escritório", HomeDeviceClass.Climate, HomeProvider.LgThinQ, []);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task A_state_reads_power_setpoint_and_room()
    {
        var (gateway, handler) = World((HttpStatusCode.OK, Off));

        var reply = await gateway.ReadStateAsync(Device, TestContext.CancellationTokenSource.Token);

        Assert.IsTrue(reply.Ok, reply.Message);
        Assert.IsTrue(reply.Value!.Online);
        Assert.AreEqual(HomePower.Off, reply.Value.Power);
        Assert.AreEqual(25, reply.Value.Temperature);
        Assert.AreEqual(27.5, reply.Value.Readings.Single().Celsius);
        Assert.IsNull(reply.Value.Status, "desligado não tem modo em curso");

        var sent = handler.Sent.Single();
        Assert.AreEqual("GET https://api-aic.lgthinq.com/devices/lg-1/state", sent.Line);
        Assert.AreEqual("BR", sent.Country);
        Assert.AreEqual(22, sent.MessageId.Length);
    }

    [TestMethod]
    public async Task A_running_unit_says_its_mode()
    {
        var (gateway, _) = World((HttpStatusCode.OK, Off.Replace("POWER_OFF", "POWER_ON", StringComparison.Ordinal)));

        var reply = await gateway.ReadStateAsync(Device, TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(HomePower.On, reply.Value!.Power);
        Assert.AreEqual("automático", reply.Value.Status);
    }

    [TestMethod]
    public async Task A_setpoint_turns_it_on_then_sets_it_inside_the_range()
    {
        var (gateway, handler) = World((HttpStatusCode.OK, """{"response":{}}"""), (HttpStatusCode.OK, """{"response":{}}"""));

        var reply = await gateway.SendAsync(Device, HomeCommand.SetTemperature(35), TestContext.CancellationTokenSource.Token);

        Assert.IsTrue(reply.Ok, reply.Message);
        CollectionAssert.AreEqual(
            new[] { """{"operation":{"airConOperationMode":"POWER_ON"}}""", """{"temperature":{"targetTemperature":30,"unit":"C"}}""" },
            handler.Sent.Select(s => s.Body).ToArray());
        Assert.AreEqual("POST https://api-aic.lgthinq.com/devices/lg-1/control", handler.Sent[0].Line);
    }

    [TestMethod]
    public async Task Off_sends_only_the_power_order()
    {
        var (gateway, handler) = World((HttpStatusCode.OK, """{"response":{}}"""));

        await gateway.SendAsync(Device, HomeCommand.TurnOff, TestContext.CancellationTokenSource.Token);

        Assert.AreEqual("""{"operation":{"airConOperationMode":"POWER_OFF"}}""", handler.Sent.Single().Body);
    }

    [TestMethod]
    [DataRow("1103", HomeReplyCodes.Unauthorized)]
    [DataRow("1222", HomeReplyCodes.Unreachable)]
    [DataRow("2302", HomeReplyCodes.Rejected)]
    public async Task LGs_error_code_decides_the_failure(string code, string expected)
    {
        var (gateway, _) = World((HttpStatusCode.BadRequest, $$$"""{"error":{"code":"{{{code}}}","message":"x"}}"""));

        var reply = await gateway.ReadStateAsync(Device, TestContext.CancellationTokenSource.Token);

        Assert.IsFalse(reply.Ok);
        Assert.AreEqual(expected, reply.Code);
    }

    [TestMethod]
    public void The_device_takes_a_setpoint_without_a_temperature_code() => Assert.IsTrue(Device.HasSetpoint);

    private static (LgThinQHomeGateway Gateway, Handler Handler) World(params (HttpStatusCode Status, string Body)[] replies)
    {
        var handler = new Handler(replies);
        return (new LgThinQHomeGateway(new LgThinQCloudClient(new HttpClient(handler), new Store()), new FakeTimeProvider()), handler);
    }

    private sealed record Sent(string Line, string Country, string MessageId, string? Body);

    private sealed class Handler((HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        public List<Sent> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var (status, text) = replies[Sent.Count];
            Sent.Add(new Sent($"{request.Method} {request.RequestUri}", request.Headers.GetValues("x-country").Single(), request.Headers.GetValues("x-message-id").Single(), body));
            return new HttpResponseMessage(status) { Content = new StringContent(text) };
        }
    }

    private sealed class Store : IHomeCredentialStore
    {
        public HomeCredentials? Read(HomeProvider provider) => new(provider, "client", "token", "br");

        public void Save(HomeCredentials credentials)
        {
        }

        public void Clear(HomeProvider provider)
        {
        }
    }
}
