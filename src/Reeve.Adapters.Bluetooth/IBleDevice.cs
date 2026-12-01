using Reeve.Adapters.Bluetooth.BlueZ;
using Tmds.DBus.Protocol;

namespace Reeve.Adapters.Bluetooth;

internal interface IBleDevice : IDisposable
{
    string Key { get; }

    Task<BleDeviceProperties> GetPropertiesAsync();

    Task<IDisposable> WatchPropertiesAsync(Action<BlePropertyChanges> handler);

    Task<bool> TryRemoveAsync();
}

internal sealed class BlueZDeviceAdapter : IBleDevice
{
    private readonly Device1 _device;
    private readonly Adapter1 _adapter;

    public BlueZDeviceAdapter(Device1 device, Adapter1 adapter)
    {
        _device = device;
        _adapter = adapter;
    }

    public string Key => _device.Path.ToString();

    public async Task<BleDeviceProperties> GetPropertiesAsync() =>
        BlueZConvert.ToDeviceProperties(await _device.GetNullablePropertiesAsync().ConfigureAwait(false));

    public async Task<IDisposable> WatchPropertiesAsync(Action<BlePropertyChanges> handler) =>
        await _device.WatchPropertiesChangedAsync(
            changes => handler(BlueZConvert.ToChanges(changes)), emitOnCapturedContext: false).ConfigureAwait(false);

    public async Task<bool> TryRemoveAsync()
    {
        try
        {
            var props = await _device.GetNullablePropertiesAsync().ConfigureAwait(false);
            if (props.Paired == true || props.Trusted == true || props.Connected == true)
            {
                return false;
            }

            await _adapter.RemoveDeviceAsync(_device.Path).ConfigureAwait(false);
            return true;
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName is "org.freedesktop.DBus.Error.UnknownObject"
                                                     or "org.freedesktop.DBus.Error.UnknownMethod"
                                                     or "org.bluez.Error.DoesNotExist")
        {
            return true;
        }
    }

    // The proxy holds no resources of its own; its property watch is disposed by whoever subscribed it.
    public void Dispose()
    {
    }
}
