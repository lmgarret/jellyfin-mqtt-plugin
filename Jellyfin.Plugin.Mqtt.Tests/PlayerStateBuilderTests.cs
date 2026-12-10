using System;
using System.Collections.Generic;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mqtt.Configuration;
using Jellyfin.Plugin.Mqtt.Players;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Mqtt.Tests;

public class PlayerStateBuilderTests
{
    private static readonly ExposedDevice _device = new("device", "key", "Living room", "Jellyfin Web", "12.1.0");

    [Fact]
    public void NoSession_IsOff()
    {
        var state = Build(null, "http://jf");

        Assert.Equal(PlayerStatus.Off, state.Status);
        Assert.Equal("Living room", state.DeviceName);
        Assert.Null(state.MediaTitle);
    }

    [Fact]
    public void SessionWithoutItem_IsIdle()
    {
        var session = CreateSession();
        session.PlayState = new PlayerStateInfo { VolumeLevel = 40, IsMuted = true };

        var state = Build(session, string.Empty);

        Assert.Equal(PlayerStatus.Idle, state.Status);
        Assert.Equal(40, state.Volume);
        Assert.True(state.Muted);
        Assert.Equal("alice", state.UserName);
    }

    [Fact]
    public void PausedEpisode_UsesSeriesArtworkWhenItemHasNone()
    {
        var seriesId = Guid.NewGuid();
        var session = CreateSession();
        session.PlayState = new PlayerStateInfo { IsPaused = true, PositionTicks = TimeSpan.FromSeconds(90).Ticks };
        session.NowPlayingItem = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Pilot",
            Type = BaseItemKind.Episode,
            SeriesName = "Show",
            SeriesId = seriesId,
            SeriesPrimaryImageTag = "tag",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            RunTimeTicks = TimeSpan.FromMinutes(40).Ticks,
            ImageTags = new Dictionary<ImageType, string>(),
        };

        var state = Build(session, "http://jf/");

        Assert.Equal(PlayerStatus.Paused, state.Status);
        Assert.Equal("Pilot", state.MediaTitle);
        Assert.Equal("Show", state.MediaSeriesTitle);
        Assert.Equal(1, state.MediaSeason);
        Assert.Equal(2, state.MediaEpisode);
        Assert.Equal("episode", state.MediaContentType);
        Assert.Equal($"http://jf/Items/{seriesId:N}/Images/Primary?tag=tag&maxWidth=600", state.MediaImageUrl);
        Assert.Equal(new ImageReference(seriesId, "tag"), state.MediaImage);
        Assert.Equal(TimeSpan.FromSeconds(90), state.MediaPosition);
        Assert.Null(Build(session, string.Empty).MediaImageUrl);
    }

    [Fact]
    public void Audio_HasAlbumArtistGenreYearAndTrack()
    {
        var session = CreateSession();
        session.NowPlayingItem = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Song",
            Type = BaseItemKind.Audio,
            AlbumArtist = "Band",
            Genres = ["Rock", "Pop"],
            ProductionYear = 1999,
            IndexNumber = 3,
        };

        var state = Build(session, string.Empty);

        Assert.Equal("Band", state.MediaAlbumArtist);
        Assert.Equal("Rock, Pop", state.MediaGenre);
        Assert.Equal(1999, state.MediaYear);
        Assert.Equal(3, state.MediaTrack);
        Assert.Null(state.MediaChannel);
    }

    [Fact]
    public void Episode_HasNoTrack()
    {
        var session = CreateSession();
        var episode = CreateEpisode(Guid.NewGuid());
        episode.IndexNumber = 2;
        session.NowPlayingItem = episode;

        var state = Build(session, string.Empty);

        Assert.Null(state.MediaTrack);
        Assert.Null(state.MediaGenre);
    }

    [Fact]
    public void LiveTvChannel_UsesItsNameAsChannel()
    {
        var session = CreateSession();
        session.NowPlayingItem = new BaseItemDto { Id = Guid.NewGuid(), Name = "BBC One", Type = BaseItemKind.TvChannel };

        Assert.Equal("BBC One", Build(session, string.Empty).MediaChannel);
    }

    [Fact]
    public void Recording_UsesItsChannelName()
    {
        var session = CreateSession();
        session.NowPlayingItem = new BaseItemDto { Id = Guid.NewGuid(), Name = "News", Type = BaseItemKind.Video, ChannelName = "BBC One" };

        Assert.Equal("BBC One", Build(session, string.Empty).MediaChannel);
    }

    [Theory]
    [InlineData(EpisodeArtwork.Episode, "episode")]
    [InlineData(EpisodeArtwork.Season, "season")]
    [InlineData(EpisodeArtwork.Series, "series")]
    public void Episode_UsesConfiguredArtwork(EpisodeArtwork episodeArtwork, string expectedTag)
    {
        var session = CreateSession();
        session.NowPlayingItem = CreateEpisode(Guid.NewGuid());

        var state = PlayerStateBuilder.Build(_device, session, string.Empty, episodeArtwork, _ => "season");

        Assert.Equal(expectedTag, state.MediaImage?.Tag);
    }

    [Fact]
    public void Episode_FallsBackWhenConfiguredArtworkIsMissing()
    {
        var session = CreateSession();
        session.NowPlayingItem = CreateEpisode(Guid.NewGuid());

        var state = PlayerStateBuilder.Build(_device, session, string.Empty, EpisodeArtwork.Season, _ => null);

        Assert.Equal("series", state.MediaImage?.Tag);
    }

    [Fact]
    public void SupportedCommands_EnableVolumeShuffleAndRepeat()
    {
        var session = CreateSession();
        session.Capabilities = new ClientCapabilities
        {
            SupportedCommands = [GeneralCommandType.SetVolume, GeneralCommandType.SetShuffleQueue, GeneralCommandType.SetRepeatMode],
        };
        session.PlayState = new PlayerStateInfo { PlaybackOrder = PlaybackOrder.Shuffle, RepeatMode = RepeatMode.RepeatOne };

        var state = Build(session, string.Empty);

        Assert.True(state.VolumeSupported);
        Assert.True(state.Shuffle);
        Assert.Equal(PlayerRepeatMode.One, state.Repeat);
    }

    [Fact]
    public void UnsupportedCommands_HideVolumeShuffleAndRepeat()
    {
        var session = CreateSession();
        session.Capabilities = new ClientCapabilities { SupportedCommands = [] };
        session.PlayState = new PlayerStateInfo { PlaybackOrder = PlaybackOrder.Shuffle, RepeatMode = RepeatMode.RepeatAll };

        var state = Build(session, string.Empty);

        Assert.False(state.VolumeSupported);
        Assert.Null(state.Shuffle);
        Assert.Null(state.Repeat);
        Assert.Null(Build(null, string.Empty).VolumeSupported);
    }

    [Fact]
    public void MediaControl_EnablesPauseAndStop()
    {
        var session = CreateSession();
        var controller = Substitute.For<ISessionController>();
        controller.SupportsMediaControl.Returns(true);
        session.Capabilities = new ClientCapabilities { SupportsMediaControl = true };
        session.SessionControllers = [controller];

        var state = Build(session, string.Empty);

        Assert.True(state.Pausable);
        Assert.True(state.Stoppable);
    }

    [Fact]
    public void NoMediaControl_DisablesPauseAndStop()
    {
        var session = CreateSession();
        session.Capabilities = new ClientCapabilities { SupportsMediaControl = false };

        var state = Build(session, string.Empty);

        Assert.False(state.Pausable);
        Assert.False(state.Stoppable);
        Assert.Null(Build(null, string.Empty).Pausable);
    }

    [Fact]
    public void StampPosition_KeepsTimeWhileUnchanged()
    {
        var first = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var playing = new PlayerState { Status = PlayerStatus.Playing, MediaId = "item", MediaPosition = TimeSpan.FromSeconds(30) };

        var stamped = PlayerStateBuilder.StampPosition(playing, null, first);
        var again = PlayerStateBuilder.StampPosition(playing with { Volume = 20 }, stamped, first.AddSeconds(5));

        Assert.Equal(first, stamped.MediaPositionUpdatedAt);
        Assert.Equal(first, again.MediaPositionUpdatedAt);
    }

    [Fact]
    public void StampPosition_RestampsOnPositionStatusOrItemChange()
    {
        var first = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var later = first.AddSeconds(60);
        var paused = PlayerStateBuilder.StampPosition(
            new PlayerState { Status = PlayerStatus.Paused, MediaId = "item", MediaPosition = TimeSpan.FromSeconds(30) },
            null,
            first);

        Assert.Equal(later, PlayerStateBuilder.StampPosition(paused with { MediaPosition = TimeSpan.FromSeconds(31) }, paused, later).MediaPositionUpdatedAt);
        Assert.Equal(later, PlayerStateBuilder.StampPosition(paused with { Status = PlayerStatus.Playing }, paused, later).MediaPositionUpdatedAt);
        Assert.Equal(later, PlayerStateBuilder.StampPosition(paused with { MediaId = "other" }, paused, later).MediaPositionUpdatedAt);
    }

    [Fact]
    public void StampPosition_IsNullWithoutPosition()
    {
        var previous = new PlayerState { MediaPosition = TimeSpan.Zero, MediaPositionUpdatedAt = DateTimeOffset.UnixEpoch };

        Assert.Null(PlayerStateBuilder.StampPosition(new PlayerState { Status = PlayerStatus.Idle }, previous, DateTimeOffset.UtcNow).MediaPositionUpdatedAt);
    }

    private static PlayerState Build(SessionInfo? session, string serverUrl) =>
        PlayerStateBuilder.Build(_device, session, serverUrl, EpisodeArtwork.Episode, _ => null);

    private static BaseItemDto CreateEpisode(Guid id) => new()
    {
        Id = id,
        Name = "Pilot",
        Type = BaseItemKind.Episode,
        SeasonId = Guid.NewGuid(),
        SeriesId = Guid.NewGuid(),
        SeriesPrimaryImageTag = "series",
        ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "episode" },
    };

    private static SessionInfo CreateSession() =>
        new(Substitute.For<ISessionManager>(), NullLogger.Instance)
        {
            Id = "session",
            DeviceId = "device",
            Client = "Jellyfin Web",
            UserName = "alice",
        };
}
