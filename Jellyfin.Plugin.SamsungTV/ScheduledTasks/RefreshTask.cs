using Jellyfin.Plugin.SamsungTV.Services;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SamsungTV.ScheduledTasks;

/// <summary>
/// Keeps the channel list and stream health fresh, updates the guide, then works out the duplicates. Runs at startup
/// and every day at 5am.
/// </summary>
public class RefreshTask : IScheduledTask
{
    private static string? _lastLineup;

    private readonly SamsungService _service;
    private readonly LiveTvRegistrar _registrar;
    private readonly GuideRefresher _jellyfinGuide;
    private readonly ChannelStore _store;
    private readonly ILibraryManager _library;
    private readonly IConfigurationManager _config;
    private readonly ILogger<RefreshTask> _logger;

    public RefreshTask(
        SamsungService service,
        LiveTvRegistrar registrar,
        GuideRefresher jellyfinGuide,
        ChannelStore store,
        ILibraryManager library,
        IConfigurationManager config,
        ILogger<RefreshTask> logger)
    {
        _service = service;
        _registrar = registrar;
        _jellyfinGuide = jellyfinGuide;
        _store = store;
        _library = library;
        _config = config;
        _logger = logger;
    }

    public string Name => "Refresh Samsung TV channels and check streams";

    /// <summary>The task's key.</summary>
    public const string TaskKey = "SamsungTvRefresh";

    public string Key => TaskKey;

    public string Description =>
        "Fetches the Samsung TV channel list, checks that each channel is really streaming video, updates the guide and leaves out channels another tuner already has.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _registrar.Ensure();
        await _service.RefreshAsync(true, progress, cancellationToken).ConfigureAwait(false);
        _registrar.Ensure();

        // Before Jellyfin's guide refresh, which would delete them one at a time.
        await EndedProgrammes.ClearAsync(_library, _config, LiveTvRegistrar.PlaylistPath, _logger, m => Activity.Add(ActivityKind.Refresh, m), cancellationToken).ConfigureAwait(false);

        // Reload Jellyfin's guide when there is something new for it: a new guide, or a different set of channels.
        var cfg = Plugin.Instance!.Configuration;
        var lineup = string.Join(",", _store.GetVisible(cfg).Select(v => v.Channel.Key + "=" + v.Channel.Name));
        var changed = lineup != _lastLineup;
        _lastLineup = lineup;
        if (cfg.RefreshJellyfinGuide && (_service.GuideUpdated || changed || (cfg.PendingChannelChanges?.Length ?? 0) > 0))
        {
            _jellyfinGuide.Run();
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(5).Ticks
        };
    }
}
