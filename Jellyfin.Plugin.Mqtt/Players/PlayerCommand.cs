using System;
using System.Globalization;

namespace Jellyfin.Plugin.Mqtt.Players;

/// <summary>
/// The kind of a player command.
/// </summary>
public enum PlayerCommandKind
{
    /// <summary>Resumes playback.</summary>
    Play,

    /// <summary>Pauses playback.</summary>
    Pause,

    /// <summary>Toggles between play and pause.</summary>
    PlayPause,

    /// <summary>Stops playback.</summary>
    Stop,

    /// <summary>Skips to the next item.</summary>
    Next,

    /// <summary>Goes back to the previous item.</summary>
    Previous,

    /// <summary>Seeks to <see cref="PlayerCommand.Value"/> seconds.</summary>
    Seek,

    /// <summary>Sets the volume to <see cref="PlayerCommand.Value"/>, from 0 to 100.</summary>
    SetVolume,

    /// <summary>Mutes when <see cref="PlayerCommand.Value"/> is non-zero, unmutes otherwise.</summary>
    SetMute,

    /// <summary>Shuffles the queue when <see cref="PlayerCommand.Value"/> is non-zero, restores its order otherwise.</summary>
    SetShuffle,

    /// <summary>Sets the repeat mode to <see cref="PlayerCommand.Value"/>, a <see cref="PlayerRepeatMode"/>.</summary>
    SetRepeat,

    /// <summary>Shows <see cref="PlayerCommand.Text"/> on the screen.</summary>
    DisplayMessage,

    /// <summary>Plays the library item whose id is <see cref="PlayerCommand.Text"/>, replacing the queue.</summary>
    PlayMedia
}

/// <summary>
/// A command for a player, independent of any wire format.
/// </summary>
/// <param name="Kind">The command kind.</param>
/// <param name="Value">The numeric argument, e.g. of <see cref="PlayerCommandKind.Seek"/> or <see cref="PlayerCommandKind.SetVolume"/>.</param>
/// <param name="Text">The text argument of <see cref="PlayerCommandKind.DisplayMessage"/> and <see cref="PlayerCommandKind.PlayMedia"/>.</param>
public sealed record PlayerCommand(PlayerCommandKind Kind, double Value = 0, string? Text = null)
{
    /// <summary>
    /// Creates a <see cref="PlayerCommandKind.PlayMedia"/> command.
    /// </summary>
    /// <param name="itemId">The Jellyfin item id, with or without dashes.</param>
    /// <returns>The command, carrying the item id without dashes.</returns>
    /// <exception cref="FormatException">The id is not a Jellyfin item id.</exception>
    public static PlayerCommand PlayMedia(string? itemId)
    {
        if (!Guid.TryParse(itemId?.Trim(), out var id) || id == Guid.Empty)
        {
            throw new FormatException("Play media expects a Jellyfin item id");
        }

        return new PlayerCommand(PlayerCommandKind.PlayMedia, Text: id.ToString("N", CultureInfo.InvariantCulture));
    }
}
