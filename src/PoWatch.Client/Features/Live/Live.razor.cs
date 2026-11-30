using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoWatch.Client.Services;
using PoWatch.Shared.Models;
using PoWatch.Shared.Services;

namespace PoWatch.Client.Features.Live;

/// <summary>The Live page's state and behaviour; the markup is in Live.razor.</summary>
public sealed partial class Live
{
    /// <summary>Spreadsheet-style cell name: columns A–P, rows 1–9.</summary>
    private static string Cell(int index) => $"{(char)('A' + (index % 16))}{(index / 16) + 1}";

    private Guid _sessionId;
    private StatsQuery _query = StatsQuery.For("session");

    private ElementReference _slot;
    private ElementReference _grid;

    /// <summary>The account's panel order and hidden panels; every panel in the default order until loaded.</summary>
    private List<string> _order = [.. LivePanels.DefaultOrder];
    private List<string> _hidden = [];

    /// <summary>Set when the grid changed shape, so the camera is docked again over its (moved or new) slot.</summary>
    private bool _layoutChanged;
    private ElementReference _demoCanvas;
    private bool _demoEffects;
    private bool _effectsMounted;
    private bool _peopleHeat;
    private string _spaceMode = "motion";
    private ElementReference _fluidCanvas;
    private bool _fluidMounted;
    private int _pickedCell = -1;
    private bool _showBoxes = true;
    private bool _showFaces = true;
    private bool _showPose = true;
    private bool _privacyBlur;
    private bool _voiceAlerts;
    private bool _cameraExpanded;
    private string _narrationSearch = string.Empty;
    private string? _selectedRegularId;
    private IReadOnlyList<double> _occupancyTrend = [];
    private IReadOnlyList<double> _visitsTrend = [];
    private DotNetObjectReference<Live>? _self;
    private bool _starting;
    private bool _firstRun;
    private bool _wasRunning;
    private string? _error;
    private PresenceStatsDto? _presence;

    /// <summary>A still of the camera the Space heatmap sits on; refreshed with the stats, at most once a minute.</summary>
    private string? _spaceBackdrop;
    private DateTimeOffset _spaceBackdropAt;

    /// <summary>No picture behind the heat while the preview is blurred, in the demo, or before the camera runs.</summary>
    private string? SpaceBackdrop => _privacyBlur || !Sensing.IsRunning || Sensing.Live.Demo ? null : _spaceBackdrop;
    private SpaceStatsDto? _space;
    private PatternStatsDto? _patterns;
    private ObjectStatsDto? _objects;
    private CancellationTokenSource? _refresh;
    private DateTimeOffset _lastRender;
    private DateTimeOffset _lastPush;

    /// <summary>How long a scene can go without a new caption before the feed is dimmed as still.</summary>
    private static readonly TimeSpan StillAfter = TimeSpan.FromSeconds(20);

    private bool _feedStill;

    [SupplyParameterFromQuery(Name = "start")] public string? StartMode { get; set; }

    /// <summary>A session to open straight away (the Journal links each of its sessions here).</summary>
    /// <remarks>Text, not a Guid: a mistyped link must not take the page down.</remarks>
    [SupplyParameterFromQuery(Name = "session")] public string? SessionParameter { get; set; }

    /// <summary>Set when ?session= named no session of yours; the page shows the latest instead.</summary>
    private bool _sessionMissing;
    private string? _checkedParameter;

    private string WindowLabel => _sessionId == Guid.Empty
        ? "No session yet: press Start"
        : $"{(Sensing.IsRunning && Sensing.Live.Session?.Id == _sessionId ? "Recording" : "Last")} session {SessionDto.Tag(_sessionId)} · {Place}";

    /// <summary>"America/New_York" as "New York": the clock the times are in.</summary>
    private static readonly string Place = TimeZoneInfo.Local.Id.Split('/')[^1].Replace('_', ' ');

    private LiveSensingState L => Sensing.Live;

    protected override void OnInitialized()
    {
        _wasRunning = Sensing.IsRunning;
        Sensing.Changed += OnSensingChanged;
        Feed.Changed += OnStatsChanged;
        LiveHeader.Changed += OnLiveHeaderChanged;
        SyncHeader();
        _ = Feed.EnsureConnectedAsync();
        _refresh = new CancellationTokenSource();
        _ = RefreshLoopAsync(_refresh.Token);
        _ = LoadLayoutAsync();
    }

    private void OnLiveHeaderChanged() => InvokeAsync(StateHasChanged);

    private void SyncHeader() => LiveHeader.Update(
        WindowLabel,
        _order,
        _hidden,
        IsDefaultLayout,
        ShowAllAsync,
        HideAllAsync,
        SetHiddenAsync,
        StepAsync,
        ResetLayoutAsync);

    /// <summary>A Journal link (?session=) opens that session; otherwise the page follows the recording one.</summary>
    protected override async Task OnParametersSetAsync()
    {
        if (SessionParameter == _checkedParameter) return;
        _checkedParameter = SessionParameter;
        _sessionMissing = false;
        if (SessionParameter is null) return;

        // Only a session the server knows as yours: anything else says so and keeps the latest.
        if (!Guid.TryParse(SessionParameter, out var id) || await Api.GetSessionAsync(id) is not { } session)
        {
            _sessionMissing = true;
            return;
        }
        if (session.Id == _sessionId) return;
        _sessionId = session.Id;
        Apply();
        // Key metrics and the census follow the session too (the stat panels reload themselves).
        _ = RefreshStatsAsync();
    }

    private void Apply()
    {
        _query = StatsQuery.For("session", _sessionId == Guid.Empty ? null : _sessionId);
        LiveHeader.UpdateWindowLabel(WindowLabel);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var showEffects = _demoEffects && (!Sensing.IsRunning || L.Demo);
        if (showEffects != _effectsMounted)
        {
            _effectsMounted = showEffects;
            if (showEffects) await JS.TryInvokeVoidAsync("powatchDemo.mount", _demoCanvas);
            else await JS.TryInvokeVoidAsync("powatchDemo.release");
        }
        var wantFluid = _spaceMode is "thermal" or "fluid";
        if (wantFluid != _fluidMounted)
        {
            _fluidMounted = wantFluid;
            if (wantFluid) await JS.TryInvokeVoidAsync("powatchFluid.mount", _fluidCanvas, _spaceMode);
            else await JS.TryInvokeVoidAsync("powatchFluid.release");
        }
        else if (wantFluid)
        {
            await JS.TryInvokeVoidAsync("powatchFluid.update", L.Heat.Select(v => (double)v).ToArray(), _spaceMode);
        }

        if (firstRender)
        {
            _self = DotNetObjectReference.Create(this);
            await JS.TryInvokeVoidAsync("powatchFeed.watchReturn", _self, 300);
            await JS.TryInvokeVoidAsync("powatchLayout.attach", _grid, _self);
            await DockFeedAsync();
        }
        else if (_layoutChanged)
        {
            _layoutChanged = false;
            await DockFeedAsync();
        }

        // ?start=camera|demo (header Start, or a typed URL) works whether or not Live was already open.
        if (StartMode is not { } mode || Sensing.IsRunning || _starting) return;
        Navigation.NavigateTo("", replace: true);
        await StartAsync(demo: mode == "demo");
    }

    private void ToggleDemoEffects() => _demoEffects = !_demoEffects;

    private async Task SetSpaceModeAsync(string mode)
    {
        _spaceMode = mode;
        _peopleHeat = mode == "people";
        if (mode is "thermal" or "fluid" && _fluidMounted)
            await JS.TryInvokeVoidAsync("powatchFluid.update", L.Heat.Select(v => (double)v).ToArray(), mode);
    }

    private static string OnOff(bool on) => on ? "ON" : "OFF";

    private async Task ToggleVoiceAlertsAsync()
    {
        _voiceAlerts = !_voiceAlerts;
        await JS.TryInvokeVoidAsync("powatchTts.setEnabled", _voiceAlerts);
    }

    private void PickSpaceCell(int index) => _pickedCell = _pickedCell == index ? -1 : index;

    private void TogglePause() => Sensing.SetPaused(!Sensing.Paused);

    private async Task ToggleFaceOverlayAsync()
    {
        _showFaces = !_showFaces;
        await JS.TryInvokeVoidAsync("powatchFaces.setVisible", _showFaces);
    }

    private async Task TogglePoseOverlayAsync()
    {
        _showPose = !_showPose;
        await JS.TryInvokeVoidAsync("powatchBodies.setVisible", _showPose);
    }

    private async Task ToggleCameraExpandAsync()
    {
        _cameraExpanded = !_cameraExpanded;
        _layoutChanged = true;
        await InvokeAsync(StateHasChanged);
    }

    private void OnNarrationSearchChanged(string query) => _narrationSearch = query;

    private void PickWord(string word) =>
        _narrationSearch = string.Equals(_narrationSearch, word, StringComparison.OrdinalIgnoreCase) ? string.Empty : word;

    private void SelectRegular(RegularDto? regular)
    {
        if (regular is null || _selectedRegularId == regular.Id)
        {
            _selectedRegularId = null;
            _narrationSearch = string.Empty;
        }
        else
        {
            _selectedRegularId = regular.Id;
            _narrationSearch = regular.DisplayName;
        }
    }

    private async Task StartAsync(bool demo)
    {
        _starting = true;
        _error = null;
        try
        {
            _error = await Sensing.StartAsync(demo);
        }
        finally
        {
            _starting = false;
        }
    }

    private void OnSensingChanged()
    {
        // Started or stopped, from here or the header: dock or undock the camera and recount.
        if (Sensing.IsRunning != _wasRunning)
        {
            _wasRunning = Sensing.IsRunning;
            // The page is the recording session; once it stops it stays on screen as the latest.
            if (Sensing.Live.Session is { } running && running.Id != _sessionId)
            {
                _sessionId = running.Id;
                Apply();
            }
            else
            {
                LiveHeader.UpdateWindowLabel(WindowLabel);
            }

            InvokeAsync(async () =>
            {
                await DockFeedAsync();
                await RefreshStatsAsync();
            });
            return;
        }

        // Sensing fires several times a second; four renders a second is plenty for the eye.
        var now = DateTimeOffset.UtcNow;
        if (now - _lastRender < TimeSpan.FromMilliseconds(250)) return;
        _lastRender = now;
        // Nothing new has been seen for a while: dim the feed so the captions stay readable. The video
        // lives in the layout, so the class goes on it through the dock's own script.
        var still = Sensing.IsRunning && L.LastCaptionUtc is { } captionAt && now - captionAt > StillAfter;
        if (still != _feedStill)
        {
            _feedStill = still;
            _ = JS.TryInvokeVoidAsync("powatchFeed.still", still);
        }
        InvokeAsync(StateHasChanged);
    }

    private void OnStatsChanged(StatsChangedDto change)
    {
        if (DateTimeOffset.UtcNow - _lastPush < TimeSpan.FromSeconds(5)) return;
        _lastPush = DateTimeOffset.UtcNow;
        _query = _query with { Stamp = _query.Stamp + 1 };
        _ = RefreshStatsAsync();
    }

    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        var latest = await Api.ListSessionsAsync(1, ct);
        _firstRun = latest.Count == 0;
        if (_sessionId == Guid.Empty)
        {
            _sessionId = Sensing.Live.Session?.Id ?? (latest.Count > 0 ? latest[0].Id : Guid.Empty);
            Apply();
        }

        // Leaving or reloading the page ends a recording (the outbox's page-exit guard); coming back
        // shows its recap, as Stop would have, unless that card was already dismissed here.
        if (!Sensing.IsRunning && Sensing.Recap is null && latest.Count > 0 && latest[0] is { EndedUtc: { } ended } last
            && DateTimeOffset.UtcNow - ended < TimeSpan.FromMinutes(2)
            && await JS.TryInvokeAsync<string>("localStorage.getItem", PoWatch.Client.Layout.Components.AwayCard.DismissedKey) != last.Id.ToString())
        {
            Sensing.Recap = new SessionRecap(last, null);
        }

        await RefreshStatsAsync();
        // Push (StatsFeed) refreshes as data lands; this slow timer only covers a dropped hub.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await RefreshStatsAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failed refresh must not end the fallback timer.
                    Console.Error.WriteLine($"Stats refresh failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Page closed.
        }
    }

    /// <summary>Presence and classes follow the range; the edges and "vs usual" are always about today.</summary>
    private async Task RefreshStatsAsync()
    {
        var query = _query;
        if (query.IsEmpty) return;
        var today = StatsQuery.For("today");
        var presence = Api.GetPresenceAsync(query);
        var space = Api.GetSpaceAsync(today);
        var patterns = Api.GetPatternsAsync(today);
        var objects = Api.GetObjectsAsync(query);
        await Task.WhenAll(presence, space, patterns, objects);
        if (Sensing.IsRunning && !Sensing.Live.Demo && DateTimeOffset.UtcNow - _spaceBackdropAt >= TimeSpan.FromMinutes(1))
        {
            _spaceBackdropAt = DateTimeOffset.UtcNow;
            _spaceBackdrop = await JS.TryInvokeAsync<string>("powatchFeed.frame", 320) ?? _spaceBackdrop;
        }
        // A newer range owns the panels now.
        if (query.Range != _query.Range || query.SessionId != _query.SessionId || query.Date != _query.Date) return;
        (_presence, _space, _patterns, _objects) = (presence.Result, space.Result, patterns.Result, objects.Result);
        // Derived once per refresh, not once per render.
        _occupancyTrend = _presence?.Series.Select(p => p.Occupancy).TakeLast(120).ToList() ?? [];
        _visitsTrend = _presence?.Series.Select(p => (double)p.Visits).TakeLast(120).ToList() ?? [];
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>The tab was hidden for five minutes or more: show what happened meanwhile.</summary>
    [JSInvokable]
    public async Task OnReturned(int secondsAway)
    {
        if (!Sensing.IsRunning || Sensing.Live.Session is not { } session) return;
        var refreshed = await Api.ListSessionsAsync(5);
        Sensing.Recap = new SessionRecap(refreshed.FirstOrDefault(s => s.Id == session.Id) ?? session, TimeSpan.FromSeconds(secondsAway));
    }

    /// <summary>The camera panel can be hidden; the camera keeps sensing, only the picture goes away.</summary>
    private async Task DockFeedAsync()
    {
        if (_hidden.Contains(LivePanels.Camera)) await JS.TryInvokeVoidAsync("powatchFeed.undock");
        else await Sensing.DockFeedAsync(_slot);
    }

    private List<string> VisiblePanels => [.. _order.Where(id => !_hidden.Contains(id))];

    private bool IsDefaultLayout => _hidden.Count == 0 && _order.SequenceEqual(LivePanels.DefaultOrder);

    private async Task LoadLayoutAsync()
    {
        if (await Api.GetLiveLayoutAsync() is not { } layout) return;
        ApplyLayout(layout);
        await InvokeAsync(StateHasChanged);
    }

    private void ApplyLayout(LiveLayoutDto layout)
    {
        _order = LivePanels.Normalize(layout.Order);
        _hidden = LivePanels.CleanHidden(layout.Hidden);
        _layoutChanged = true;
        SyncHeader();
    }

    /// <summary>Shows the change at once, then saves it to the account; a failed save says so and keeps the change on screen.</summary>
    private async Task SaveLayoutAsync(IEnumerable<string> order, IEnumerable<string> hidden)
    {
        var layout = new LiveLayoutDto { Order = LivePanels.Normalize(order), Hidden = LivePanels.CleanHidden(hidden) };
        ApplyLayout(layout);
        StateHasChanged();
        if (await Api.SaveLiveLayoutAsync(layout) is null)
            _error = "The panel layout could not be saved; it will reset when the page reloads.";
    }

    private Task SetHiddenAsync(string id, bool hide) =>
        SaveLayoutAsync(_order, hide ? [.. _hidden, id] : _hidden.Where(h => h != id));

    private Task ShowAllAsync() => SaveLayoutAsync(_order, []);

    private Task HideAllAsync() => SaveLayoutAsync(_order, LivePanels.DefaultOrder);

    private Task ResetLayoutAsync() => SaveLayoutAsync(LivePanels.DefaultOrder, []);

    private Task StepAsync(string id, int by) => SaveLayoutAsync(LivePanels.Step(_order, id, by), _hidden);

    /// <summary>A panel dropped on another (live-layout.js): it takes that panel's place, the ones between shift along.</summary>
    [JSInvokable]
    public Task MovePanel(string id, string target) =>
        InvokeAsync(() => SaveLayoutAsync(LivePanels.Move(_order, id, target), _hidden));

    private static string Pct(double value) => DisplayText.Fraction(value);

    public async ValueTask DisposeAsync()
    {
        await JS.TryInvokeVoidAsync("powatchDemo.release");
        await JS.TryInvokeVoidAsync("powatchFluid.release");
        Sensing.Changed -= OnSensingChanged;
        Feed.Changed -= OnStatsChanged;
        LiveHeader.Changed -= OnLiveHeaderChanged;
        LiveHeader.Clear();
        await JS.TryInvokeVoidAsync("powatchFeed.undock");
        await JS.TryInvokeVoidAsync("powatchFeed.unwatchReturn");
        await JS.TryInvokeVoidAsync("powatchLayout.detach");
        _self?.Dispose();
        if (_refresh is not null)
        {
            await _refresh.CancelAsync();
            _refresh.Dispose();
        }
    }
}
