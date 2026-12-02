// Derived from cyberbadger6969/aion2-dps-meter @ 414de5c (GPL-3.0), src/AionMeter.Core/Capture/GameProcessLocator.cs.
// Changes: namespace only.
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Hrbtool.Core.Capture;

public readonly record struct GameConnection(IPAddress LocalIp, ushort LocalPort, IPAddress RemoteIp, ushort RemotePort);

/// <summary>Finds the running AION 2 client and the TCP connections it owns (via the Windows TCP table).</summary>
public static class GameProcessLocator
{
    public static readonly string[] ProcessNames = ["AION2", "Aion2", "AION2-Win64-Shipping", "Aion2-Win64-Shipping"];

    public static int[] FindGameProcessIds()
    {
        var ids = new HashSet<int>();
        foreach (var name in ProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                ids.Add(p.Id);
                p.Dispose();
            }
        }
        return ids.ToArray();
    }

    /// <summary>Established IPv4 connections of the given processes, excluding plain web traffic (80/443).</summary>
    public static List<GameConnection> FindConnections(IReadOnlyCollection<int> pids)
    {
        var result = new List<GameConnection>();
        if (pids.Count == 0) return result;

        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0) return result;
            var count = Marshal.ReadInt32(buffer);
            var rowPtr = buffer + 4;
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (var i = 0; i < count; i++, rowPtr += rowSize)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                if (row.State != MIB_TCP_STATE_ESTAB || !pids.Contains((int)row.OwningPid)) continue;
                var remotePort = Port(row.RemotePort);
                if (remotePort is 80 or 443) continue;
                result.Add(new GameConnection(new IPAddress(row.LocalAddr), Port(row.LocalPort), new IPAddress(row.RemoteAddr), remotePort));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    private static ushort Port(uint networkOrder) => (ushort)((networkOrder & 0xFF) << 8 | (networkOrder >> 8) & 0xFF);

    internal static List<(IPAddress LocalIp, string Filter)> FindDebugEndpoints(IReadOnlyCollection<int> pids)
    {
        var result = new List<(IPAddress, string)>();
        if (pids.Count == 0) return result;
        foreach (var ipv6 in new[] { false, true })
        {
            var addressSize = ipv6 ? 16 : 4;
            var portOffset = ipv6 ? 20 : 4;
            var family = ipv6 ? 23 : AF_INET;
            // The IPv4 TCP row starts with State. The IPv6 row places State after the endpoints.
            ReadOwnerTable(family, tcp: true, ipv6 ? 56 : 24, pids, row =>
            {
                var local = row + (ipv6 ? 0 : 4);
                var remote = row + (ipv6 ? 24 : 12);
                var localIp = ReadAddress(local, addressSize);
                var remoteIp = ReadAddress(remote, addressSize);
                var localPort = Port((uint)Marshal.ReadInt32(local + portOffset));
                var remotePort = Port((uint)Marshal.ReadInt32(remote + portOffset));
                if (remotePort == 0 || localPort == 0) return;
                result.Add((localIp, $"(tcp and ((src host {localIp} and src port {localPort} and dst host {remoteIp} and dst port {remotePort}) or (src host {remoteIp} and src port {remotePort} and dst host {localIp} and dst port {localPort})))"));
            });
            ReadOwnerTable(family, tcp: false, ipv6 ? 28 : 12, pids, row =>
            {
                var localIp = ReadAddress(row, addressSize);
                var localPort = Port((uint)Marshal.ReadInt32(row + portOffset));
                if (localPort == 0) return;
                var protocol = ipv6 ? "ip6" : "ip";
                var filter = localIp.Equals(IPAddress.Any) || localIp.Equals(IPAddress.IPv6Any)
                    ? $"({protocol} and udp port {localPort})"
                    : $"(udp and ((src host {localIp} and src port {localPort}) or (dst host {localIp} and dst port {localPort})))";
                result.Add((localIp, filter));
            });
        }
        return result;
    }

    private static IPAddress ReadAddress(IntPtr address, int size)
    {
        var bytes = new byte[size];
        Marshal.Copy(address, bytes, 0, size);
        return new IPAddress(bytes);
    }

    private static void ReadOwnerTable(int family, bool tcp, int rowSize, IReadOnlyCollection<int> pids, Action<IntPtr> read)
    {
        const uint insufficientBuffer = 122;
        uint GetTable(IntPtr buffer, ref int length) => tcp
            ? GetExtendedTcpTable(buffer, ref length, false, family, TCP_TABLE_OWNER_PID_ALL, 0)
            : GetExtendedUdpTable(buffer, ref length, false, family, 1, 0);

        var size = 0;
        if (GetTable(IntPtr.Zero, ref size) != insufficientBuffer) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = GetTable(buffer, ref size);
                if (status == insufficientBuffer) continue;
                if (status != 0) return;
                var count = Marshal.ReadInt32(buffer);
                var row = buffer + 4;
                for (var i = 0; i < count; i++, row += rowSize)
                    if (pids.Contains(Marshal.ReadInt32(row + rowSize - 4))) read(row);
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private const int AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const uint MIB_TCP_STATE_ESTAB = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
