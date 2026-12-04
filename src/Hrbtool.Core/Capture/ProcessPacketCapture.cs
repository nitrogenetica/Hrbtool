using System.Net;
using SharpPcap;
using SharpPcap.LibPcap;

namespace Hrbtool.Core.Capture;

/// <summary>Records AION 2 socket traffic or all packets on a selected adapter independently of radar decoding.</summary>
public sealed class ProcessPacketCapture : IDisposable
{
    private readonly PcapNgWriter _writer;
    private readonly object _writeGate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _capture;
    private readonly Action<string> _log;
    private readonly string? _unfilteredDeviceName;
    private bool _writeFailed;

    public ProcessPacketCapture(string path, string version, Action<string> log, string? unfilteredDeviceName = null)
    {
        _log = log;
        _unfilteredDeviceName = unfilteredDeviceName;
        _writer = new PcapNgWriter(path, "Hrbtool " + version);
        _capture = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var active = new Dictionary<LibPcapLiveDevice, string>();
        try
        {
            // Use independent device instances so the radar keeps its own capture and filter.
            var devices = LibPcapLiveDeviceList.New().Where(device =>
                _unfilteredDeviceName is null || device.Name == _unfilteredDeviceName).ToArray();
            if (devices.Length == 0 && _unfilteredDeviceName is not null)
            {
                _log($"Network packet capture: adapter {_unfilteredDeviceName} not found.");
                return;
            }
            while (!_stop.IsCancellationRequested)
            {
                var endpoints = _unfilteredDeviceName is null
                    ? GameProcessLocator.FindDebugEndpoints(GameProcessLocator.FindGameProcessIds())
                    : null;
                foreach (var device in devices)
                {
                    if (_stop.IsCancellationRequested) break;
                    var filters = endpoints?.Where(endpoint => MatchesAdapter(device, endpoint.LocalIp))
                        .Select(endpoint => endpoint.Filter).Distinct().Order(StringComparer.Ordinal).ToArray();
                    var wasActive = active.TryGetValue(device, out var previous);
                    if (filters is { Length: 0 })
                    {
                        if (wasActive)
                        {
                            active.Remove(device);
                            Close(device);
                        }
                        continue;
                    }

                    var filter = filters is null ? "" : string.Join(" or ", filters);
                    if (filter == previous) continue;
                    try
                    {
                        if (!wasActive)
                        {
                            device.Open(new DeviceConfiguration
                            {
                                Mode = DeviceModes.None, ReadTimeout = 20, BufferSize = 16 * 1024 * 1024
                            });
                            device.OnPacketArrival += OnPacketArrival;
                        }
                        if (filters is not null) device.Filter = filter;
                        if (!wasActive) device.StartCapture();
                        active[device] = filter;
                    }
                    catch (PcapException ex)
                    {
                        active.Remove(device);
                        Close(device);
                        _log($"Network packet capture on {LiveSniffer.Describe(device)}: {ex.Message}");
                    }
                }
                await Task.Delay(500, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is PcapException or DllNotFoundException or TypeInitializationException)
        {
            _log($"Network packet capture: {ex.Message}");
        }
        finally
        {
            foreach (var device in active.Keys) Close(device);
        }
    }

    private static bool MatchesAdapter(LibPcapLiveDevice device, IPAddress localIp)
    {
        if (localIp.Equals(IPAddress.Any) || localIp.Equals(IPAddress.IPv6Any)) return true;
        if (IPAddress.IsLoopback(localIp)) return LiveSniffer.IsLoopback(device);
        return device.Addresses.Any(address => address.Addr?.ipAddress is { } ip
            && ip.GetAddressBytes().AsSpan().SequenceEqual(localIp.GetAddressBytes()));
    }

    private void OnPacketArrival(object sender, PacketCapture capture)
    {
        lock (_writeGate)
        {
            if (_writeFailed) return;
            try
            {
                var device = (LibPcapLiveDevice)sender;
                var raw = capture.GetPacket();
                var id = _writer.Interface(device.Name, (int)raw.LinkLayerType, LiveSniffer.Describe(device));
                var timestamp = raw.Timeval;
                _writer.WritePacket(id, (ulong)timestamp.Seconds * 1_000_000 + (ulong)timestamp.MicroSeconds,
                    raw.Data, raw.PacketLength);
            }
            catch (IOException ex)
            {
                _writeFailed = true;
                _log($"Network packet capture: {ex.Message}");
            }
        }
    }

    private void Close(LibPcapLiveDevice device)
    {
        device.OnPacketArrival -= OnPacketArrival;
        try { device.Close(); }
        catch (PcapException ex) { _log($"Network packet capture: {ex.Message}"); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _capture.GetAwaiter().GetResult(); }
        finally
        {
            _stop.Dispose();
            _writer.Dispose();
        }
    }
}
