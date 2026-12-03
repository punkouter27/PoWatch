namespace PoWatch.Shared.Autonomy;

/// <summary>Sub-widget candidate inside a Live 3x3 panel cell (Item 6).</summary>
public readonly record struct PanelWidgetSalience(
    string Selector,
    double BasePriority,
    double LiveDelta,
    bool ActiveAlert);

/// <summary>
/// Item 6: Live 3x3 Panel Salience &amp; Viewport-Fit Utility Selector (40 us cap).
/// Re-orders a panel's drop-priority selectors by live activity salience while applying 5 s
/// visibility-lock hysteresis so panels adapt to tight 3x3 cells with zero scroll or flicker.
/// </summary>
public sealed class PanelSalienceSelector
{
    public const string ModuleId = "06.PanelSalienceSelector";
    public const double BudgetCapUs = 40.0;
    public const double VisibilityLockSeconds = 5.0;

    private readonly Dictionary<string, (IReadOnlyList<string> DropOrder, double LockedUntilSec)> _locks = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns selectors ordered from LEAST valuable (hide first) to MOST valuable (keep longest).
    /// Respects a 5-second lock per panel unless an active alert promotes a widget immediately.
    /// </summary>
    public IReadOnlyList<string> ComputeDropOrder(
        string panelId,
        double nowSeconds,
        IReadOnlyList<PanelWidgetSalience> widgets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(panelId);
        ArgumentNullException.ThrowIfNull(widgets);
        if (widgets.Count == 0) return [];

        var hasAlert = false;
        for (var i = 0; i < widgets.Count; i++)
        {
            if (widgets[i].ActiveAlert)
            {
                hasAlert = true;
                break;
            }
        }

        if (!hasAlert && _locks.TryGetValue(panelId, out var locked) && nowSeconds < locked.LockedUntilSec)
        {
            return locked.DropOrder;
        }

        var scored = new (string Selector, double Utility, int Index)[widgets.Count];
        for (var i = 0; i < widgets.Count; i++)
        {
            var w = widgets[i];
            var utility = (0.50 * Math.Clamp(w.BasePriority, 0.0, 1.0))
                + (0.35 * Math.Clamp(w.LiveDelta, 0.0, 1.0))
                + (w.ActiveAlert ? 1.0 : 0.0);
            scored[i] = (w.Selector, utility, i);
        }

        Array.Sort(scored, static (a, b) =>
        {
            var cmp = a.Utility.CompareTo(b.Utility);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var order = new string[scored.Length];
        for (var i = 0; i < scored.Length; i++) order[i] = scored[i].Selector;

        _locks[panelId] = (order, nowSeconds + VisibilityLockSeconds);
        return order;
    }
}
