using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;

namespace PredictEverything;

/// <summary>
/// Draws the plan path onto the board itself: for every step, outline the cells of the item it
/// grabs and put a numbered badge (tinted by brush) on the cell to click. The sequence is
/// re-solved from the live board on every change, so steps already played drop out and the rest
/// renumber from 1. When no click sequence can realize the path — a big-brush click would drag an
/// unplanned item into the reward order and shift every later offset — it says so in text instead.
/// </summary>
public partial class PathOverlay : Control
{
    /// <summary>One entry of the plan path: a planned target (Type set) or a filler stone (Label set).</summary>
    private readonly record struct Step(ColumnType? Type, int Offset, string? Label, int Benefit);

    /// <summary>One click of the solved sequence, and the planned items it reveals.</summary>
    private sealed record Click(int X, int Y, bool Big, List<GridItem> Completed);

    /// <summary>
    /// Search budget. Hitting either bound means "too complex to prove", not "impossible".
    /// The board changes up to 9 times per click (one FogUpdated per cleared cell), so a solve that
    /// took much longer than this would visibly hitch the click.
    /// The time bound covers a whole Solve — the diagnostic re-run included — and aborts the search
    /// rather than letting it run to completion. It is deliberately generous: spending a couple of
    /// seconds to actually find a sequence beats reporting "too complex" and leaving the player
    /// without a route.
    /// </summary>
    private const int NodeCap = 400000;
    private const double SolveBudgetMs = 2000;

    private static readonly bool[] Brushes = { true, false };
    private static readonly HashSet<(int, int)> NoExtraCells = new();
    private static readonly Color BigColor = Colors.RareAccent;
    private static readonly Color SmallColor = Colors.UncommonAccent;
    private static readonly Color BadgeInk = new(0.043f, 0.055f, 0.102f);

    private CrystalSphereMinigame _minigame = null!;
    private CrystalSpherePredictor _predictor = null!;

    private readonly Dictionary<(int x, int y), NCrystalSphereCell> _cells = new();
    private readonly Dictionary<(int x, int y), GridItem> _itemAt = new();
    private readonly List<Control> _markers = new();
    private Vector2 _pitch = new(57, 57);
    private InfoPanel? _panel;

    private int _nodes;
    private bool _budgetHit;
    private bool _outOfClicks;
    private bool _errored;
    private string? _lastLogged;
    // Reused across search nodes so the hot path allocates nothing per node.
    private readonly List<GridItem> _candidates = new();
    private readonly HashSet<GridItem> _candidateSet = new();
    private bool[] _need = Array.Empty<bool>();
    private bool[] _seen = Array.Empty<bool>();
    private readonly Dictionary<(int k, ulong lo, ulong hi), int> _seenBefore = new();
    private int _budgetClicks;
    private readonly List<(int x, int y, bool big, int gained, int risky, int collateral)> _scored = new();
    private readonly List<(int, int)> _candCleared = new();
    private readonly List<GridItem> _candCompleted = new();
    private List<(int, int)>[] _clearedByDepth = Array.Empty<List<(int, int)>>();
    private readonly List<GridItem> _completed = new();
    private Timer _timer = null!;
    private (int divinations, int hidden, int offset) _lastSig;
    private bool _dirty = true;
    private List<(int x, int y)>[] _footBig = Array.Empty<List<(int, int)>>();
    private List<(int x, int y)>[] _footSmall = Array.Empty<List<(int, int)>>();
    private double _lastSolveMs;
    private Stopwatch _sw = new();

    public static void Create(NCrystalSphereScreen screen, InfoPanel? panel)
    {
        var predictor = CrystalSpherePredictor.Instance;
        var minigame = predictor?.Minigame;
        if (predictor == null || minigame == null) return;

        var field = typeof(NCrystalSphereScreen).GetField("_cellContainer",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (field?.GetValue(screen) is not Control cellContainer) return;

        var overlay = new PathOverlay
        {
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 20,
            _predictor = predictor,
            _minigame = minigame,
            _panel = panel,
        };
        cellContainer.AddChild(overlay);

        foreach (var child in cellContainer.GetChildren())
            if (child is NCrystalSphereCell cell)
                overlay._cells[(cell.Entity.X, cell.Entity.Y)] = cell;

        // Derive the cell pitch from neighbouring nodes rather than cell.Size, which is not
        // reliably populated for these scene-instantiated controls.
        if (overlay._cells.TryGetValue((0, 0), out var origin))
        {
            float px = origin.Size.X, py = origin.Size.Y;
            if (overlay._cells.TryGetValue((1, 0), out var right))
                px = Mathf.Abs(right.Position.X - origin.Position.X);
            if (overlay._cells.TryGetValue((0, 1), out var below))
                py = Mathf.Abs(below.Position.Y - origin.Position.Y);
            if (px > 1f && py > 1f) overlay._pitch = new Vector2(px, py);
        }

        // Polled by a Timer rather than _Process: _Process is not dispatched for a node nested
        // inside the sphere's decorative containers (the node reports ProcessMode=Always and
        // IsProcessing()==true, yet the override never fires). Polling also coalesces the up-to-9
        // board updates one big-brush click produces into a single solve.
        overlay._timer = new Timer
        {
            Name = "PredictEverythingPathOverlayPoll",
            WaitTime = 0.15,
            Autostart = true,
            ProcessMode = ProcessModeEnum.Always,
        };
        overlay._timer.Timeout += overlay.Tick;
        screen.AddChild(overlay._timer);

        predictor.PlanChanged += overlay.MarkDirty;
        I18n.LanguageChanged += overlay.MarkDirty;

        ModLogger.Info($"PathOverlay: created (cell nodes={overlay._cells.Count})");
        overlay.RebuildSafe();
    }

    public override void _ExitTree()
    {
        if (_predictor != null) _predictor.PlanChanged -= MarkDirty;
        I18n.LanguageChanged -= MarkDirty;
        if (_timer != null)
        {
            _timer.Timeout -= Tick;
            _timer.QueueFree();
        }
    }

    // ============= Refresh =============

    private void MarkDirty() => _dirty = true;

    /// <summary>
    /// Re-solve when the board or the plan changed. The signature covers clears and reveals;
    /// _dirty covers plan edits and language changes, which the signature cannot see.
    /// </summary>
    private void Tick()
    {
        if (IsQueuedForDeletion()) return;

        var sig = (_predictor.DivinationCount, CountHidden(), _predictor.EffectiveCardPredictionOffset);
        if (!_dirty && sig == _lastSig) return;
        _lastSig = sig;
        _dirty = false;
        RebuildSafe();
    }

    private int CountHidden()
    {
        int gw = _minigame.GridSize.X, gh = _minigame.GridSize.Y, n = 0;
        for (int x = 0; x < gw; x++)
            for (int y = 0; y < gh; y++)
                if (_minigame.cells[x, y].IsHidden) n++;
        return n;
    }

    private void RebuildSafe()
    {
        try
        {
            Rebuild();
        }
        catch (Exception ex)
        {
            if (_errored) return;
            _errored = true;
            ModLogger.Error($"PathOverlay failed: {ex}");
        }
    }

    private void Rebuild()
    {
        if (_predictor == null || !_predictor.IsActive)
        {
            _panel?.SetOverlayNote(string.Empty);
            return;
        }
        ClearVisuals();

        var raw = _predictor.GetPlanSteps();
        if (raw == null || raw.Count == 0) return;
        var steps = raw.Select(t => new Step(t.type, t.offset, t.label, t.benefit)).ToList();

        var items = _predictor.GetAllItems();
        _itemAt.Clear();
        foreach (var item in items)
            for (int i = 0; i < item.Source.Size.X; i++)
                for (int j = 0; j < item.Source.Size.Y; j++)
                    _itemAt[(item.Position.X + i, item.Position.Y + j)] = item;

        var solution = Solve(steps);
        if (solution == null)
        {
            string failure = _budgetHit ? "overlay_budget"
                : _outOfClicks ? "overlay_no_clicks"
                : "overlay_infeasible";
            _panel?.SetOverlayNote(I18n.Tr(failure));
            // A big-brush click fires FogUpdated once per cleared cell, so Rebuild runs many times
            // per click; log only when the answer actually changes.
            Log($"no click sequence for {steps.Count} step(s) " +
                $"({(_budgetHit ? "search budget hit" : _outOfClicks ? "out of divinations" : "geometrically impossible")}); " +
                $"nodes={_nodes}, {_lastSolveMs:F0}ms");
            return;
        }

        for (int i = 0; i < solution.Count; i++)
            AddStep(i + 1, solution[i]);

        Log($"{steps.Count} plan step(s) → {solution.Count} click(s) [" +
            string.Join(", ", solution.Select((c, i) =>
                $"#{i + 1} ({c.X},{c.Y}) {(c.Big ? "big" : "small")}×{c.Completed.Count}")) + "] " +
            $"nodes={_nodes}, {_lastSolveMs:F0}ms");
    }

    private void Log(string message)
    {
        if (message == _lastLogged) return;
        _lastLogged = message;
        if (PredictEverythingConfig.Instance.VerboseLogging)
            ModLogger.Info($"PathOverlay: {message}");
    }

    private void ClearVisuals()
    {
        foreach (var marker in _markers) marker.QueueFree();
        _markers.Clear();
        _panel?.SetOverlayNote(string.Empty);
    }

    // ============= Rendering =============
    //
    // Everything is a node: virtual overrides (_Draw, _Process) are not dispatched on a node
    // nested under the sphere's decorative containers, so drawing in _Draw would silently show
    // nothing at all.

    private const float BadgeDiameter = 32f;
    private const float BadgeTextHeight = 16f;

    private void AddStep(int number, Click click)
    {
        var color = click.Big ? BigColor : SmallColor;

        foreach (var item in click.Completed)
            if (_cells.TryGetValue((item.Position.X, item.Position.Y), out var first))
                AddFrame(first.Position, color, item.Source.Size);

        if (_cells.TryGetValue((click.X, click.Y), out var node))
            AddBadge(number, click.Big, node.Position, color);
    }

    /// <summary>One hollow frame around the whole item block — not a border per cell.</summary>
    private void AddFrame(Vector2 at, Color color, Vector2I blockCells)
    {
        var frame = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = at,
            Size = new Vector2(_pitch.X * blockCells.X, _pitch.Y * blockCells.Y),
        };
        var box = new StyleBoxFlat
        {
            BgColor = new Color(0, 0, 0, 0),
            DrawCenter = false,
            BorderColor = color,
        };
        box.SetBorderWidthAll(3);
        frame.AddThemeStyleboxOverride("panel", box);
        AddChild(frame);
        _markers.Add(frame);
    }

    /// <summary>
    /// Step number in a disc, with the brush word just underneath. Centred on the cell to click,
    /// so the badge doubles as the click marker. Every node ignores the mouse, or the badge would
    /// swallow the real click on the cell it is pointing at.
    /// </summary>
    private void AddBadge(int number, bool big, Vector2 at, Color color)
    {
        var badge = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = at,
            Size = _pitch,
        };

        float top = (_pitch.Y - (BadgeDiameter + BadgeTextHeight + 1f)) * 0.5f;
        var circle = new Panel
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = new Vector2((_pitch.X - BadgeDiameter) * 0.5f, top),
            Size = new Vector2(BadgeDiameter, BadgeDiameter),
        };
        var disc = new StyleBoxFlat { BgColor = color };
        disc.SetCornerRadiusAll((int)(BadgeDiameter * 0.5f));
        disc.SetBorderWidthAll(2);
        disc.BorderColor = new Color(0.043f, 0.055f, 0.102f, 0.9f);
        circle.AddThemeStyleboxOverride("panel", disc);
        badge.AddChild(circle);

        var stepLabel = new Label
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Size = new Vector2(BadgeDiameter, BadgeDiameter),
            Text = number.ToString(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        stepLabel.AddThemeFontSizeOverride("font_size", 17);
        stepLabel.AddThemeColorOverride("font_color", BadgeInk);
        circle.AddChild(stepLabel);

        var brushLabel = new Label
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Position = new Vector2(0f, top + BadgeDiameter + 1f),
            Size = new Vector2(_pitch.X, BadgeTextHeight),
            Text = I18n.Tr(big ? "overlay_brush_big" : "overlay_brush_small"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        brushLabel.AddThemeFontSizeOverride("font_size", 12);
        brushLabel.AddThemeColorOverride("font_color", color);
        // Outlined so it stays readable over the orb.
        brushLabel.AddThemeConstantOverride("outline_size", 5);
        brushLabel.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.06f, 0.95f));
        badge.AddChild(brushLabel);

        AddChild(badge);
        _markers.Add(badge);
    }

    // ============= Click-sequence search =============

    /// <summary>
    /// Find a click sequence that reveals exactly the planned items, in the planned order, within
    /// the remaining divinations. Returns null when there is none (or the search budget ran out).
    /// </summary>
    private List<Click>? Solve(List<Step> steps)
    {
        BuildFootprints();
        _outOfClicks = false;
        // One stopwatch for the whole solve: the diagnostic re-run below spends whatever is left of
        // the budget instead of getting a fresh one, so the click can never hitch for 2x the cap.
        _sw = Stopwatch.StartNew();
        if (TrySolve(steps, _predictor.DivinationCount, out var clicks)) return clicks;

        // Nothing fits in the remaining divinations. Re-solve with a click budget that cannot bind
        // (a real sequence never needs more clicks than there are cells to clear) so that "ran out
        // of divinations" can be told apart from "geometrically impossible". Failure path only, and
        // it inherits the same node/time caps.
        int nodes = _nodes;
        double ms = _lastSolveMs;
        bool capped = _budgetHit;
        if (!capped)
        {
            int cells = _minigame.GridSize.X * _minigame.GridSize.Y;
            if (TrySolve(steps, cells, out _)) _outOfClicks = true;
        }
        // Report the real solve, not the diagnostic re-run.
        _nodes = nodes;
        _lastSolveMs = ms;
        _budgetHit = capped;
        return null;
    }

    private bool TrySolve(List<Step> steps, int budget, out List<Click> clicks)
    {
        _nodes = 0;
        _budgetHit = false;
        var hidden = CellSim.SnapshotHidden(_minigame);
        var items = _itemAt.Values.Distinct().ToList();
        _seenBefore.Clear();
        _budgetClicks = budget;
        clicks = new List<Click>();
        var (lo, hi) = Mask(hidden);
        bool found = Dfs(steps, items, 0, hidden, lo, hi, budget, clicks);
        _lastSolveMs = _sw.Elapsed.TotalMilliseconds;
        return found;
    }

    /// <summary>
    /// Scratch list for one recursion depth. Dfs recurses up to <see cref="_budgetClicks"/> deep, and
    /// a single shared list would be clobbered by the nested call before the caller's own restore
    /// loop runs — which silently left cleared cells marked visible for every later candidate.
    /// </summary>
    private List<(int, int)> ClearedScratch(int depth)
    {
        if (depth >= _clearedByDepth.Length)
        {
            var grown = new List<(int, int)>[depth + 1];
            Array.Copy(_clearedByDepth, grown, _clearedByDepth.Length);
            _clearedByDepth = grown;
        }
        return _clearedByDepth[depth] ??= new List<(int, int)>();
    }

    /// <summary>
    /// Precompute the cells each click would clear. The search evaluates tens of thousands of
    /// candidate clicks, and building the traversal order per evaluation dominates the cost.
    /// </summary>
    private void BuildFootprints()
    {
        int gw = _minigame.GridSize.X, gh = _minigame.GridSize.Y;
        if (_footBig.Length == gw * gh) return;

        _footBig = new List<(int x, int y)>[gw * gh];
        _footSmall = new List<(int x, int y)>[gw * gh];
        _need = new bool[gw * gh];
        _seen = new bool[gw * gh];
        for (int x = 0; x < gw; x++)
            for (int y = 0; y < gh; y++)
            {
                _footBig[x * gh + y] = CellSim.ClearOrder(_minigame, x, y, true);
                _footSmall[x * gh + y] = CellSim.ClearOrder(_minigame, x, y, false);
            }
    }

    private List<(int x, int y)> Foot(int x, int y, bool big)
        => (big ? _footBig : _footSmall)[x * _minigame.GridSize.Y + y];

    private bool Dfs(List<Step> steps, List<GridItem> items, int k, bool[] hidden,
        ulong lo, ulong hi, int clicksLeft, List<Click> clicks)
    {
        if (k >= steps.Count) return true;
        if (clicksLeft <= 0) return false;
        // The node/time checks below only sample every 256th entry, so once either bound is hit every
        // remaining frame must bail here. Without this the search keeps paying for CandidateClicks
        // and recursion and overshoots the cap by orders of magnitude.
        if (_budgetHit) return false;
        if (++_nodes > NodeCap) { _budgetHit = true; return false; }
        if ((_nodes & 0xFF) == 0 && _sw.Elapsed.TotalMilliseconds > SolveBudgetMs)
        { _budgetHit = true; return false; }

        // Memoise on (step, board) but keep the *fewest* clicks ever used to reach it: a state that
        // failed with a small budget must be retried when reached later with a larger one, so
        // keying on the board alone would silently prune valid sequences.
        int used = _budgetClicks - clicksLeft;
        var key = (k, lo, hi);
        if (_seenBefore.TryGetValue(key, out int bestUsed) && bestUsed <= used) return false;
        _seenBefore[key] = used;

        int gh = _minigame.GridSize.Y;
        var candidates = _candidates;
        candidates.Clear();
        foreach (var it in items)
            if (!IsRevealed(it, hidden, gh) && Matches(steps[k], it))
                candidates.Add(it);
        if (candidates.Count == 0) return false;
        _candidateSet.Clear();
        foreach (var it in candidates) _candidateSet.Add(it);

        var best = CandidateClicks(steps, k, candidates, _candidateSet, hidden);

        foreach (var (cx, cy, big) in best)
        {
            // Depth-indexed: the recursive call below re-enters Dfs and would clobber a shared list.
            var cleared = ClearedScratch(_budgetClicks - clicksLeft);
            cleared.Clear();
            var completed = _completed;
            completed.Clear();
            Simulate(cx, cy, big, hidden, cleared, completed);

            // Completing anything the plan didn't put next (or at all) shifts every later offset.
            if (completed.Count == 0 || MatchesInOrder(completed, steps, k))
            {
                // Copy: the scratch lists are reused by the next candidate.
                clicks.Add(new Click(cx, cy, big, new List<GridItem>(completed)));
                // The mask marks HIDDEN cells, so clearing a cell clears its bit.
                ulong nlo = lo, nhi = hi;
                foreach (var (ux, uy) in cleared)
                {
                    int bit = ux * gh + uy;
                    if (bit < 64) nlo &= ~(1UL << bit); else nhi &= ~(1UL << (bit - 64));
                }
                if (Dfs(steps, items, k + completed.Count, hidden, nlo, nhi, clicksLeft - 1, clicks))
                    return true;
                clicks.RemoveAt(clicks.Count - 1);
            }

            foreach (var (ux, uy) in cleared) hidden[ux * gh + uy] = true;
        }
        return false;
    }

    /// <summary>
    /// Clicks worth trying, best first. Centers are restricted to the items this step may grab: a
    /// click on some other cell cannot finish them, so allowing it only multiplies equivalent
    /// branches. Ranked by how many planned steps the click completes, then by how few cells it
    /// disturbs outside the items it may grab, then big brush first (fewer divinations) — this
    /// prefers the clean, progressing move and keeps the search from thrashing.
    /// </summary>
    private List<(int x, int y, bool big)> CandidateClicks(
        List<Step> steps, int k, List<GridItem> candidates, HashSet<GridItem> candidateSet, bool[] hidden)
    {
        int gw = _minigame.GridSize.X, gh = _minigame.GridSize.Y;

        // Cells worth clearing: the candidate items' still-hidden cells.
        Array.Clear(_need, 0, _need.Length);
        foreach (var item in candidates)
            for (int i = 0; i < item.Source.Size.X; i++)
                for (int j = 0; j < item.Source.Size.Y; j++)
                {
                    int px = item.Position.X + i, py = item.Position.Y + j;
                    if (hidden[px * gh + py]) _need[px * gh + py] = true;
                }

        // Every click that can reach one of those cells: the cell itself (small brush) and each
        // cell whose 3x3 covers it (big brush). Complete, so exhausting the search really does
        // prove that no sequence exists.
        var scored = _scored;
        scored.Clear();
        Array.Clear(_seen, 0, _seen.Length);
        for (int nx = 0; nx < gw; nx++)
            for (int ny = 0; ny < gh; ny++)
            {
                if (!_need[nx * gh + ny]) continue;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int cx = nx + dx, cy = ny + dy;
                        if (cx < 0 || cx >= gw || cy < 0 || cy >= gh) continue;
                        int ci = cx * gh + cy;
                        if (_seen[ci] || !hidden[ci]) continue; // cleared cells cannot be clicked
                        _seen[ci] = true;

                        for (int b = 0; b < 2; b++)
                        {
                            bool big = b == 0;
                            if (!big && !_need[ci]) continue; // a 1-cell clear must hit something useful
                            _candCleared.Clear();
                            _candCompleted.Clear();
                            Simulate(cx, cy, big, hidden, _candCleared, _candCompleted);

                            int collateral = 0;
                            foreach (var (ux, uy) in _candCleared)
                                if (_itemAt.TryGetValue((ux, uy), out var touched)
                                    && !candidateSet.Contains(touched))
                                    collateral++;

                            // Rank the moves that actually advance the plan above the rest, and mark
                            // the ones that spend an item a later target step needs — spending the
                            // rare card on a filler step would make that target unreachable.
                            int gained = 0;
                            if (_candCompleted.Count > 0)
                                gained = MatchesInOrder(_candCompleted, steps, k) ? _candCompleted.Count : -1;

                            bool risky = false;
                            foreach (var item in _candCompleted)
                                for (int j = k + 1; j < steps.Count && !risky; j++)
                                    if (steps[j].Label == null && Matches(steps[j], item)) risky = true;

                            scored.Add((cx, cy, big, gained, risky ? 1 : 0, collateral));
                            foreach (var (ux, uy) in _candCleared) hidden[ux * gh + uy] = true;
                        }
                    }
            }

        scored.Sort(ClickOrder);
        // Copy out: the recursion reuses the scratch buffers.
        var best = new List<(int x, int y, bool big)>(scored.Count);
        foreach (var s in scored) best.Add((s.x, s.y, s.big));
        return best;
    }

    private static readonly Comparison<(int x, int y, bool big, int gained, int risky, int collateral)> ClickOrder =
        (a, b) =>
        {
            int c = b.gained.CompareTo(a.gained);      // advances the plan in order (rejects last)
            if (c != 0) return c;
            c = a.risky.CompareTo(b.risky);            // without spending a later target's item
            if (c != 0) return c;
            c = a.collateral.CompareTo(b.collateral);  // then disturbs the fewest foreign cells
            if (c != 0) return c;
            return b.big.CompareTo(a.big);             // then big brush — fewer divinations
        };

    /// <summary>Apply a click to the simulated board, recording the items it completes, in order.</summary>
    private void Simulate(int cx, int cy, bool big, bool[] hidden,
        List<(int, int)> cleared, List<GridItem> completed)
    {
        int gh = _minigame.GridSize.Y;
        var done = new HashSet<GridItem>();
        foreach (var (x, y) in Foot(cx, cy, big))
        {
            int idx = x * gh + y;
            if (!hidden[idx]) continue;
            hidden[idx] = false;
            cleared.Add((x, y));

            // Only record on completion: an item must be re-checked on every cell of it this click
            // clears, because it becomes complete on the cell that clears it last, not the first.
            if (_itemAt.TryGetValue((x, y), out var item) && !done.Contains(item)
                && CellSim.AreAllCellsCleared(_minigame, hidden, item.Source, NoExtraCells))
            {
                done.Add(item);
                completed.Add(item);
            }
        }
    }

    private static bool MatchesInOrder(List<GridItem> completed, List<Step> steps, int k)
    {
        if (k + completed.Count > steps.Count) return false;
        for (int i = 0; i < completed.Count; i++)
            if (!Matches(steps[k + i], completed[i])) return false;
        return true;
    }

    /// <summary>
    /// Whether an item satisfies a plan step. Targets name a column; fillers are matched by the
    /// label the path printed (GridItem.DisplayLabel, computed by the same MakeLabel that produced
    /// it) — except card stepping stones, where all three rarities are interchangeable at +6.
    /// Gold and curse carry the ColumnType.Rare sentinel, so a target must also be the real thing.
    /// </summary>
    private static bool Matches(Step step, GridItem item)
    {
        if (step.Label == null)
            return !item.IsGold && !item.IsCurse && item.ColumnType == step.Type;
        if (step.Benefit == 6) return item.IsCard;
        return item.DisplayLabel == step.Label;
    }

    private static bool IsRevealed(GridItem item, bool[] hidden, int gridH)
    {
        for (int i = 0; i < item.Source.Size.X; i++)
            for (int j = 0; j < item.Source.Size.Y; j++)
                if (hidden[(item.Position.X + i) * gridH + item.Position.Y + j]) return false;
        return true;
    }

    private static (ulong lo, ulong hi) Mask(bool[] hidden)
    {
        ulong lo = 0, hi = 0;
        for (int i = 0; i < hidden.Length; i++)
        {
            if (!hidden[i]) continue;
            if (i < 64) lo |= 1UL << i;
            else hi |= 1UL << (i - 64);
        }
        return (lo, hi);
    }
}
