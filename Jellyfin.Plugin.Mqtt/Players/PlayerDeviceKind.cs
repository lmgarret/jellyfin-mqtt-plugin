namespace Jellyfin.Plugin.Mqtt.Players;

/// <summary>
/// The kind of device a player runs on, independent of any wire format.
/// </summary>
public enum PlayerDeviceKind
{
    /// <summary>The kind is not known.</summary>
    Unknown,

    /// <summary>A television or a TV box.</summary>
    Tv,

    /// <summary>An audio-only player.</summary>
    Speaker
}
