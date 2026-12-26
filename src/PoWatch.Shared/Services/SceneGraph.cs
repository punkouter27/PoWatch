namespace PoWatch.Shared.Services;

/// <summary>One tracked entity placed in the live 2.5D scene graph.</summary>
public sealed record SceneNode(
    string TrackId,
    string Label,
    string DepthBand,
    double DepthPercentile,
    string Zone,
    string? ApparelColor);

/// <summary>One spatial relationship between two nodes in the scene.</summary>
public sealed record SceneRelation(string Subject, string Predicate, string Target);

/// <summary>Latest depth-aware spatial snapshot of objects, people, apparel, and room lighting.</summary>
public sealed record SceneGraphSnapshot(
    IReadOnlyList<SceneNode> Nodes,
    IReadOnlyList<SceneRelation> Relations,
    string? LightingTone,
    int? ColorTempKelvin);

/// <summary>
/// Builds a lightweight depth-aware scene graph from tracked bounding boxes, optional relative depth
/// percentiles (from Depth Anything V2 on WASM), observable torso apparel color, and frame lighting
/// temperature. Everything runs locally and stays in session memory.
/// </summary>
public sealed class SceneGraph
{
    private const int Columns = 16;
    private const int Rows = 9;
    private const int MaxRelations = 6;

    public SceneGraphSnapshot? Latest { get; private set; }

    public SceneGraphSnapshot Update(
        TrackerFrame frame,
        IReadOnlyDictionary<string, double>? depthByTrack,
        IReadOnlyDictionary<string, string>? apparelByTrack,
        string? lightingTone,
        int? colorTempKelvin,
        Func<string, string?> nameForTrack)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(nameForTrack);

        var nodes = new List<SceneNode>(frame.Active.Count);
        var positions = new List<(SceneNode Node, double Cx, double Cy, bool IsPerson)>(frame.Active.Count);

        foreach (var track in frame.Active.Take(10))
        {
            var isPerson = string.Equals(track.Label, "person", StringComparison.OrdinalIgnoreCase);
            var displayLabel = nameForTrack(track.TrackId) ?? track.Label;
            // Depth percentile: 0 = closest (foreground), 1 = farthest (background).
            var depth = depthByTrack is not null && depthByTrack.TryGetValue(track.TrackId, out var sampled)
                ? Math.Clamp(sampled, 0, 1)
                : Math.Clamp(1.0 - track.Box.Y1, 0, 1);
            var band = depth < 0.35 ? "Foreground" : depth <= 0.70 ? "Midground" : "Background";
            var col = Math.Clamp((int)(track.Box.CentreX * Columns), 0, Columns - 1);
            var row = Math.Clamp((int)(track.Box.CentreY * Rows), 0, Rows - 1);
            var zone = ColorNamer.ZoneName((row * Columns) + col, Columns, Rows);
            string? apparel = isPerson && apparelByTrack is not null && apparelByTrack.TryGetValue(track.TrackId, out var color)
                ? color
                : null;

            var node = new SceneNode(track.TrackId, displayLabel, band, Math.Round(depth, 2), zone, apparel);
            nodes.Add(node);
            positions.Add((node, track.Box.CentreX, track.Box.CentreY, isPerson));
        }

        nodes.Sort((a, b) => a.DepthPercentile.CompareTo(b.DepthPercentile));

        var relations = new List<SceneRelation>(MaxRelations);
        for (var i = 0; i < positions.Count && relations.Count < MaxRelations; i++)
        {
            for (var j = i + 1; j < positions.Count && relations.Count < MaxRelations; j++)
            {
                var a = positions[i];
                var b = positions[j];
                var depthDelta = b.Node.DepthPercentile - a.Node.DepthPercentile;
                var dx = b.Cx - a.Cx;
                var dy = b.Cy - a.Cy;
                var dist2d = Math.Sqrt((dx * dx) + (dy * dy));

                if (dist2d < 0.22 && Math.Abs(depthDelta) < 0.18)
                {
                    relations.Add(new SceneRelation(a.Node.Label, a.IsPerson && b.IsPerson ? "close together with" : "near", b.Node.Label));
                }
                else if (Math.Abs(depthDelta) >= 0.20)
                {
                    if (depthDelta > 0)
                        relations.Add(new SceneRelation(a.Node.Label, "in front of", b.Node.Label));
                    else
                        relations.Add(new SceneRelation(b.Node.Label, "in front of", a.Node.Label));
                }
                else if (Math.Abs(dx) >= 0.18)
                {
                    relations.Add(new SceneRelation(a.Node.Label, dx > 0 ? "left of" : "right of", b.Node.Label));
                }
            }
        }

        Latest = new SceneGraphSnapshot(nodes, relations, lightingTone, colorTempKelvin);
        return Latest;
    }

    public void Clear() => Latest = null;
}
