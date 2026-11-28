using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth;

public class BluetoothPluginFactory : IPluginFactory
{
    public string PluginTypeId => "bluetooth";
    public string DisplayName => "Bluetooth LE";
    public string Description => "Connect Bluetooth Low Energy sensors and devices to Reeve through a local radio.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions =>
        new[] { PluginPermissions.Storage, PluginPermissions.WorkloadsCommand };

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        return new BluetoothPlugin(instanceId, host);
    }
}
