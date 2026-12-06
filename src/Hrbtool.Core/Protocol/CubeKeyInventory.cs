using System.Buffers.Binary;

namespace Hrbtool.Core.Protocol;

/// <summary>Tracks the inventory stacks that can open a Hidden Cube.</summary>
internal sealed class CubeKeyInventory
{
    private const ushort InventorySnapshot = 0x1156;
    private const ushort InventoryChange = 0x1B56;
    private const int ItemOffset = 11;
    private const int ChangeLength = 41;
    private const int MaxStack = 100;
    private const ulong InstanceMask = 0xFFFF_FFFF_FFFF;
    private readonly Dictionary<ulong, int> _stacks = new();

    public int Count => _stacks.Values.Sum();

    public static int Required(bool isLarge) => isLarge ? 5 : 1;

    public void Clear() => _stacks.Clear();

    private static bool IsCubeKey(uint itemId) =>
        itemId is 600900001 or 600900002 or 600900003 or 610900001 or 630900003;

    public void Apply(ushort opcode, ReadOnlySpan<byte> body)
    {
        switch (opcode)
        {
            case InventorySnapshot:
                // Item records have variable lengths. Locate key records by item ID
                // and validate the instance, bag slot, and key stack size.
                _stacks.Clear();
                for (var at = 9; at <= body.Length - 12; at++)
                    ReadStack(body, at);
                break;
            case InventoryChange when body.Length == ChangeLength && body[0] == 1 && body[1] <= 2:
                ReadStack(body, ItemOffset);
                break;
        }
    }

    private void ReadStack(ReadOnlySpan<byte> body, int itemOffset)
    {
        if (!IsCubeKey(Wire.U32(body, itemOffset))) return;
        var metadata = body[(itemOffset - 9)..];
        var instance = BinaryPrimitives.ReadUInt64LittleEndian(metadata) & InstanceMask;
        var slot = BinaryPrimitives.ReadUInt16LittleEndian(metadata[6..]);
        var quantity = BinaryPrimitives.ReadUInt64LittleEndian(body[(itemOffset + 4)..]);
        if (instance == 0 || slot > 4095 || metadata[8] != 0 || quantity > MaxStack) return;

        if (quantity == 0) _stacks.Remove(instance);
        else _stacks[instance] = (int)quantity;
    }
}
