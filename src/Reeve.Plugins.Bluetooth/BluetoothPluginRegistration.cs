using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth;

public class BluetoothPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new BluetoothPluginFactory()];
}
