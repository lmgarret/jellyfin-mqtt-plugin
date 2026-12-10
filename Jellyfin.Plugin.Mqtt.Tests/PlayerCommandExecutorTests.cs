using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Mqtt.Players;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Mqtt.Tests;

public class PlayerCommandExecutorTests
{
    private readonly ISessionManager _sessionManager = Substitute.For<ISessionManager>();

    [Theory]
    [InlineData(PlayerCommandKind.Play, PlaystateCommand.Unpause)]
    [InlineData(PlayerCommandKind.Pause, PlaystateCommand.Pause)]
    [InlineData(PlayerCommandKind.PlayPause, PlaystateCommand.PlayPause)]
    [InlineData(PlayerCommandKind.Stop, PlaystateCommand.Stop)]
    [InlineData(PlayerCommandKind.Next, PlaystateCommand.NextTrack)]
    [InlineData(PlayerCommandKind.Previous, PlaystateCommand.PreviousTrack)]
    public async Task PlaystateCommands_AreForwardedAsServer(PlayerCommandKind kind, PlaystateCommand expected)
    {
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(kind), CancellationToken.None);

        await _sessionManager.Received(1).SendPlaystateCommand(null, "session", Arg.Is<PlaystateRequest>(r => r.Command == expected), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Seek_ConvertsSecondsToTicks()
    {
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(PlayerCommandKind.Seek, 12.5), CancellationToken.None);

        await _sessionManager.Received(1).SendPlaystateCommand(
            null,
            "session",
            Arg.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Seek && r.SeekPositionTicks == TimeSpan.FromSeconds(12.5).Ticks),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VolumeAndMute_AreGeneralCommands()
    {
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(PlayerCommandKind.SetVolume, 140), CancellationToken.None);
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(PlayerCommandKind.SetMute, 0), CancellationToken.None);

        await _sessionManager.Received(1).SendGeneralCommand(
            null,
            "session",
            Arg.Is<GeneralCommand>(c => c.Name == GeneralCommandType.SetVolume && c.Arguments["Volume"] == "100"),
            Arg.Any<CancellationToken>());
        await _sessionManager.Received(1).SendGeneralCommand(
            null,
            "session",
            Arg.Is<GeneralCommand>(c => c.Name == GeneralCommandType.Unmute),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ShuffleRepeatAndMessage_AreGeneralCommands()
    {
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(PlayerCommandKind.SetShuffle, 1), CancellationToken.None);
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(PlayerCommandKind.SetRepeat, (int)PlayerRepeatMode.All), CancellationToken.None);
        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", new PlayerCommand(PlayerCommandKind.DisplayMessage, Text: "Doorbell"), CancellationToken.None);

        await _sessionManager.Received(1).SendGeneralCommand(
            null,
            "session",
            Arg.Is<GeneralCommand>(c => c.Name == GeneralCommandType.SetShuffleQueue && c.Arguments["ShuffleMode"] == "Shuffle"),
            Arg.Any<CancellationToken>());
        await _sessionManager.Received(1).SendGeneralCommand(
            null,
            "session",
            Arg.Is<GeneralCommand>(c => c.Name == GeneralCommandType.SetRepeatMode && c.Arguments["RepeatMode"] == "RepeatAll"),
            Arg.Any<CancellationToken>());
        await _sessionManager.Received(1).SendGeneralCommand(
            null,
            "session",
            Arg.Is<GeneralCommand>(c => c.Name == GeneralCommandType.DisplayMessage && c.Arguments["Text"] == "Doorbell" && c.Arguments.ContainsKey("TimeoutMs")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlayMedia_PlaysTheItemNow()
    {
        var id = Guid.NewGuid();

        await PlayerCommandExecutor.ExecuteAsync(_sessionManager, "session", PlayerCommand.PlayMedia(id.ToString()), CancellationToken.None);

        await _sessionManager.Received(1).SendPlayCommand(
            null,
            "session",
            Arg.Is<PlayRequest>(r => r.PlayCommand == PlayCommand.PlayNow && r.ItemIds.Length == 1 && r.ItemIds[0] == id),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("0b1c3f5e8a2d4e6f9a1b2c3d4e5f6a7b")]
    [InlineData("0b1c3f5e-8a2d-4e6f-9a1b-2c3d4e5f6a7b")]
    [InlineData(" 0B1C3F5E8A2D4E6F9A1B2C3D4E5F6A7B ")]
    public void PlayMedia_NormalizesTheItemId(string itemId)
    {
        Assert.Equal("0b1c3f5e8a2d4e6f9a1b2c3d4e5f6a7b", PlayerCommand.PlayMedia(itemId).Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://example/song.mp3")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void PlayMedia_RejectsInvalidIds(string? itemId)
    {
        Assert.Throws<FormatException>(() => PlayerCommand.PlayMedia(itemId));
    }
}
