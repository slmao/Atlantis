using System;

namespace Atlantis.Rules.Core;

// Preallocated 4-neighbor reverse BFS distance field rebuilt strictly on load, breach, and reset (Spec 0394 R4 / ADR 0417 D3).
public sealed class GridActionDistanceField
{
    public const int Unreachable = int.MaxValue;

    private readonly int _cols;
    private readonly int _rows;
    private readonly int[] _dist;
    private readonly int[] _queue;

    public int Cols => _cols;
    public int Rows => _rows;
    public int RebuildCount { get; private set; }

    public GridActionDistanceField(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0) throw new ArgumentOutOfRangeException(nameof(cols));
        _cols = cols;
        _rows = rows;
        int n = cols * rows;
        _dist = new int[n];
        _queue = new int[n];
    }

    public int GetDistance(int cx, int cy)
    {
        if ((uint)cx >= (uint)_cols || (uint)cy >= (uint)_rows) return Unreachable;
        return _dist[cy * _cols + cx];
    }

    public ReadOnlySpan<int> RawDistances => _dist;

    // Recomputes distance from every !BlocksMove cell with unobstructed same-axis core LOS within maxRangeCells.
    public void Rebuild(ReadOnlySpan<byte> tileFlags, int coreX, int coreY, int maxRangeCells, bool countRebuild = true)
    {
        int n = _cols * _rows;
        Array.Fill(_dist, Unreachable);
        int head = 0, tail = 0;

        for (int d = 0; d < 4; ++d)
        {
            int dx = DirDx(d);
            int dy = DirDy(d);
            for (int step = 1; step <= maxRangeCells; ++step)
            {
                int tx = coreX + dx * step;
                int ty = coreY + dy * step;
                if ((uint)tx >= (uint)_cols || (uint)ty >= (uint)_rows) break;
                int idx = ty * _cols + tx;
                byte flags = tileFlags[idx];
                if ((flags & GridTileFlags.BlocksShot) != 0) break;
                // LowBarrier blocks standing (BlocksMove) but allows LOS rays to continue across it.
                if ((flags & GridTileFlags.BlocksMove) == 0 && _dist[idx] == Unreachable)
                {
                    _dist[idx] = 0;
                    _queue[tail++] = idx;
                }
            }
        }

        while (head < tail)
        {
            int u = _queue[head++];
            int ux = u % _cols;
            int uy = u / _cols;
            int nextDist = _dist[u] + 1;
            for (int d = 0; d < 4; ++d)
            {
                int vx = ux + DirDx(d);
                int vy = uy + DirDy(d);
                if ((uint)vx >= (uint)_cols || (uint)vy >= (uint)_rows) continue;
                int v = vy * _cols + vx;
                if ((tileFlags[v] & GridTileFlags.BlocksMove) != 0) continue;
                if (_dist[v] != Unreachable) continue;
                _dist[v] = nextDist;
                _queue[tail++] = v;
            }
        }

        if (countRebuild) RebuildCount++;
    }

    public void ResetCount() => RebuildCount = 0;

    internal static int DirDx(int d) => d == 1 ? 1 : d == 3 ? -1 : 0;
    internal static int DirDy(int d) => d == 2 ? 1 : d == 0 ? -1 : 0;
}
