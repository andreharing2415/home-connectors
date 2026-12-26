using System.Collections.Immutable;
using System.Text.Json;
using HomeConnectors;

namespace HomeConnectors.Adapters;

/// <summary>
/// An LG air conditioner on the ThinQ account, seen through
/// <see cref="IHomeDeviceGateway"/>. Power and setpoint are the only things
/// written; mode, fan and swing stay as the remote last set them.
/// </summary>
public sealed class LgThinQHomeGateway(LgThinQCloudClient client, TimeProvider clock) : IHomeDeviceGateway
{
    private readonly LgThinQCloudClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public bool IsConfigured(HomeProvider provider) => provider == HomeProvider.LgThinQ && _client.IsConfigured;

    public async Task<HomeReply<HomeDeviceState>> ReadStateAsync(HomeDevice device, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (device.Provider != HomeProvider.LgThinQ)
        {
            return HomeReply.Failure<HomeDeviceState>(HomeReplyCodes.ProviderUnsupported, device.Provider.ToString());
        }

        var read = await _client.GetAsync("devices/" + Uri.EscapeDataString(device.Id) + "/state", cancellationToken).ConfigureAwait(false);

        return read.Ok
            ? HomeReply.Success(Parse(read.Value, _clock.GetUtcNow()))
            : HomeReply.Failure<HomeDeviceState>(read.Code, read.Message);
    }

    public async Task<HomeReply<bool>> SendAsync(HomeDevice device, HomeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(command);

        if (device.Provider != HomeProvider.LgThinQ)
        {
            return HomeReply.Failure<bool>(HomeReplyCodes.ProviderUnsupported, device.Provider.ToString());
        }

        var order = new { operation = new { airConOperationMode = command.Power == HomePower.On ? "POWER_ON" : "POWER_OFF" } };
        var power = await _client.ControlAsync(device.Id, order, cancellationToken).ConfigureAwait(false);

        if (!power.Ok)
        {
            return HomeReply.Failure<bool>(power.Code, power.Message);
        }

        if (command.Power != HomePower.On || command.Temperature is not { } celsius)
        {
            return HomeReply.Success(true);
        }

        // The API takes one resource per order, so the setpoint goes in a second one.
        var target = Math.Clamp(celsius, device.MinSetpoint, device.MaxSetpoint);
        var set = await _client.ControlAsync(device.Id, new { temperature = new { targetTemperature = target, unit = "C" } }, cancellationToken).ConfigureAwait(false);

        return set.Ok
            ? HomeReply.Success(true)
            : HomeReply.Failure<bool>(set.Code, "Liguei, mas a temperatura não foi aceita. " + set.Message);
    }

    /// <summary>An air conditioner has no camera.</summary>
    public Task<HomeReply<CameraFeed>> AllocateStreamAsync(HomeDevice device, CancellationToken cancellationToken) =>
        Task.FromResult(HomeReply.Failure<CameraFeed>(HomeReplyCodes.NoStream, "Um ar-condicionado não tem câmera."));

    /// <inheritdoc cref="AllocateStreamAsync"/>
    public Task<HomeReply<CameraFrame>> CaptureFrameAsync(HomeDevice device, CancellationToken cancellationToken) =>
        Task.FromResult(HomeReply.Failure<CameraFrame>(HomeReplyCodes.NoFrame, "Um ar-condicionado não tem câmera."));

    /// <summary>The list is configured by hand from the account's device ids; nothing is offered here.</summary>
    public Task<HomeReply<ImmutableArray<DiscoveredDevice>>> DiscoverAsync(HomeProvider provider, CancellationToken cancellationToken) =>
        Task.FromResult(provider == HomeProvider.LgThinQ
            ? HomeReply.Success(ImmutableArray<DiscoveredDevice>.Empty)
            : HomeReply.Failure<ImmutableArray<DiscoveredDevice>>(HomeReplyCodes.ProviderUnsupported, provider.ToString()));

    /// <summary>Reads the API's air-conditioner state into the house's terms.</summary>
    internal static HomeDeviceState Parse(JsonElement state, DateTimeOffset now)
    {
        HomePower? power = Text(state, "operation", "airConOperationMode") switch
        {
            "POWER_ON" => HomePower.On,
            "POWER_OFF" => HomePower.Off,
            _ => null,
        };

        var status = Text(state, "runState", "currentState") == "ERROR"
            ? "com erro"
            : power == HomePower.On ? ModeName(Text(state, "airConJobMode", "currentJobMode")) : null;

        ImmutableArray<HomeSensor> sensors = Number(state, "temperature", "currentTemperature") is { } room
            ? [new HomeSensor("ambiente", room)]
            : [];

        return new HomeDeviceState(Online: power is not null, power, Number(state, "temperature", "targetTemperature"), now, sensors, status);
    }

    private static string? ModeName(string? mode) => mode switch
    {
        "AUTO" => "automático",
        "COOL" => "resfriar",
        "HEAT" => "aquecer",
        "AIR_DRY" => "desumidificar",
        "FAN" => "ventilar",
        _ => null,
    };

    private static JsonElement? Field(JsonElement state, string group, string name) =>
        state.ValueKind == JsonValueKind.Object && state.TryGetProperty(group, out var g)
        && g.ValueKind == JsonValueKind.Object && g.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement state, string group, string name) =>
        Field(state, group, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static double? Number(JsonElement state, string group, string name) =>
        Field(state, group, name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;
}
