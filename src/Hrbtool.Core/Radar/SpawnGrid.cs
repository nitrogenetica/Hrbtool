using System.Buffers.Binary;
using Hrbtool.Core.Protocol;

namespace Hrbtool.Core.Radar;

public sealed record SpawnGridView(long TimeMs, int MarkedRow, int MarkedColumn, int X, int Y)
{
    public (int Column, int Row) WorldCell() => ((X - SpawnGrid.MinX) / SpawnGrid.Step, (Y - SpawnGrid.MinY) / SpawnGrid.Step);
}

internal sealed class SpawnGrid
{
    internal const int MinX = -1500, MinY = -21950, Step = 600;
    private const int Height = 77106;
    private readonly Dictionary<int, uint> _cells = new();
    private long _time;
    public SpawnGridView? Current { get; private set; }

    public void Read(long time, ReadOnlySpan<byte> body)
    {
        // The observed 41 36 grid has its own layout, distinct from 34 36 world objects.
        var offset = 0;
        if (body.Length != 177 || !Wire.TryVarint(body, ref offset, out _) || offset != 3 ||
            !body.Slice(3, 3).SequenceEqual("\x04\x20\x00"u8)) return;

        var template = Wire.U32(body, 6);
        if (template is not (0x2C9143 or 0x2C9144) ||
            BinaryPrimitives.ReadSingleLittleEndian(body[20..]) != Height) return;
        var column = (BinaryPrimitives.ReadSingleLittleEndian(body[12..]) - MinX) / Step;
        var row = (BinaryPrimitives.ReadSingleLittleEndian(body[16..]) - MinY) / Step;
        if (column is not (>= 0 and < 6) || row is not (>= 0 and < 6) ||
            column != (int)column || row != (int)row) return;

        if (time != _time)
        {
            _cells.Clear();
            _time = time;
        }
        _cells[(int)row * 6 + (int)column] = template;
        if (_cells.Count != 36) return;
        var markers = _cells.Where(cell => cell.Value == 0x2C9143).Take(2).ToArray();
        if (markers.Length != 1)
        {
            Current = null;
            return;
        }
        var markedRow = markers[0].Key / 6;
        var markedColumn = markers[0].Key % 6;
        Current = new SpawnGridView(time, markedRow, markedColumn, MinX + markedColumn * Step, MinY + markedRow * Step);
    }

    public SpawnGridView? FacingNorth(Orientation orientation)
    {
        if (Current is not { } grid) return null;
        var dx = grid.MarkedColumn - 2.5;
        var dy = grid.MarkedRow - 2.5;
        return grid with
        {
            MarkedRow = (int)(2.5 - dx * orientation.NorthX - dy * orientation.NorthY),
            MarkedColumn = (int)(2.5 + dx * orientation.EastX + dy * orientation.EastY)
        };
    }

    public void Clear()
    {
        _cells.Clear();
        Current = null;
    }
}
