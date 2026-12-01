using Linux.Bluetooth;
using Tmds.DBus;

namespace Reeve.Adapters.Bluetooth;

internal interface IBleDevice : IDisposable
{
    string Key { get; }

    Task<Device1Properties> GetPropertiesAsync();

    Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler);

    Task<bool> TryRemoveAsync();
}

internal sealed class BlueZDeviceAdapter : IBleDevice
{
    private readonly Device _device;
    private readonly Adapter _adapter;

    public BlueZDeviceAdapter(Device device, Adapter adapter)
    {
        _device = device;
        _adapter = adapter;
    }

    public string Key => _device.ObjectPath.ToString();

    public Task<Device1Properties> GetPropertiesAsync() => _device.GetAllAsync();

    public Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler) => _device.WatchPropertiesAsync(handler);

    public async Task<bool> TryRemoveAsync()
    {
        try
        {
            var props = await _device.GetAllAsync().ConfigureAwait(false);
            if (props.Paired || props.Trusted || props.Connected)
            {
                return false;
            }

            await _adapter.RemoveDeviceAsync(_device.ObjectPath).ConfigureAwait(false);
            return true;
        }
        // On a host's bluetoothd (bluezSource=host) the host's D-Bus policy refuses RemoveDevice. The refusal
        // propagates like any failed removal, so the tracker keeps watching the device, whose BlueZ object stays
        // until the host's bluetoothd drops it.
        catch (DBusException ex) when (ex.ErrorName is "org.freedesktop.DBus.Error.UnknownObject"
                                           or "org.freedesktop.DBus.Error.UnknownMethod"
                                           or "org.bluez.Error.DoesNotExist")
        {
            return true;
        }
    }

    public void Dispose() => _device.Dispose();
}
