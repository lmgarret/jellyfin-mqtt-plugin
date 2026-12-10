using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mqtt.Players;
using Xunit;

namespace Jellyfin.Plugin.Mqtt.Tests;

public class PlayerDeviceKindsTests
{
    [Theory]
    [InlineData("Jellyfin Android TV", PlayerDeviceKind.Tv)]
    [InlineData("Jellyfin Roku", PlayerDeviceKind.Tv)]
    [InlineData("Jellyfin for WebOS", PlayerDeviceKind.Tv)]
    [InlineData("Kodi", PlayerDeviceKind.Tv)]
    [InlineData("Finamp", PlayerDeviceKind.Speaker)]
    [InlineData("Jellyfin Web", PlayerDeviceKind.Unknown)]
    [InlineData("Jellyfin Media Player", PlayerDeviceKind.Unknown)]
    [InlineData(null, PlayerDeviceKind.Unknown)]
    public void Detect_WithoutSession_UsesClientName(string? appName, PlayerDeviceKind expected)
    {
        Assert.Equal(expected, PlayerDeviceKinds.Detect(appName, null));
    }

    [Fact]
    public void Detect_AudioOnlySession_IsSpeaker()
    {
        Assert.Equal(PlayerDeviceKind.Speaker, PlayerDeviceKinds.Detect("Jellyfin Web", [MediaType.Audio]));
    }

    [Fact]
    public void Detect_VideoSession_UsesClientName()
    {
        Assert.Equal(PlayerDeviceKind.Tv, PlayerDeviceKinds.Detect("Jellyfin Android TV", [MediaType.Audio, MediaType.Video]));
        Assert.Equal(PlayerDeviceKind.Unknown, PlayerDeviceKinds.Detect("Jellyfin Web", [MediaType.Audio, MediaType.Video]));
        Assert.Equal(PlayerDeviceKind.Unknown, PlayerDeviceKinds.Detect("Jellyfin Web", []));
    }
}
