using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.Mqtt.Configuration;
using Jellyfin.Plugin.Mqtt.Integrations;
using Jellyfin.Plugin.Mqtt.Mqtt;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mqtt.Players;

/// <summary>
/// Tracks the exposed Jellyfin devices and their sessions, hands their state to the enabled
/// integrations, and executes the commands the integrations receive.
/// </summary>
public sealed class PlayerBridgeService : IHostedService, IDisposable
{
    private static readonly TimeSpan _refreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _positionInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _cleanupWindow = TimeSpan.FromSeconds(10);

    private readonly MqttConnection _connection;
    private readonly IReadOnlyList<IPlayerIntegration> _integrations;
    private readonly ArtworkLoader _artwork;
    private readonly ISessionManager _sessionManager;
    private readonly IDeviceManager _deviceManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly ILogger<PlayerBridgeService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    // Guarded by _lock.
    private readonly Dictionary<string, ExposedDevice> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PublishedState> _published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PlayerState> _built = new(StringComparer.Ordinal);
    private IntegrationContext? _context;
    private IReadOnlyList<IPlayerIntegration> _enabled = [];
    private HashSet<Guid> _allowedUsers = [];
    private HashSet<string> _exposedDevices = [];

    private Timer? _timer;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayerBridgeService"/> class.
    /// </summary>
    /// <param name="connection">The MQTT connection.</param>
    /// <param name="integrations">The available integrations.</param>
    /// <param name="artwork">The artwork loader.</param>
    /// <param name="sessionManager">The session manager.</param>
    /// <param name="deviceManager">The device manager.</param>
    /// <param name="applicationHost">The server application host.</param>
    /// <param name="logger">The logger.</param>
    public PlayerBridgeService(
        MqttConnection connection,
        IEnumerable<IPlayerIntegration> integrations,
        ArtworkLoader artwork,
        ISessionManager sessionManager,
        IDeviceManager deviceManager,
        IServerApplicationHost applicationHost,
        ILogger<PlayerBridgeService> logger)
    {
        _connection = connection;
        _integrations = integrations.ToList();
        _artwork = artwork;
        _sessionManager = sessionManager;
        _deviceManager = deviceManager;
        _applicationHost = applicationHost;
        _logger = logger;
    }

    private CancellationToken Token => _stopping.Token;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin is not initialized");

        _connection.Connected = OnConnectedAsync;
        _connection.MessageReceived = OnMessageAsync;

        _sessionManager.SessionStarted += OnSessionEvent;
        _sessionManager.SessionEnded += OnSessionEvent;
        _sessionManager.CapabilitiesChanged += OnSessionEvent;
        _sessionManager.PlaybackStart += OnPlaybackEvent;
        _sessionManager.PlaybackProgress += OnPlaybackEvent;
        _sessionManager.PlaybackStopped += OnPlaybackEvent;
        plugin.ConfigurationChanged += OnConfigurationChanged;

        await ApplyConfigurationAsync(plugin.Configuration).ConfigureAwait(false);
        _timer = new Timer(_ => Run(SyncAsync), null, _refreshInterval, _refreshInterval);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        _sessionManager.SessionStarted -= OnSessionEvent;
        _sessionManager.SessionEnded -= OnSessionEvent;
        _sessionManager.CapabilitiesChanged -= OnSessionEvent;
        _sessionManager.PlaybackStart -= OnPlaybackEvent;
        _sessionManager.PlaybackProgress -= OnPlaybackEvent;
        _sessionManager.PlaybackStopped -= OnPlaybackEvent;

        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
            _timer = null;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _connection.StopAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
        _lock.Dispose();
        _stopping.Dispose();
    }

    private static bool ConnectionChanged(PluginConfiguration a, PluginConfiguration b) =>
        !string.Equals(a.BrokerHost, b.BrokerHost, StringComparison.Ordinal)
        || a.BrokerPort != b.BrokerPort
        || a.UseTls != b.UseTls
        || a.AllowUntrustedCertificates != b.AllowUntrustedCertificates
        || !string.Equals(a.Username, b.Username, StringComparison.Ordinal)
        || !string.Equals(a.Password, b.Password, StringComparison.Ordinal)
        || !string.Equals(a.ClientId, b.ClientId, StringComparison.Ordinal)
        || !string.Equals(a.BaseTopic, b.BaseTopic, StringComparison.Ordinal)
        || !string.Equals(a.DiscoveryPrefix, b.DiscoveryPrefix, StringComparison.Ordinal)
        || !a.EnabledIntegrations.SequenceEqual(b.EnabledIntegrations, StringComparer.Ordinal);

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e)
    {
        if (e is PluginConfiguration config)
        {
            Run(() => ApplyConfigurationAsync(config));
        }
    }

    private void OnSessionEvent(object? sender, SessionEventArgs e) => QueueRefresh(e.SessionInfo?.DeviceId);

    private void OnPlaybackEvent(object? sender, PlaybackProgressEventArgs e) => QueueRefresh(e.Session?.DeviceId);

    private void QueueRefresh(string? deviceId)
    {
        if (!string.IsNullOrEmpty(deviceId))
        {
            Run(() => RefreshDeviceAsync(deviceId));
        }
    }

    private void Run(Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (Token.IsCancellationRequested)
            {
            }
#pragma warning disable CA1031 // Background work must never crash the server.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogError(ex, "MQTT bridge update failed");
            }
        });
    }

    private async Task ApplyConfigurationAsync(PluginConfiguration config)
    {
        bool reconnect;
        IntegrationContext context;
        await _lock.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            var previous = _context?.Configuration;
            reconnect = previous is null || ConnectionChanged(previous, config);

            if (reconnect && previous is not null && _connection.IsConnected)
            {
                // Topics or integrations may change, so withdraw everything published under the previous settings.
                foreach (var device in _devices.Values)
                {
                    await WithdrawAsync(device.Key).ConfigureAwait(false);
                }
            }

            context = _context = new IntegrationContext(_connection, new BridgeTopics(config.BaseTopic, _applicationHost.SystemId), config);
            _enabled = _integrations.Where(i => config.EnabledIntegrations.Contains(i.Id, StringComparer.Ordinal)).ToList();
            foreach (var unknown in config.EnabledIntegrations.Where(id => _integrations.All(i => i.Id != id)))
            {
                _logger.LogWarning("Unknown integration {Integration} in configuration", unknown);
            }

            _allowedUsers = config.AllowedUserIds
                .Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .ToHashSet();
            _exposedDevices = config.ExposedDeviceIds.ToHashSet(StringComparer.Ordinal);

            if (reconnect)
            {
                _devices.Clear();
                _published.Clear();
            }
        }
        finally
        {
            _lock.Release();
        }

        if (reconnect)
        {
            // Outside the lock: stopping waits on the connection loop, which may be waiting on the lock.
            await _connection.StartAsync(config, context.Topics.StatusTopic).ConfigureAwait(false);
        }
        else
        {
            await SyncAsync().ConfigureAwait(false);
        }
    }

    private async Task OnConnectedAsync()
    {
        List<string> cleanupFilters;
        await _lock.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            var context = _context!;
            foreach (var filter in _enabled.SelectMany(i => i.GetSubscriptions(context)).Distinct(StringComparer.Ordinal))
            {
                await _connection.SubscribeAsync(filter, Token).ConfigureAwait(false);
            }

            _devices.Clear();
            _published.Clear();
            await SyncLockedAsync().ConfigureAwait(false);

            // Retained messages of players that are no longer exposed come back on these
            // subscriptions, and get cleared by their integration while the window is open.
            cleanupFilters = _enabled.SelectMany(i => i.GetCleanupFilters(context)).Distinct(StringComparer.Ordinal).ToList();
            foreach (var filter in cleanupFilters)
            {
                await _connection.SubscribeAsync(filter, Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _lock.Release();
        }

        Run(async () =>
        {
            await Task.Delay(_cleanupWindow, Token).ConfigureAwait(false);
            foreach (var filter in cleanupFilters)
            {
                await _connection.UnsubscribeAsync(filter, Token).ConfigureAwait(false);
            }
        });
    }

    private async Task OnMessageAsync(string topic, string payload)
    {
        await _lock.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            var context = _context!;
            var exposedKeys = _devices.Values.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var integration in _enabled)
            {
                PlayerCommands? received;
                try
                {
                    received = await integration.HandleMessageAsync(context, topic, payload, exposedKeys, Token).ConfigureAwait(false);
                }
                catch (FormatException ex)
                {
                    _logger.LogWarning("Invalid command on {Topic}: {Message}", topic, ex.Message);
                    return;
                }

                if (received is not null)
                {
                    await ExecuteLockedAsync(received).ConfigureAwait(false);
                    return;
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ExecuteLockedAsync(PlayerCommands received)
    {
        var device = _devices.Values.FirstOrDefault(d => string.Equals(d.Key, received.DeviceKey, StringComparison.Ordinal));
        if (device is null)
        {
            _logger.LogDebug("Ignoring command for unknown player {Key}", received.DeviceKey);
            return;
        }

        var session = FindSession(device.DeviceId);
        if (session is null)
        {
            _logger.LogInformation("Ignoring command for {Device}: no active session", device.Name);
            return;
        }

        foreach (var command in received.Commands)
        {
            try
            {
                await PlayerCommandExecutor.ExecuteAsync(_sessionManager, session.Id, command, Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A client refusing a command must not break the bridge.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _logger.LogWarning(ex, "Command {Command} for {Device} failed", command.Kind, device.Name);
            }
        }
    }

    private async Task SyncAsync()
    {
        await _lock.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            await SyncLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task RefreshDeviceAsync(string deviceId)
    {
        await _lock.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            if (_devices.TryGetValue(deviceId, out var device))
            {
                await PublishStateLockedAsync(device).ConfigureAwait(false);
            }
            else if (IsExposed(deviceId, _sessionManager.Sessions.Where(s => s.DeviceId == deviceId).Select(s => s.UserId)))
            {
                // An exposed device not seen yet.
                await SyncLockedAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SyncLockedAsync()
    {
        if (!_connection.IsConnected)
        {
            return;
        }

        var context = _context!;
        var current = ComputeDevices();

        foreach (var removed in _devices.Values.Where(d => !current.ContainsKey(d.DeviceId)).ToList())
        {
            _logger.LogInformation("No longer exposing {Device}", removed.Name);
            await WithdrawAsync(removed.Key).ConfigureAwait(false);
            _devices.Remove(removed.DeviceId);
            _published.Remove(removed.DeviceId);
            _built.Remove(removed.DeviceId);
        }

        foreach (var device in current.Values)
        {
            if (!_devices.TryGetValue(device.DeviceId, out var known) || known != device)
            {
                if (known is null)
                {
                    _logger.LogInformation("Exposing {Device} ({App})", device.Name, device.AppName);
                }

                foreach (var integration in _enabled)
                {
                    await integration.PublishDeviceAsync(context, device, Token).ConfigureAwait(false);
                }

                _devices[device.DeviceId] = device;
            }

            await PublishStateLockedAsync(device).ConfigureAwait(false);
        }
    }

    private async Task WithdrawAsync(string key)
    {
        foreach (var integration in _enabled)
        {
            await integration.RemoveDeviceAsync(_context!, key, Token).ConfigureAwait(false);
        }
    }

    private async Task PublishStateLockedAsync(ExposedDevice device)
    {
        var config = _context!.Configuration;
        var now = DateTime.UtcNow;
        var state = PlayerStateBuilder.Build(device, FindSession(device.DeviceId), config.ServerUrl, config.EpisodeArtwork, _artwork.GetPrimaryImageTag);

        // Every build is remembered, published or not, so the position time is when it was first seen.
        _built.TryGetValue(device.DeviceId, out var built);
        state = PlayerStateBuilder.StampPosition(state, built, new DateTimeOffset(now));
        _built[device.DeviceId] = state;

        _published.TryGetValue(device.DeviceId, out var previous);
        if (previous is not null)
        {
            // Position-only changes are throttled; anything else goes out immediately.
            var positionOnly = WithoutPosition(previous.State) == WithoutPosition(state);
            if (positionOnly && (previous.State == state || now - previous.At < _positionInterval))
            {
                return;
            }
        }

        var image = state.MediaImage;
        var update = new PlayerUpdate(
            device,
            state,
            previous is null || previous.State.MediaImage != image,
            ct => image is null ? Task.FromResult<byte[]?>(null) : _artwork.LoadAsync(image, ct));
        foreach (var integration in _enabled)
        {
            await integration.PublishStateAsync(_context, update, Token).ConfigureAwait(false);
        }

        _published[device.DeviceId] = new PublishedState(state, now);
    }

    private Dictionary<string, ExposedDevice> ComputeDevices()
    {
        var devices = new Dictionary<string, ExposedDevice>(StringComparer.Ordinal);
        foreach (var userId in _allowedUsers)
        {
            foreach (var info in _deviceManager.GetDeviceInfos(new DeviceQuery { UserId = userId }).Items)
            {
                if (string.IsNullOrEmpty(info.Id) || !_exposedDevices.Contains(info.Id) || devices.ContainsKey(info.Id))
                {
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(info.CustomName) ? info.Name : info.CustomName;
                devices[info.Id] = new ExposedDevice(info.Id, BridgeTopics.DeviceKey(info.Id), name ?? info.Id, info.AppName, info.AppVersion);
            }
        }

        // Sessions not backed by a stored device, if any.
        foreach (var session in _sessionManager.Sessions)
        {
            if (!string.IsNullOrEmpty(session.DeviceId)
                && !devices.ContainsKey(session.DeviceId)
                && IsExposed(session.DeviceId, [session.UserId]))
            {
                devices[session.DeviceId] = new ExposedDevice(
                    session.DeviceId,
                    BridgeTopics.DeviceKey(session.DeviceId),
                    session.DeviceName ?? session.DeviceId,
                    session.Client,
                    session.ApplicationVersion);
            }
        }

        foreach (var device in devices.Values.ToList())
        {
            devices[device.DeviceId] = device with { Kind = DetectKind(device) };
        }

        return devices;
    }

    private PlayerDeviceKind DetectKind(ExposedDevice device)
    {
        var session = FindSession(device.DeviceId);

        // Without a session the media types are unknown: keep the last kind, so the announcement does not flap.
        if (session is null
            && _devices.TryGetValue(device.DeviceId, out var known)
            && string.Equals(known.AppName, device.AppName, StringComparison.Ordinal))
        {
            return known.Kind;
        }

        return PlayerDeviceKinds.Detect(device.AppName, session?.PlayableMediaTypes);
    }

    private bool IsExposed(string deviceId, IEnumerable<Guid> userIds) =>
        _exposedDevices.Contains(deviceId) && userIds.Any(_allowedUsers.Contains);

    private SessionInfo? FindSession(string deviceId) =>
        _sessionManager.Sessions
            .Where(s => s.DeviceId == deviceId && _allowedUsers.Contains(s.UserId))
            .OrderByDescending(s => s.NowPlayingItem is not null)
            .ThenByDescending(s => s.LastActivityDate)
            .FirstOrDefault();

    private static PlayerState WithoutPosition(PlayerState state) => state with { MediaPosition = null, MediaPositionUpdatedAt = null };

    private sealed record PublishedState(PlayerState State, DateTime At);
}
