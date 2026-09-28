using System.Collections.Generic;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;

namespace PredictEverything;

/// <summary>
/// The game's clearing rules as pure functions — the single source of truth for
/// "which cells does a click clear" and "is this item fully uncovered", shared by the
/// hover preview (reading the live board) and the path overlay (which simulates a
/// hypothetical board).
/// </summary>
public static class CellSim
{
    /// <summary>
    /// Flatten the live per-cell hidden flags into a bool[] indexed [x * GridSize.Y + y],
    /// so callers can simulate clicks without mutating the real board.
    /// </summary>
    public static bool[] SnapshotHidden(CrystalSphereMinigame g)
    {
        int gw = g.GridSize.X, gh = g.GridSize.Y;
        var hidden = new bool[gw * gh];
        for (int x = 0; x < gw; x++)
            for (int y = 0; y < gh; y++)
                hidden[x * gh + y] = g.cells[x, y].IsHidden;
        return hidden;
    }

    /// <summary>
    /// Cells a click at (x,y) would clear, in the game's exact traversal order:
    /// horizontal (left, right) → vertical (up, down) → diagonals (TL, BL, TR, BR) → center.
    /// The small tool clears only (x,y).
    /// </summary>
    public static List<(int x, int y)> ClearOrder(CrystalSphereMinigame g, int x, int y, bool big)
    {
        if (!big) return new List<(int, int)> { (x, y) };

        int gridW = g.GridSize.X, gridH = g.GridSize.Y;
        var cells = new List<(int, int)>();
        // Horizontal (left, right)
        for (int dx = -1; dx <= 1; dx += 2)
        { int nx = x + dx; if (nx >= 0 && nx < gridW) cells.Add((nx, y)); }
        // Vertical (up, down)
        for (int dy = -1; dy <= 1; dy += 2)
        { int ny = y + dy; if (ny >= 0 && ny < gridH) cells.Add((x, ny)); }
        // Diagonal (top-left, bottom-left, top-right, bottom-right)
        for (int dx = -1; dx <= 1; dx += 2)
            for (int dy = -1; dy <= 1; dy += 2)
            { int nx = x + dx; int ny = y + dy; if (nx >= 0 && nx < gridW && ny >= 0 && ny < gridH) cells.Add((nx, ny)); }
        // Center
        cells.Add((x, y));
        return cells;
    }

    /// <summary>
    /// Whether every cell occupied by <paramref name="item"/> is cleared, reading the given
    /// hidden-flag snapshot. <paramref name="alsoCleared"/> lets a caller that does not own
    /// the snapshot (the hover preview) report cells the pending click has just covered.
    /// Mirrors the game's AreAllOccupiedCellsClear.
    /// </summary>
    public static bool AreAllCellsCleared(CrystalSphereMinigame g, bool[] hidden,
        CrystalSphereItem item, HashSet<(int, int)> alsoCleared)
    {
        int gridW = g.GridSize.X, gridH = g.GridSize.Y;
        for (int i = 0; i < item.Size.X; i++)
        {
            for (int j = 0; j < item.Size.Y; j++)
            {
                int px = item.Position.X + i;
                int py = item.Position.Y + j;
                if (px < 0 || px >= gridW) return false;
                if (py < 0 || py >= gridH) return false;
                if (!hidden[px * gridH + py]) continue;
                if (alsoCleared.Contains((px, py))) continue;
                return false;
            }
        }
        return true;
    }
}
