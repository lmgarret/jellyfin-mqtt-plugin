using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;

namespace Jellyfin.Plugin.Mqtt.Players;

/// <summary>
/// Detects the kind of device a player runs on.
/// </summary>
public static class PlayerDeviceKinds
{
    // Matched case-insensitively against the client name. Kept short: an unknown kind is better than a wrong one.
    private static readonly string[] _tvClients = ["Android TV", "Fire TV", "Roku", "webOS", "Tizen", "Samsung", "tvOS", "Kodi"];

    private static readonly string[] _audioClients = ["Finamp", "Feishin"];

    /// <summary>
    /// Detects the kind of a device.
    /// </summary>
    /// <param name="appName">The client application name.</param>
    /// <param name="playableMediaTypes">The media types the open session can play, null without a session.</param>
    /// <returns>The device kind.</returns>
    public static PlayerDeviceKind Detect(string? appName, IReadOnlyList<MediaType>? playableMediaTypes)
    {
        // What the client reports it can play wins over its name.
        if (playableMediaTypes is { Count: > 0 } types && types.All(t => t == MediaType.Audio))
        {
            return PlayerDeviceKind.Speaker;
        }

        if (string.IsNullOrWhiteSpace(appName))
        {
            return PlayerDeviceKind.Unknown;
        }

        if (_tvClients.Any(c => appName.Contains(c, StringComparison.OrdinalIgnoreCase)))
        {
            return PlayerDeviceKind.Tv;
        }

        return _audioClients.Any(c => appName.Contains(c, StringComparison.OrdinalIgnoreCase))
            ? PlayerDeviceKind.Speaker
            : PlayerDeviceKind.Unknown;
    }
}
