using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Mqtt.Configuration;
using Jellyfin.Plugin.Mqtt.Integrations;
using Jellyfin.Plugin.Mqtt.Integrations.UniversalMediaPlayer;
using Jellyfin.Plugin.Mqtt.Mqtt;
using Jellyfin.Plugin.Mqtt.Players;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mqtt.Tests;

public class UniversalMediaPlayerIntegrationTests
{
    private readonly UniversalMediaPlayerIntegration _integration = new();
    private readonly IntegrationContext _context = new(
        new MqttConnection(NullLogger<MqttConnection>.Instance),
        new BridgeTopics("jellyfin", "server"),
        new PluginConfiguration());

    [Fact]
    public void ParseCommands_MapsEveryKey()
    {
        var commands = UniversalMediaPlayerIntegration.ParseCommands(
            "{\"play\": true, \"pause\": true, \"play_pause\": true, \"stop\": true, \"next\": true, \"previous\": true, \"seek\": \"12.5\", \"volume\": 40, \"mute\": true, \"shuffle\": false, \"repeat\": \"one\", \"notify\": \"Hi\"}");

        Assert.Equal(
            [
                new PlayerCommand(PlayerCommandKind.Play),
                new PlayerCommand(PlayerCommandKind.Pause),
                new PlayerCommand(PlayerCommandKind.PlayPause),
                new PlayerCommand(PlayerCommandKind.Stop),
                new PlayerCommand(PlayerCommandKind.Next),
                new PlayerCommand(PlayerCommandKind.Previous),
                new PlayerCommand(PlayerCommandKind.Seek, 12.5),
                new PlayerCommand(PlayerCommandKind.SetVolume, 40),
                new PlayerCommand(PlayerCommandKind.SetMute, 1),
                new PlayerCommand(PlayerCommandKind.SetShuffle, 0),
                new PlayerCommand(PlayerCommandKind.SetRepeat, (int)PlayerRepeatMode.One),
                new PlayerCommand(PlayerCommandKind.DisplayMessage, Text: "Hi"),
            ],
            commands);
    }

    [Fact]
    public void ParseCommands_MapsPlayMedia()
    {
        var commands = UniversalMediaPlayerIntegration.ParseCommands(
            "{\"play_media\": {\"id\": \"0b1c3f5e-8a2d-4e6f-9a1b-2c3d4e5f6a7b\", \"type\": \"movie\", \"announce\": true}}");

        Assert.Equal([new PlayerCommand(PlayerCommandKind.PlayMedia, Text: "0b1c3f5e8a2d4e6f9a1b2c3d4e5f6a7b")], commands);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{\"dance\": true}")]
    [InlineData("{\"volume\": \"loud\"}")]
    [InlineData("{\"mute\": 1}")]
    [InlineData("{\"repeat\": \"sometimes\"}")]
    [InlineData("{\"notify\": 1}")]
    [InlineData("{\"play_media\": \"0b1c3f5e8a2d4e6f9a1b2c3d4e5f6a7b\"}")]
    [InlineData("{\"play_media\": {\"id\": \"http://example/song.mp3\", \"type\": \"audio/mpeg\"}}")]
    public void ParseCommands_RejectsInvalidPayloads(string payload)
    {
        Assert.Throws<FormatException>(() => UniversalMediaPlayerIntegration.ParseCommands(payload));
    }

    [Theory]
    [InlineData("jellyfin/players/abc/command", "abc")]
    [InlineData("jellyfin/players/a/b/command", null)]
    [InlineData("jellyfin/players//command", null)]
    [InlineData("other/players/abc/command", null)]
    [InlineData("jellyfin/players/abc/state", null)]
    public async Task HandleMessage_RecognizesCommandTopics(string topic, string? expectedKey)
    {
        var received = await _integration.HandleMessageAsync(_context, topic, "{\"stop\": true}", new HashSet<string> { "abc" }, CancellationToken.None);

        Assert.Equal(expectedKey, received?.DeviceKey);
    }

    [Fact]
    public void SerializeState_ContainsEveryKey()
    {
        using var payload = JsonDocument.Parse(UniversalMediaPlayerIntegration.SerializeState(new PlayerState { MediaPosition = TimeSpan.FromSeconds(3) }));
        var root = payload.RootElement;

        Assert.Equal("off", root.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("media_title").ValueKind);
        Assert.Equal(3, root.GetProperty("media_position").GetInt64());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("media_position_updated_at").ValueKind);
        Assert.False(root.TryGetProperty("media_image", out _));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("volume_control").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("shuffle").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("repeat").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("pausable").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("stoppable").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("media_channel").ValueKind);
    }

    [Fact]
    public void SerializeState_WritesPositionTimeInUtc()
    {
        var at = new DateTimeOffset(2026, 12, 10, 11, 0, 0, TimeSpan.FromHours(1));
        using var payload = JsonDocument.Parse(UniversalMediaPlayerIntegration.SerializeState(
            new PlayerState { MediaPosition = TimeSpan.FromSeconds(3), MediaPositionUpdatedAt = at }));

        Assert.Equal("2026-12-10T10:00:00.0000000+00:00", payload.RootElement.GetProperty("media_position_updated_at").GetString());
    }

    [Fact]
    public void SerializeState_MapsControls()
    {
        using var payload = JsonDocument.Parse(UniversalMediaPlayerIntegration.SerializeState(
            new PlayerState { VolumeSupported = false, Shuffle = true, Repeat = PlayerRepeatMode.All, Pausable = false, Stoppable = true }));
        var root = payload.RootElement;

        Assert.False(root.GetProperty("pausable").GetBoolean());
        Assert.True(root.GetProperty("stoppable").GetBoolean());

        Assert.Equal("none", root.GetProperty("volume_control").GetString());
        Assert.True(root.GetProperty("shuffle").GetBoolean());
        Assert.Equal("all", root.GetProperty("repeat").GetString());
    }

    [Fact]
    public void Subscriptions_UseTheBaseTopic()
    {
        Assert.Equal(["jellyfin/players/+/command"], _integration.GetSubscriptions(_context));
        Assert.Equal(["homeassistant/media_player/+/config", "jellyfin/players/+/state"], _integration.GetCleanupFilters(_context));
    }

    [Theory]
    [InlineData(PlayerDeviceKind.Tv, "tv")]
    [InlineData(PlayerDeviceKind.Speaker, "speaker")]
    public void SerializeDiscovery_SetsDeviceClass(PlayerDeviceKind kind, string expected)
    {
        var device = new ExposedDevice("device", "key", "Living room", "Jellyfin Android TV", "1.0", kind);

        using var json = JsonDocument.Parse(UniversalMediaPlayerIntegration.SerializeDiscovery(_context, device));

        Assert.Equal(expected, json.RootElement.GetProperty("device_class").GetString());
    }

    [Fact]
    public void SerializeDiscovery_UnknownKind_OmitsDeviceClass()
    {
        var device = new ExposedDevice("device", "key", "Living room", "Jellyfin Web", "1.0");

        using var json = JsonDocument.Parse(UniversalMediaPlayerIntegration.SerializeDiscovery(_context, device));

        Assert.False(json.RootElement.TryGetProperty("device_class", out _));
    }
}
